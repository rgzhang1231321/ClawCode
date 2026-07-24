using ClawCode.Agents.Middleware;
using ClawCode.Agents.PromptEngineering;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Memory;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ClawCode.Agents
{
    /// <summary>
    /// 会话历史压缩策略。决定 <see cref="CompactionProvider"/> 挂哪种 <see cref="CompactionStrategy"/>。
    /// - <see cref="Off"/>      = 不挂 provider(MAF 默认行为,所有消息都保留)
    /// - <see cref="Truncate"/> = 挂 <see cref="TruncationCompactionStrategy">(限条数,丢弃最老)
    /// - <see cref="Llm"/>      = 挂 <see cref="SummarizationCompactionStrategy">(调 LLM 把老消息压成摘要)
    /// </summary>
    public enum SummarizationMode
    {
        /// <summary>禁用压缩。历史无限增长,适合短会话 / debug。</summary>
        Off,
        /// <summary>滑动窗口截断(默认 40 条)。轻量,无 LLM 开销,适合一般 coding 任务。</summary>
        Truncate,
        /// <summary>LLM 摘要(默认保留 6 条 + 1 段摘要)。长会话保持语义,代价是每次压缩一次 LLM 调用。</summary>
        Llm,
    }

    public sealed class AgentFactory: IAgentFactory
    {
        private readonly IChatClient _chatClient;
        private readonly IFrameworkTrace _trace;
        private readonly IFrameworkApprovalCallback _approvalCallback;
        // 命令级权限策略(从配置读 allow/deny 编译)—— Phase Z:提到 AgentFactory 层
        //   作为 ToolApprovalAgent.AutoApprovalRules 的数据源,让"配置层放行"在 ToolApprovalAgent
        //   这一层就完成,工具内部不再调 policy.Evaluate
        //   null = 老行为,工具内部 policy 默认放行(向后兼容单测 / Subagent 场景)
        private readonly ICommandPermissionPolicy? _permissions;
        // 开发/调试开关:把工具异常 stack trace / 内部路径回灌给 LLM
        //   true  -> 方便开发期诊断(LLM 能看到详细错误)
        //   false -> 生产安全(只回简短错误,防泄漏内部结构/路径)
        // 跟 UseFunctionInvocation.IncludeDetailedErrors 直接对应
        private readonly bool _includeDetailedErrors;
        // LLM 请求失败重试装饰器配置(主 Agent only):
        //   null = 不挂 RetryChatClient,行为等价重试机制之前(向后兼容单测 / Subagent 场景)
        //   非 null 且 Enabled = true = pipeline 最内层挂 RetryChatClient
        //   覆盖:HttpRequestException + 429/5xx,默认 5 次 + 指数退避 + jitter
        //   不覆盖:Subagent / WebContentSummarizer(那些路径有别的降级)
        private readonly LlmRetryConfig? _retryConfig;
        // Phase 4:todo 状态存储 -- 透传给 ClawCode,在 SendAsync 每轮注入 <system-reminder>
        //   null = 不注入 reminder(向后兼容 Subagent 场景 / 单测 / 老调用方)
        //   非 null = ClawCode.SendAsync 会在 RunStreamingAsync 前注入当前 todo 状态
        //   由 Program.cs 装配时传入同一个 TodoStore 单例(跟 TodoWriteTool 共享)
        private readonly ITodoStore? _todoStore;
        /// <summary>
        /// 创建 <see cref="IClawAgent"/> 实例的工厂。
        /// 把传入的 <see cref="IChatClient"/> 装进 <see cref="ChatClientAgent"/>,
        /// 再包成我们自己的 <see cref="ClawCode"/>。
        ///
        /// Phase 2 最小实现:不挂中间件管线、不挂工具审批(那些是后续 Phase 的事)。
        /// Phase Z 接 ToolApprovalAgent:<paramref name="permissions"/> 非空时把"需要审批的工具"用
        ///   <see cref="ApprovalRequiredAIFunction"/> 包,再用 <see cref="ToolApprovalAgent"/> 包
        ///   ChatClientAgent,AutoApprovalRules 桥接 policy.Allow 决策。
        /// </summary>
        /// <param name="retryConfig">LLM 请求失败重试配置。null = 不挂 RetryChatClient(向后兼容旧调用方)。</param>
        /// <param name="todoStore">Phase 4:todo 状态存储。null = ClawCode 不注入 todo reminder(向后兼容 Subagent / 单测 / 老调用方)。非 null = ClawCode.SendAsync 每轮自动注入当前 todo 状态作为 &lt;system-reminder&gt;。</param>
        public AgentFactory(IChatClient chatClient, IFrameworkTrace trace, IFrameworkApprovalCallback approvalCallback, bool includeDetailedErrors = false, ICommandPermissionPolicy? permissions = null, LlmRetryConfig? retryConfig = null, ITodoStore? todoStore = null)
        {
            _chatClient = chatClient?? throw new ArgumentNullException(nameof(chatClient));
            _trace = trace?? throw new ArgumentNullException(nameof(trace));
            _approvalCallback = approvalCallback?? throw new ArgumentNullException(nameof(approvalCallback))    ;
            // 默认 false:绝对不要在用户没主动打开的情况下把内部细节喂给 LLM
            _includeDetailedErrors = includeDetailedErrors;
            _permissions = permissions;
            _retryConfig = retryConfig;
            _todoStore = todoStore;
        }

        /// <summary>
        /// 满足 <see cref="IAgentFactory"/> 接口的实现 -- 走新重载,memoryStore 传 null。
        /// 不带 memory = 行为与 Phase 14 收尾版本一致(系统提示不含 MemoryIndex 段)。
        /// summarization 默认 <see cref="SummarizationMode.Truncate"/>。
        /// </summary>
        public IClawAgent Create(AgentConfig agentConfig)
        {
            return Create(agentConfig, memoryStore: null, summarization: SummarizationMode.Truncate);
        }

        /// <summary>
        /// Phase 15 重载 -- 接受可选 <see cref="IMemoryStore"/>。
        /// memoryStore=null + summarization=Truncate = 行为与 Phase 14 收尾版本一致。
        /// </summary>
        public IClawAgent Create(AgentConfig agentConfig, IMemoryStore? memoryStore)
        {
            return Create(agentConfig, memoryStore, SummarizationMode.Truncate);
        }

        /// <summary>
        /// Phase 20 重载 -- 接受 summarization 模式,挂对应的 <see cref="IChatReducer"/>。
        /// summarization:
        ///   - <see cref="SummarizationMode.Off"/>      -> ChatHistoryProvider = null(MAF 默认)
        ///   - <see cref="SummarizationMode.Truncate"/> -> 挂 <see cref="MessageCountingChatReducer"/>(maxMessages=40)
        ///   - <see cref="SummarizationMode.Llm"/>      -> 挂 <see cref="LlmSummaryChatReducer"/>(keepLastN=6,调本 chatClient 摘要)
        /// 选择 IClawAgent 加新重载不改 <see cref="IAgentFactory"/> 接口:
        ///   - 不破坏现有 IAgentFactory 的 mock/test
        ///   - 调用方(Program.cs / ChatLoop)用具体类型拿到新能力
        /// Phase 22:maxTokens 仅对 Llm 档生效 -- 非 null 时按 token 触发压缩,null 走原 keepLastN 消息数触发
        /// Phase 23:改用 LLM 返回的 TotalTokenCount 触发(替代本地 TokenCounter),通过 UsageCapturingChatClient 捕获
        /// </summary>
        public IClawAgent Create(AgentConfig agentConfig, IMemoryStore? memoryStore, SummarizationMode summarization, int? maxTokens = null)
        {
            ArgumentNullException.ThrowIfNull(agentConfig, nameof(agentConfig));

            // 同步取 memory 索引 -- 失败(目录权限/IO/JSON 损坏)不抛,降级到空索引
            //   跟旧 Program.cs 路径同语义,让 LLM 系统提示的"## 长期记忆"段始终存在(空也显示"暂无"兜底)
            IReadOnlyList<MemoryIndexLine>? memoryIndex = null;
            if (memoryStore is not null)
            {
                try
                {
                    var indexEntries = memoryStore.ListIndexAsync(maxEntries: 50).GetAwaiter().GetResult();
                    memoryIndex = indexEntries
                        .Select(e => new MemoryIndexLine(e.Category, e.Topic, e.Hook))
                        .ToList();
                }
                catch
                {
                    // 索引构建失败 -> 空索引 -> SystemPromptBuilder 走"(暂无...)"分支
                    //   不让坏 memory 拖垮 agent 启动
                    memoryIndex = null;
                }
            }

            // 拼完整 SystemInstruction:base + identity + environment + workspace + skillCatalog + memoryIndex
            //   base = agentConfig.SystemInstruction(装配期是 AgentSystemPrompt.Default,纯静态策略)
            //   其它段从 AgentConfig 字段透传(Identity / Workspace / WorkspaceRoot / SkillCatalog)
            //   OsVersion 直接用 Environment.OSVersion.VersionString(运行时,不需要外部注入)
            var systemInstruction = new SystemPromptBuilder().Build(new SystemPromptRequest(
                BasePrompt: agentConfig.SystemInstruction,
                Identity: agentConfig.Identity,
                Workspace: agentConfig.Workspace,
                WorkspaceRoot: agentConfig.WorkspaceRoot ?? string.Empty,
                OsVersion: Environment.OSVersion.VersionString,
                SkillCatalog: agentConfig.SkillCatalog,
                MemoryIndex: memoryIndex));

            var chatOptions = new ChatOptions()
            {
                Instructions = systemInstruction,
            };
            if (agentConfig.Tools is { Count: > 0 })
            {
                // Phase Z:如果配了 ICommandPermissionPolicy,把"需要审批的工具"用
                //   ApprovalRequiredAIFunction 包(其它工具透传)。
                //   包过的工具会被 FunctionInvokingChatClient 转成 ToolApprovalRequestContent,
                //   ToolApprovalAgent 才能拦。没有 policy 配置时维持老行为(工具全部透传,
                //   跟 Phase 24 之前一样 —— 兼容测试 / Subagent 场景)。
                chatOptions.Tools = _permissions is null
                    ? [..agentConfig.Tools]
                    : [..WrapApprovalRequiredTools(agentConfig.Tools)];
            }

            // Phase 7+:压三件套(LlmSummaryChatReducer + MessageCountingChatReducer + UsageCapturingChatClient)
            //   由 MAF 1.13 原生 SummarizationCompactionStrategy / TruncationCompactionStrategy 平替。
            //   pipeline 顶层直接挂 _chatClient(不再包 UsageCapturingChatClient,SummarizationCompactionStrategy
            //   自带 token 触发,无需 capturer 拦截)。见 BuildCompactionStrategy 映射。
            var agentOptions = new ChatClientAgentOptions()
            {

                // -- 基础标识 --
                Id = string.IsNullOrWhiteSpace(agentConfig.Id.Value) ? null : agentConfig.Id.Value,
                Name = string.IsNullOrWhiteSpace(agentConfig.Name) ? null : agentConfig.Name,
                Description = null,

                // -- 模型运行时配置 --
                ChatOptions = chatOptions,

                // -- 历史 / Context 提供器 --
                // Phase 7+:改用 MAF CompactionProvider(替代旧 InMemoryChatHistoryProvider + ChatReducer)
                //   ChatHistoryProvider 留 null -> MAF 自动 new InMemoryChatHistoryProvider()(无 reducer)
                //   AIContextProviders 按 SummarizationMode 挂 CompactionProvider(strategy):
                //     - Off      -> 空数组(不挂 provider,行为等价 MAF 默认不压缩)
                //     - Truncate -> [new CompactionProvider(new TruncationCompactionStrategy(MessagesExceed(40), 40))]
                //     - Llm      -> [new CompactionProvider(new SummarizationCompactionStrategy(client, trigger, 6))]
                ChatHistoryProvider = null,
                AIContextProviders = BuildCompactionProvider(BuildCompactionStrategy(summarization, maxTokens)),

                // -- 关键:方案 B ---
                // 保留下方手写的 UseFunctionInvocation 中间件,告诉 ChatClientAgent
                // "我已经把 function invocation 装饰器手动接进 pipeline 了,不要再默认包一层"
                // 不开这个 -> ChatClientAgent 会调 WithDefaultAgentMiddleware 再包一次,可能两层重复
                UseProvidedChatClientAsIs = true,

                // -- ChatHistoryProvider 冲突处理策略 --
                // ClawCode 配 ChatHistoryProvider(summarization != Off 时也走这条),这三个字段决定
                // 当供应商自己返回 ConversationId(代表它自己管 history)时怎么办:
                //   Clear=true -> 清掉我们的 provider(默认)
                //   Warn=true -> 打 warning(默认)
                //   Throw=true -> 抛异常(默认)
                // OpenAI 协议不返 ConversationId,实际不会触发,这里显式写出来对齐默认值
                ClearOnChatHistoryProviderConflict = true,
                WarnOnChatHistoryProviderConflict = true,
                ThrowOnChatHistoryProviderConflict = true,

                // -- 1.14 起 graduate 出 experimental,不再需要 #pragma MAAI001 --
                // RequirePerServiceCallChatHistoryPersistence: 工具调用每轮都持久化(默认 false,在 run 结束持久化)
                // EnableMessageInjection: 允许工具在 function 循环里注入消息(默认 false)
                // DisableApprovalNotRequiredFunctionBypassing: 关闭"绕过不需要审批的工具"装饰器(默认 false,即默认启用绕过装饰器)
                //   注:语义反转 -- 1.13 的 EnableNonApprovalRequiredFunctionBypassing=false(不启用绕过)
                //   等价于 1.15 的 DisableApprovalNotRequiredFunctionBypassing=false(不关闭绕过),行为不变
                RequirePerServiceCallChatHistoryPersistence = false,
                EnableMessageInjection = false,
                DisableApprovalNotRequiredFunctionBypassing = false,

            };

            // 方案 B: 手写 pipeline + UseFunctionInvocation
            // 1.13 起 ChatClientAgent 默认会调 WithDefaultAgentMiddleware(包含 FunctionInvokingChatClient)
            //   但因为我们设了 UseProvidedChatClientAsIs=true,这一步被跳过,这里手写的中间件就是最终生效的那层
            // 配 UseFunctionInvocation 等于告诉 MAF:"遇到 FunctionCallContent 时,自己找工具去执行,把结果塞回 FunctionResultContent"
            // 没有这一步,LLM 会"决定调工具"但 MAF 不会"真的去调",我们收不到 ToolResult chunk
            // 参见 src/ClawCode.Agents/ClawCode.cs 中 FunctionCallContent / FunctionResultContent 配对消费逻辑
            //
            // Phase 7+:顶层直接挂 _chatClient(不再包 UsageCapturingChatClient),
            //   SummarizationCompactionStrategy 自带 token 触发,无需 capturer 拦截 usage
            //
            // LLM 重试装饰器(retry-mechanism phase):
            //   挂在 UseFunctionInvocation **之下**(最内层) -- retry 先于 function invocation 执行
            //   这样工具调用循环里每次调 LLM 都经过 RetryChatClient(防止 FunctionInvokingChatClient 绕过重试)
            //   _retryConfig=null 或 Enabled=false 时透传,行为等价重试机制之前(向后兼容单测)
            //   覆盖范围只主 Agent(Subagent / WebContentSummarizer 各自有降级路径)
            var pipeline = _chatClient
                .AsBuilder()
                .Use(c => _retryConfig is { Enabled: true } rc
                    ? new RetryChatClient(c, rc, _trace)
                    : c)
                .UseFunctionInvocation(configure: cfg =>
                {
                    // 10 轮上限:防 LLM 死循环调工具烧 token(默认 1 太严,40+ 危险)
                    cfg.MaximumIterationsPerRequest = 5;
                    // 同一轮的多个工具串行执行(默认 true,这里显式 false 跟 ReadFileTool 等幂等行为更搭)
                    cfg.AllowConcurrentInvocation = false;
                    // 把工具异常 stack trace 喂回 LLM:开发期打开方便诊断,生产必须关(防泄漏内部结构/路径)
                    // 走 _includeDetailedErrors 开关:默认 false(生产安全),用户在 appsettings.json 的
                    //   "Debug.IncludeDetailedErrors=true" 或 env var DEBUG__INCLUDE_DETAILED_ERRORS=true 才打开
                    cfg.IncludeDetailedErrors = _includeDetailedErrors;
                    // LLM 幻觉调了不存在的工具时,不要终止本轮,让模型自己重试
                    cfg.TerminateOnUnknownCalls = false;
                }).Build();
            var innerAgent = new ChatClientAgent(pipeline, agentOptions);

            // Phase Z:有 policy 配置 + 有 ApprovalRequiredAIFunction 包装的工具时,挂 ToolApprovalAgent
            //   让它把 ToolApprovalRequestContent 接住并通过 AutoApprovalRules 把 policy.Allow 决策落地。
            //   ToolApprovalAgent 是 DelegatingAIAgent,会自动把 AutoApprovalRules 没放行的工具调用
            //   转成 ToolApprovalRequestContent 流出来,claude 端再 yield InputRequest chunk + 挂起。
            //   没用 policy / 没用 ApprovalRequiredAIFunction 时:跳过这层,跟 Phase 24 之前的行为一致。
            var finalAgent = (Microsoft.Agents.AI.AIAgent)innerAgent;
            if (_permissions is not null && HasApprovalRequiredTools(agentConfig.Tools))
            {
                // 1.14 起 ToolApprovalAgent graduate 出 experimental,不再需要 #pragma MAAI001
                finalAgent = new ToolApprovalAgent(innerAgent, new ToolApprovalAgentOptions
                {
                    AutoApprovalRules = BuildAutoApprovalRules(),
                });
            }

            return new ClawCode(finalAgent, agentConfig, _trace, _approvalCallback, summarization, BuildCompactionStrategy(summarization, maxTokens), _permissions, todoStore: _todoStore);
        }

        // Phase 7.1:判断工具集里有没有"需要审批的工具"
        //   当前集合 = 真正会"启动外部副作用"的工具:
        //     Bash / PowerShell / RunScript(执行 shell)
        //     Write / Edit / NotebookEdit(落盘文件)
        //     Monitor(等同 Bash 长跑版 —— 启动长驻后台进程)
        //   Phase 4 时期 CronCreate / ScheduleWakeup 也在集合里,
        //   Phase 7.1 移除 —— 它们的语义只是元数据操作(增删改查调度表 / 排 wakeup),
        //   不立即产生外部副作用,且默认 appsettings.json 的 Scheduling.Allow 已包含
        //     "CronCreate(*)" / "CronDelete(*)" / "CronList(*)" / "ScheduleWakeup(*)"
        //   这 4 条通配规则,工具内部 policy hook 会直接放行,根本不会到 ToolApprovalAgent 这一层。
        //   只 Monitor 需要走审批 —— 因为它启动后台进程,跟 Bash 等价。
        //   注意:Monitor 工具本身会被 HasApprovalRequiredTools 纳入,但其内部 "mon-xxxxxx" 轮询路径(polling branch)
        //   在 ToolApprovalAgent 这一层就会被本类的 EvaluateForTool fast-path 放行(见 IsLikelyMonitorPollId 分支),
        //   不会把 "mon-XXXXXX" 当成 shell command 抽出来走 policy —— 也不会弹审批请求。
        //   移除这 4 个工具后,如果用户只挂 CronCreate/CronDelete/CronList/ScheduleWakeup
        //   (不含 Monitor / Bash / Write / Edit 等),HasApprovalRequiredTools 返 false
        //   -> 不挂 ToolApprovalAgent -> 工具内部 policy hook 仍然是唯一拦截层 —— 跟 Phase 7
        //   默认配置一致(Scheduling.Allow 全开 = 不弹审批)。
        //   决策依据:对齐 Claude Code UX —— cron 类操作不审批,只对执行副作用的工具审批。
        //   用户可在 appsettings.json 的 Scheduling.Deny 显式禁用特定工具。
        //   有任何一个才挂 ToolApprovalAgent —— 没有的话(纯只读 subagent)挂了也是空跑
        private static bool HasApprovalRequiredTools(IReadOnlyList<AIFunction> tools)
        {
            foreach (var t in tools)
            {
                if (s_approvalRequiredToolNames.Contains(t.Name))
                {
                    return true;
                }
            }
            return false;
        }

        private static readonly HashSet<string> s_approvalRequiredToolNames = new(StringComparer.Ordinal)
        {
            "Bash", "PowerShell", "RunScript", "Write", "Edit", "NotebookEdit",
            // Phase 7.1:对齐 Claude Code 调度权限默认 —— 调度管理操作(增删改查 + wakeup)默认免审批,
            //   只有 Monitor(等同 Bash 长跑版)需要审批。
            //   决策:LLM 创建 cron / 列出 cron / 删 cron / 排 wakeup 都是元数据操作,
            //   不立即产生外部副作用,且 LLM 已经在持续对话里拥有上下文;反复审批会阻塞流程。
            //   用户可以在 appsettings.json 的 Scheduling.Deny 里显式禁用特定工具。
            "Monitor",
        };

        // Phase 7.1:把可执行命令的工具(Bash / PowerShell / Write / Edit / RunScript / NotebookEdit + Monitor)包成 ApprovalRequiredAIFunction
        //   只包"会修改外部状态"的工具 —— Read/Glob/Grep/Explore/AskUserQuestion/PushNotification/Web*
        //   是只读 / 用户交互,默认不审批(用户可以在 ToolApprovalAgent 的 AutoApprovalRules 显式放行)
        //   Phase 7.1:同 s_approvalRequiredToolNames 同步移除 CronCreate/ScheduleWakeup —— 两边必须保持一致
        //     否则 HasApprovalRequiredTools 判定 true 但 WrapApprovalRequiredTools 不包,会出现
        //     "挂了 ToolApprovalAgent 但没有 ApprovalRequiredAIFunction" 的伪审批(走 Ask fallback 不出审批请求)
        //   CronCreate/CronDelete/CronList/ScheduleWakeup 由工具内部 policy hook(配合默认 Scheduling.Allow 规则)拦截,
        //     不再走 ToolApprovalAgent 这一层。
        //   公开类型 ctor(AIFunction inner),MEAI 10.7 / MAF 1.13 验证过
        private static IEnumerable<AIFunction> WrapApprovalRequiredTools(IReadOnlyList<AIFunction> source)
        {
            var requiresApproval = new HashSet<string>(StringComparer.Ordinal)
            {
                "Bash", "PowerShell", "RunScript", "Write", "Edit", "NotebookEdit",
                "Monitor",
            };
            foreach (var tool in source)
            {
                if (requiresApproval.Contains(tool.Name))
                {
                    yield return new ApprovalRequiredAIFunction(tool);
                }
                else
                {
                    yield return tool;
                }
            }
        }

        // 之前用反射拿 ctor 是为兼容 ApprovalRequiredAIFunction 是 internal 类型的猜想,
        //   实测 MEAI 10.7 该类型是 public sealed + public ctor(AIFunction),直接 new 最简洁。
        //   反射方案保留以备升级时 internal 化,但默认路径走 direct。

        // Phase Z:把 ICommandPermissionPolicy 包成 AutoApprovalRules(返回 true = 放行)
        //   决策:
        //     Allow  -> true  (ToolApprovalAgent 自动放行,FunctionInvokingChatClient 执行工具)
        //     Deny   -> false (ToolApprovalRequestContent 流出,但 ClawCode 在 InputRequest 阶段自动拒,不问用户)
        //     Ask    -> false (流出 ToolApprovalRequestContent,ClawCode yield InputRequest 等用户决定)
        //   抽参逻辑跟 Phase Y4 BashTool 同款(Bash/PowerShell/RunScript 抽 command,Write/Edit 抽 path)
        private Func<ToolAutoApprovalRuleContext, ValueTask<bool>>[] BuildAutoApprovalRules()
        {
            if (_permissions is null)
            {
                return [];
            }
            var evaluate = _permissions;
            return
            [
                ctx => new ValueTask<bool>(EvaluateForTool(ctx.FunctionCallContent, evaluate) == CommandVerdict.Allow),
            ];
        }

        private static CommandVerdict EvaluateForTool(FunctionCallContent fcc, ICommandPermissionPolicy policy)
        {
            // 工具参数可能是 IDictionary<string, object?> 或 AIFunctionArguments 等多种形态
            //   统一抽成 (key, value-string) 列表,policy.Ask/Deny 走 Ask fallback
            //   当前集合:Bash/PowerShell/RunScript(抽 command)/Write/Edit(抽 path)/NotebookEdit(抽 notebook_path)/Monitor(抽 command)
            //   Phase 7.1 移除 CronCreate / ScheduleWakeup —— 它们已经不在 s_approvalRequiredToolNames,
            //     WrapApprovalRequiredTools 不会再把它们包成 ApprovalRequiredAIFunction,
            //     EvaluateForTool 也就不会被 ToolApprovalAgent 调到。
            //     工具内部 policy hook(CronCreateTool/ScheduleWakeupTool 构造器接收 ICommandPermissionPolicy)
            //     仍然是唯一拦截层,配合默认 Scheduling.Allow 通配规则自动放行。
            //
            // Phase 4 fast-path:Monitor 工具的轮询路径。
            //   LLM 在 Monitor 启动后会反复以 Monitor(command="mon-xxxxxx") 调用同一轮询,每次都到
            //   ToolApprovalAgent 这一层被本 EvaluateForTool 拦下。如果直接走 policy.Evaluate,
            //   "mon-xxxxxx" 字符串跟用户 Allow 规则(例如 "Monitor(dotnet *)")永远不会匹配,
            //   结果就是每次 poll 都弹审批(且 ToolApprovalAgent 实际上每次都判 Ask 输出 ToolApprovalRequestContent)。
            //   实际上 MonitorTool.cs:437-488 内部 segment 1a (IsLikelyMonitorId 检查) 已经在工具入口识别
            //   mon-XXXXXX 形态并走轮询分支,根本不会启动新进程 —— 我们在这里放行只影响审批层,不影响
            //   工具执行语义。
            //   判别:见 IsLikelyMonitorPollId —— 必须跟 MonitorTool.IsLikelyMonitorId 严格同步:
            //     长度 10 + "mon-" 前缀 + 6 位 base36 小写字符。如未来 MonitorTool 改 ID 格式
            //     (长度 / 前缀 / base36 → 其它形式),这里必须同步,否则会重新出现"轮询弹审批"的回归。
            if (fcc.Name == "Monitor"
                && TryExtractStringArg(fcc.Arguments, "command", out var monitorCmd)
                && IsLikelyMonitorPollId(monitorCmd))
            {
                return CommandVerdict.Allow;
            }

            var argKey = fcc.Name switch
            {
                "Bash" or "PowerShell" or "RunScript" => "command",
                "Write" or "Edit" => "path",
                "NotebookEdit" => "notebook_path",
                // Phase 7.1:Monitor 等同 Bash 长跑版 —— 仍走审批 + 抽 command
                "Monitor" => "command",
                // Phase 7.1 移除 CronCreate / ScheduleWakeup —— 它们不再走 ToolApprovalAgent,
                //   拦截下沉到工具内部 policy hook(配合默认 Scheduling.Allow 规则自动放行)
                _ => null,
            };
            if (argKey is null)
            {
                // 不在我们的白名单里(Read/Glob/Grep/Explore/AskUserQuestion 等)
                //   走 Ask 默认 —— 让 ToolApprovalRequestContent 流出去,ClawCode 透传给用户
                return CommandVerdict.Ask;
            }
            string commandLike;
            try
            {
                commandLike = ExtractStringArg(fcc.Arguments, argKey);
            }
            catch
            {
                return CommandVerdict.Ask;
            }
            return policy.Evaluate(fcc.Name, commandLike).Verdict;
        }

        // 同步约束:本方法必须与 MonitorTool.cs:477-488 (IsLikelyMonitorId) 保持完全等价。
        //   如果未来 MonitorTool 改 monitor id 格式(长度/前缀/base36 范围),必须同步修改这里,
        //   否则会出现轮询路径再次被审批拦截的回归。
        //   判定:command.Length == 10 && command[0..3] == "mon-" && [4..9] 全是 [0-9a-z]。
        //   不复制 MonitorTool 内部完整实现,以本方法作为本类的权威等价实现(命名与 MonitorTool 对齐)。
        private static bool IsLikelyMonitorPollId(string? command)
        {
            if (command is null || command.Length != 10) return false;
            if (command[0] != 'm' || command[1] != 'o' || command[2] != 'n' || command[3] != '-') return false;
            for (int i = 4; i < command.Length; i++)
            {
                char c = command[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z');
                if (!ok) return false;
            }
            return true;
        }

        // 抽 argKey 对应的字符串值(用 TryGetValue 判 null,供 fast-path 使用)。
        //   不抛异常 —— 取不到直接返 false。
        private static bool TryExtractStringArg(IDictionary<string, object?>? arguments, string key, out string value)
        {
            value = string.Empty;
            if (arguments is null || !arguments.TryGetValue(key, out var v) || v is null)
            {
                return false;
            }
            string? s = v switch
            {
                string str => str,
                System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString(),
                _ => v.ToString(),
            };
            if (string.IsNullOrEmpty(s))
            {
                return false;
            }
            value = s;
            return true;
        }

        private static string ExtractStringArg(IDictionary<string, object?>? arguments, string key)
        {
            if (arguments is null || !arguments.TryGetValue(key, out var v) || v is null)
            {
                // 拿不到合法 command/path → 当作 Ask(让用户拍板)
                return string.Empty;
            }
            return v switch
            {
                string s => s,
                System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString() ?? string.Empty,
                _ => v.ToString() ?? string.Empty,
            };
        }

        // Phase 7+:按 SummarizationMode 映射到 MAF CompactionStrategy
        //   - Off      -> null (不挂 provider,MAF 默认行为,history 无限增长)
        //   - Truncate -> TruncationCompactionStrategy(MessagesExceed(40), minimumPreservedGroups: 40)
        //                 限 40 条非 system 消息,丢最老,保留 system + 工具调用原子组
        //   - Llm      -> SummarizationCompactionStrategy(_chatClient, trigger, minimumPreservedGroups: 6)
        //                 maxTokens 非 null -> trigger=TokensExceed(maxTokens);null -> 兜底走 MessagesExceed(20)
        //   全部标 [Experimental(MAAI001)],跟 ToolApprovalAgent 同款 #pragma 包裹
        //   配置面兼容:用户 appsettings.json 写 "Agent.Summarization=truncate" 仍可读,
        //     枚举本身不动,只在 AgentFactory 内部映射成 CompactionStrategy
#pragma warning disable MAAI001
        private CompactionStrategy? BuildCompactionStrategy(SummarizationMode mode, int? maxTokens)
        {
            return mode switch
            {
                SummarizationMode.Off => null,
                SummarizationMode.Truncate => new TruncationCompactionStrategy(
                    CompactionTriggers.MessagesExceed(40),
                    minimumPreservedGroups: 40),
                SummarizationMode.Llm => new SummarizationCompactionStrategy(
                    _chatClient,
                    maxTokens is null
                        ? CompactionTriggers.MessagesExceed(20)
                        : CompactionTriggers.TokensExceed(maxTokens.Value),
                    minimumPreservedGroups: 8),
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "未知 SummarizationMode"),
            };
        }
#pragma warning restore MAAI001

        // Phase 7+:把 CompactionStrategy 包成 AIContextProvider 列表(挂 ChatClientAgentOptions.AIContextProviders)
        //   strategy null -> 返空数组(等价不挂 provider,MAF 默认不压缩)
        //   strategy 非空 -> [new CompactionProvider(strategy)](自动每次 InvokingAsync 跑压缩)
        //   /compact 显式触发走 ClawCode.CompactAsync,直接调 CompactionProvider.CompactAsync 静态 helper
#pragma warning disable MAAI001
        private static IReadOnlyList<AIContextProvider> BuildCompactionProvider(CompactionStrategy? strategy)
        {
            if (strategy is null)
            {
                return Array.Empty<AIContextProvider>();
            }
            return new[] { new CompactionProvider(strategy) };
        }
#pragma warning restore MAAI001
    }
}
