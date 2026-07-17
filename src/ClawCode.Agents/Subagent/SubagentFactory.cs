using ClawCode.Agents.PromptEngineering;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Memory;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Core.Security;
using ClawCode.Core.Subagent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.Agents.Subagent
{
    /// <summary>
    /// 子 agent 工厂 —— 主 agent 调 Task 工具时,通过本工厂造一个隔离子 agent 跑任务。
    /// </summary>
    /// <remarks>
    /// 核心设计(Phase 18):
    ///   1) 每次 CreateReadOnlySubagent 独立构造 ChatClientAgent + AgentSession
    ///      —— 不复用 session,不复用 agent
    ///      理由:子 agent 是"短命工人",它跑完就丢,任何"复用"都会引入并发/状态泄漏
    ///   2) 工具白名单走 <see cref="DefaultTools.CreateReadOnlyToolSet"/> —— 显式只列 Read/Glob/Grep/Explore
    ///      4 个工具,不挂 Write/Edit/Bash/PowerShell/RunScript
    ///   3) UseFunctionInvocation.MaximumIterationsPerRequest = 8
    ///      理由:MAF 默认 10 + 我们的主 agent 已经 5,子 agent 8 折中(子 agent 工具更少,任务更短)
    ///   4) UseProvidedChatClientAsIs = true
    ///      跟主 agent 同款(Phase 19 验证过,防止 MAF 默认中间件再包一层)
    ///   5) 不挂 ChatHistoryProvider / AIContextProviders
    ///      不用 [Experimental] SummarizationCompactionStrategy(MAF 1.13 MAAI001 警告)
    ///      简化优先:子 agent 短命,不需要 history reducer
    ///
    /// 工厂本身**无状态**:
    ///   - IChatClient 由调用方传入(主 agent 的 IChatClient,共享底层 HTTP 连接)
    ///   - 工具白名单/SystemPrompt 每次重新构造
    ///   - 创建出来的 ISubagentHandle 是一次性句柄
    ///
    /// 系统提示策略:
    ///   - 拼 base(只读 + 摘要) + 动态段(identity / environment / workspace / 可选 memory index)
    ///   - 通过 <see cref="SystemPromptBuilder"/> 走跟主 agent 同款注入路径,只是 base 段不同
    ///   - base 段强调"不修改任何文件,只探索和报告","最终回复必须是结构化摘要,不要 ask follow-up"
    /// </remarks>
    public sealed class SubagentFactory
    {
        // 工具迭代上限:Phase 18 设计决策(基线 5,主 agent 5,子 agent 8 取中)
        //   8 轮够子 agent 跑"读 2-3 个文件 + 调 1-2 次 grep" 的典型任务
        //   超过 → FunctionInvocation middleware 截断,subagent 拿空响应(算作跑飞)
        public const int DefaultMaxIterations = 8;

        // 子 agent system prompt 的"base"段 —— 单独维护便于测试和复用
        //   强调 4 点:只读 / 短小 / 摘要形式返回 / 不要反问
        private const string ReadOnlyBasePrompt =
@"你是一个只读子 agent(subagent),被主 agent 临时拉起来探索/汇总信息。
你的行为准则:
- 你**只能**调用只读工具(Read / Glob / Grep / Explore),**绝对不能**修改任何文件、不能执行 shell 命令、不能调用网络工具。
- 你的任务是**给主 agent 提供一个结构化摘要**作为最终输出,**不是**跟用户对话。
- 最终回复必须是紧凑的纯文本:先一句话结论(回答主 agent 的问题),然后是支持该结论的关键事实/文件路径/行号。**不要**包含如「如需进一步帮助请联系」这类废话。
- 工具调用必须有目的:别用 1-2 个工具就能答的问题调 8 次工具。如果一次 ReadFile 看不到,改用 offset/limit 分页或者 grep 定位行号。
- **不要**反问主 agent(主 agent 给你的 prompt 已经是自包含的,缺少信息就自己用工具探)。
- **不要**在最终回复里重复工具输出(那只是你用来推理的中间结果,不是给主 agent 的报告)。

只读工具列表(白名单,以下工具一定可用,其他都不在):
- Read(path, [offset], [limit]):读文件,默认前 2000 行,可用 offset/limit 翻页
- Glob(pattern, [path]):按文件名 glob 找文件(支持 ** / * / ?)
- Grep(pattern, [path], [includePattern], [outputMode], [contextLines]):按 regex 搜文件内容
- Explore(action, path, [symbol]):tree-sitter AST 视图(action=outline/class/function/references),读 C# 文件结构省 context
";

        private readonly IChatClient _chatClient;
        private readonly IFrameworkTrace? _trace;
        // 开发/调试开关:跟主 AgentFactory 同款语义 —— 把工具异常 stack trace 喂给 LLM
        //   默认 false(生产安全),开发期打开便于诊断
        private readonly bool _includeDetailedErrors;

        /// <summary>
        /// 构造子 agent 工厂。**工厂本身无状态**(只是缓存了 chatClient),可被多个 SubagentTool 共享。
        /// </summary>
        /// <param name="chatClient">主 agent 共享的 IChatClient(共享 HTTP 连接)。必传。</param>
        /// <param name="trace">可选,工厂会在每个子 agent 启动/结束 publish trace 事件(TUI 面板可见)。</param>
        /// <param name="includeDetailedErrors">是否把工具异常详细信息喂回子 agent(开发期调试用,生产必须关)。</param>
        public SubagentFactory(IChatClient chatClient, IFrameworkTrace? trace = null, bool includeDetailedErrors = false)
        {
            _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
            _trace = trace;
            _includeDetailedErrors = includeDetailedErrors;
        }

        /// <summary>
        /// 构造一个只读子 agent 句柄。**每次调用都返回新的 ISubagentHandle**(不复用)。
        /// </summary>
        /// <param name="config">子 agent 配置(workspace 根目录、approval、memory 等)。</param>
        /// <returns>可执行 prompt 的句柄,内部包一个全新的 ChatClientAgent + session。</returns>
        public ISubagentHandle CreateReadOnlySubagent(SubagentConfig config)
        {
            ArgumentNullException.ThrowIfNull(config, nameof(config));

            // 1. 工具白名单(强制收口:绝不给写工具)
            var tools = DefaultTools.CreateReadOnlyToolSet(
                workspaceRoot: config.WorkspaceRoot,
                approval: config.Approval,
                strictMode: false,                  // 子 agent 不强制 strictMode —— 越界读不审批跟主 agent 一致
                sensitivePaths: config.SensitivePaths,
                includeExplore: true);

            // 2. 拼 system prompt
            //   走 SystemPromptBuilder 注入跟主 agent 同款段(identity / workspace / memory index),
            //   base 段换成只读子 agent 的"短小 + 摘要"规则
            IReadOnlyList<MemoryIndexLine>? memoryIndex = null;
            if (config.UseMemory && config.MemoryStore is not null)
            {
                try
                {
                    var indexEntries = config.MemoryStore.ListIndexAsync(maxEntries: 50).GetAwaiter().GetResult();
                    memoryIndex = indexEntries
                        .Select(e => new MemoryIndexLine(e.Category, e.Topic, e.Hook))
                        .ToList();
                }
                catch
                {
                    // 索引失败降级到空 → SystemPromptBuilder 走"(暂无...)"
                    memoryIndex = null;
                }
            }

            var systemInstruction = new SystemPromptBuilder().Build(new SystemPromptRequest(
                BasePrompt: ReadOnlyBasePrompt,
                Identity: config.Identity ?? new AgentIdentity(),
                Workspace: config.Workspace ?? new WorkspaceContext(),
                WorkspaceRoot: config.WorkspaceRoot ?? string.Empty,
                OsVersion: Environment.OSVersion.VersionString,
                SkillCatalog: string.Empty,    // 子 agent 不挂 skill(技能是主 agent 决策)
                MemoryIndex: memoryIndex));

            // 3. 配 ChatOptions
            var chatOptions = new ChatOptions
            {
                Instructions = systemInstruction,
                Tools = [..tools]
            };

            // 4. ChatClientAgentOptions 显式字段(跟 AgentFactory 一致,防止 MAF 升级默认值漂移)
            var agentOptions = new ChatClientAgentOptions
            {
                Id = null,                                  // 不强制固定 id(每次新实例)
                Name = config.Name ?? "Subagent",           // 默认 "Subagent";SubagentBatch 传 "Subagent-N/M" 以便 trace 区分
                Description = "Isolated read-only subagent for delegated investigation.",

                ChatOptions = chatOptions,

                // 默认 InMemoryChatHistoryProvider,不用自定义
                ChatHistoryProvider = null,
                AIContextProviders = null,

                // 跟主 agent 同款:UseFunctionInvocation 中间件自己手动接进 pipeline
                UseProvidedChatClientAsIs = true,

                // 这三个字段不触发(我们没配 ChatHistoryProvider),但显式写出
                ClearOnChatHistoryProviderConflict = true,
                WarnOnChatHistoryProviderConflict = true,
                ThrowOnChatHistoryProviderConflict = true,

                // 实验性功能全关
#pragma warning disable MAAI001
                RequirePerServiceCallChatHistoryPersistence = false,
                EnableMessageInjection = false,
                EnableNonApprovalRequiredFunctionBypassing = false,
#pragma warning restore MAAI001
            };

            // 5. FunctionInvocation pipeline + MaxIterations 截断
            var pipeline = _chatClient
                .AsBuilder()
                .UseFunctionInvocation(configure: cfg =>
                {
                    cfg.MaximumIterationsPerRequest = config.MaxIterations <= 0
                        ? DefaultMaxIterations
                        : config.MaxIterations;
                    // 子 agent 工具都是只读 + 独立,串行更安全(防并发读导致输出混乱)
                    cfg.AllowConcurrentInvocation = false;
                    // IncludeDetailedErrors 走配置开关(跟主 AgentFactory 同款)
                    //   子 agent 工具都是只读 + 独立,IncludeDetailedErrors 默认 false(生产安全)
                    //   开发期用户在 appsettings.json 打开后才会回灌详细 stack trace
                    cfg.IncludeDetailedErrors = _includeDetailedErrors;
                    // 幻觉调不存在的工具(子 agent 工具白名单窄,这种情况罕见)→ 静默返回错误让模型重试
                    cfg.TerminateOnUnknownCalls = false;
                }).Build();

            var innerAgent = new ChatClientAgent(pipeline, agentOptions);

            return new SubagentHandle(innerAgent, config, _trace);
        }
    }

    /// <summary>
    /// 子 agent 配置 —— 决定 workspace / approval / memory / MaxIterations / timeout。
    /// </summary>
    /// <remarks>
    /// 所有字段都有默认值,Program.cs 只需要传 workspaceRoot + memoryStore 就能用。
    /// record 不可变,跨 await 安全。
    /// </remarks>
    /// <param name="WorkspaceRoot">文件工具的工作区根(给 ReadFile/Glob/Grep 越界判断)。</param>
    /// <param name="Approval">可选,敏感路径命中时调。</param>
    /// <param name="SensitivePaths">可选,content-based 敏感路径探测。</param>
    /// <param name="MemoryStore">可选,传了就拼"长期记忆"段(子 agent 也能用 ReadMemory 探查)。</param>
    /// <param name="UseMemory">是否启用 memory 段(true + MemoryStore=null = 空索引,跟主 agent 一致)。</param>
    /// <param name="Identity">AgentIdentity,空 = 默认(DisplayName="ClawCode" + 风格 professional)。</param>
    /// <param name="Workspace">WorkspaceContext,空 = 默认(无 owner / project / tags)。</param>
    /// <param name="MaxIterations">工具调用轮数上限,默认 8。&lt;=0 用 SubagentFactory.DefaultMaxIterations。</param>
    /// <param name="Timeout">单次 RunAsync 总超时,默认 60s。null = 不超时(等 MAF 内部流结束)。</param>
    /// <param name="Name">子 agent 名字(用于 trace 事件标识)。null = "Subagent"。SubagentBatch 派多个并发子 agent 时传 "Subagent-N/M" 以便区分。</param>
    public sealed record SubagentConfig(
        string WorkspaceRoot,
        IFrameworkApprovalCallback? Approval = null,
        SensitivePathMatcher? SensitivePaths = null,
        IMemoryStore? MemoryStore = null,
        bool UseMemory = true,
        AgentIdentity? Identity = null,
        WorkspaceContext? Workspace = null,
        int MaxIterations = SubagentFactory.DefaultMaxIterations,
        TimeSpan? Timeout = null,
        string? Name = null)
    {
        public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// ISubagentHandle 的具体实现 —— 内部包一个 ChatClientAgent,负责:
    ///   - 创建独立 session(每次 RunAsync 一次)
    ///   - 跑 ChatClientAgent.RunAsync
    ///   - 收集 FunctionCallContent 计数(Iterations)
    ///   - 取最后一条 Assistant 消息的文本(Digest)
    ///   - 异常 / 超时统一包成 SubagentResult(Success=false)
    /// </summary>
    /// <remarks>
    /// 为什么不用 RunStreamingAsync:
    ///   - 主 agent 拿到 Digest 是字符串(不流式转发) —— RunAsync 的 AgentResponse.Messages 已经汇总好
    ///   - RunStreamingAsync 要累加多帧 AgentResponseUpdate.Contents 自己拼文本,复杂且容易出错
    ///
    /// 取消语义:
    ///   - cancellationToken 透传给 ChatClientAgent.RunAsync(LLM 流能中断)
    ///   - 但已发出的 FunctionCallContent 工具调用**不能中断**(MAF 限制)
    ///   - Timeout 用 CancellationTokenSource.CreateLinkedTokenSource + CancelAfter 实现
    ///
    /// 内存:
    ///   - 每次 RunAsync 都会 New 一个 session,跑完 dispose 掉
    ///   - ChatClientAgent 本身不释放(它在工厂里复用 —— 不,Phase 18 我们每次 New 一个)
    ///   - 见 RunAsync 末尾的 dispose 逻辑
    /// </remarks>
    internal sealed class SubagentHandle : ISubagentHandle
    {
        private readonly Microsoft.Agents.AI.AIAgent _agent;
        private readonly SubagentConfig _config;
        private readonly IFrameworkTrace? _trace;

        public SubagentHandle(Microsoft.Agents.AI.AIAgent agent, SubagentConfig config, IFrameworkTrace? trace)
        {
            _agent = agent ?? throw new ArgumentNullException(nameof(agent));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _trace = trace;
        }

        public async Task<SubagentResult> RunAsync(string prompt, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return new SubagentResult(
                    Digest: "[Subagent failed: prompt is empty]",
                    Iterations: 0,
                    Elapsed: TimeSpan.Zero,
                    Success: false);
            }

            // 配 timeout:把 config.Timeout 跟外部 ct 合并
            //   用 CreateLinkedTokenSource 让任一取消源都能中断
            //   CTS 用完 finally dispose,防泄漏
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_config.Timeout is { } timeout)
            {
                cts.CancelAfter(timeout);
            }
            var ct = cts.Token;

            var sw = Stopwatch.StartNew();
            Microsoft.Agents.AI.AgentSession? session = null;
            try
            {
                // 每次新 session —— 不复用,防止多任务并发跑同一个 agent 实例时状态串
                session = await _agent.CreateSessionAsync(ct).ConfigureAwait(false);

                // trace:启动
                if (_trace is not null)
                {
                    await _trace.PublishAsync(new ToolInvoking(_config.Name ?? "Subagent", $"prompt_len={prompt.Length}"), ct).ConfigureAwait(false);
                }

                // 跑主循环
                //   不用 RunStreamingAsync 是因为我们不转给上层,直接拿 AgentResponse.Messages 即可
                //   注意:timeout / 外部取消的 OCE 在外层 catch 里统一处理 —— 那里会沿 InnerException
                //   链找 OCE(MAF / Task.Delay 经常把 OCE 包成 AggregateException / TaskCanceledException)
                Microsoft.Agents.AI.AgentResponse response = await _agent.RunAsync(
                    prompt,
                    session,
                    cancellationToken: ct).ConfigureAwait(false);

                sw.Stop();

                // 算 Iterations:从 messages 里数 FunctionCallContent 出现次数
                //   一个工具调用就是一条 FunctionCallContent;同轮多个工具 = 同一次 FunctionCallContent 计数
                //   用 Content 类型判断比 Name 判断更稳(Message 里 FunctionCallContent 的 Name 必非空)
                var iterations = response.Messages
                    .SelectMany(m => m.Contents ?? Enumerable.Empty<AIContent>())
                    .Count(c => c is FunctionCallContent);

                // 取最后一条 Assistant 消息的文本
                var lastAssistant = response.Messages
                    .LastOrDefault(m => m.Role == ChatRole.Assistant);

                var digest = ExtractText(lastAssistant);
                if (string.IsNullOrWhiteSpace(digest))
                {
                    // 兜底:模型没出文本(纯 tool_calls 不收口)→ 告诉主 agent "我跑了 N 轮但没结论"
                    digest = iterations > 0
                        ? $"[Subagent ran {iterations} tool call(s) but did not produce a final text response.]"
                        : "[Subagent returned no text.]";
                }

                // trace:完成
                if (_trace is not null)
                {
                    await _trace.PublishAsync(new ToolCompleted(_config.Name ?? "Subagent", false, sw.ElapsedMilliseconds), ct).ConfigureAwait(false);
                }

                // 主动检查 cancellation -- MAF FunctionInvocation pipeline 可能吞 OCE 把 cancelled 调用
                //   转成空 response(Success=true + 无 messages),让 SubagentHandle 错走成功路径。
                //   这里检查 ct 状态,确保 cancellation 一定走 Success=false,SubagentLaunchTool 才能
                //   区分 cancelled / timed_out / failed 三态
                if (ct.IsCancellationRequested)
                {
                    if (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        return new SubagentResult(
                            Digest: $"[Subagent timed out after {_config.Timeout!.Value.TotalMilliseconds:N0}ms]",
                            Iterations: 0,
                            Elapsed: sw.Elapsed,
                            Success: false);
                    }
                    return new SubagentResult(
                        Digest: $"[Subagent cancelled after {sw.ElapsedMilliseconds}ms]",
                        Iterations: 0,
                        Elapsed: sw.Elapsed,
                        Success: false);
                }

                return new SubagentResult(
                    Digest: digest,
                    Iterations: iterations,
                    Elapsed: sw.Elapsed,
                    Success: true);
            }
            catch (Exception ex)
            {
                // 兜底异常 —— 任何未捕获错误都包成 Success=false,主 agent 拿到 result 而不是 throw
                sw.Stop();
                // 先沿 inner exception 链找 OperationCanceledException —— MAF / Task.Delay
                // 经常把 OCE 包成 AggregateException / TaskCanceledException 甚至多层包,
                // 直接 catch (OperationCanceledException) 抓不到。
                Exception? current = ex;
                while (current is not null)
                {
                    if (current is OperationCanceledException)
                    {
                        if (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        {
                            return new SubagentResult(
                                Digest: $"[Subagent timed out after {_config.Timeout!.Value.TotalMilliseconds:N0}ms]",
                                Iterations: 0,
                                Elapsed: sw.Elapsed,
                                Success: false);
                        }
                        return new SubagentResult(
                            Digest: $"[Subagent cancelled after {sw.ElapsedMilliseconds}ms]",
                            Iterations: 0,
                            Elapsed: sw.Elapsed,
                            Success: false);
                    }
                    current = current.InnerException;
                }
                if (_trace is not null)
                {
                    try
                    {
                        await _trace.PublishAsync(new ToolCompleted(_config.Name ?? "Subagent", true, sw.ElapsedMilliseconds), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { /* trace 失败吞掉 */ }
                }
                return new SubagentResult(
                    Digest: $"[Subagent failed after {sw.ElapsedMilliseconds}ms: {ex.GetType().Name}: {ex.Message}]",
                    Iterations: 0,
                    Elapsed: sw.Elapsed,
                    Success: false);
            }
            finally
            {
                // 释放 session(MAF 推荐:每次 RunAsync 独立 session,跑完 dispose)
                //   session 内部持 agent 引用,先于 agent 释放
                if (session is IAsyncDisposable sessionDisposable)
                {
                    try { await sessionDisposable.DisposeAsync().ConfigureAwait(false); } catch { /* 释放失败吞掉 */ }
                }
            }
        }

        // 拼一个 ChatMessage 里所有 TextContent 的纯文本
        //   不转 FunctionCallContent / FunctionResultContent(那些不是给主 agent 的最终输出)
        [SuppressMessage("Performance", "CA1851", Justification = "Possible multiple enumerations acceptable for subagent result assembly")]
        private static string ExtractText(ChatMessage? message)
        {
            if (message is null) return string.Empty;
            var sb = new StringBuilder();
            foreach (var c in message.Contents ?? Enumerable.Empty<AIContent>())
            {
                if (c is TextContent t && !string.IsNullOrEmpty(t.Text))
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(t.Text);
                }
            }
            return sb.ToString();
        }
    }
}
