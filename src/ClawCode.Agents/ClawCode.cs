using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using static ClawCode.Core.Observability.FrameworkEvent;
using MafAgent = Microsoft.Agents.AI;

namespace ClawCode.Agents
{
    /// <summary>
    /// 这是核心 —— MAF ChatClientAgent 包成我们的 IClawAgent。
    /// IClawAgent 的 MAF 实现。内部包一个 ChatClientAgent(MAF 提供),
    /// 把 MAF 的流式输出
    /// </summary>
    public sealed class ClawCode : IClawAgent
    {
        private readonly MafAgent.AIAgent _innerAgent;        // MAF 包好的 agent,真正干活的人
        private readonly AgentConfig _config;                 // 业务配置(人设/工具集/工作区)
        private readonly IFrameworkTrace _trace;              // 事件总线(Phase 8 才真正用)
        private readonly IFrameworkApprovalCallback _approvalCallback;  // 审批回调(Phase 7 才用)
        private readonly SessionId _sessionId;                // 我们自己的会话 id,跟 MAF 的 _session 不是一个东西!
        private readonly SummarizationMode _summarization;    // Phase 20:压缩模式(从 AgentFactory 透传) -- 仅用于 CompactAsync 的 strategyName 文案
        // Phase 7+:MAF Compaction 策略实例(替代旧 ChatReducer 装配)。
        //   null = SummarizationMode.Off,CompactAsync 走 "off" 分支(no-op)
        //   非 null = CompactAsync 调 CompactionProvider.CompactAsync 静态 helper 跑一次压缩
        #pragma warning disable MAAI001
        private readonly CompactionStrategy? _compactionStrategy;
#pragma warning restore MAAI001
        // Phase Z:命令级权限策略 -- 主循环用来区分 ToolApprovalRequestContent 的 Deny(自动拒)/Ask(问用户)
        //   null = 没接 ToolApprovalAgent(老行为 / 单测场景),所有 ToolApprovalRequestContent 都走 Ask
        private readonly ICommandPermissionPolicy? _permissions;
        // Phase 4:todo 状态存储 -- SendAsync 每轮自动注入当前 todo 状态作为 <system-reminder>
        //   null = 不注入(向后兼容 Subagent / 单测 / 老调用方)
        //   非 null = todoStore 有内容时才注入(空列表不注入,省 token)
        private readonly ITodoStore? _todoStore;
        // 构造时计算一次的 AgentId —— 避免表达式属性每次访问都生成新 ID
        //   之前用 `Id => string.IsNullOrWhiteSpace(_config.Id.Value) ? AgentId.New() : _config.Id;`
        //   每次读 Id 都跑三元表达式,_config.Id 为空时每次都 AgentId.New(),会破坏 Id 稳定性
        //   (外部用 Id 做 session/trace key 的话,每次读都不一样,关联会断)
        private readonly AgentId _id;
        private MafAgent.AgentSession? _session;              // MAF 的 session,真正存聊天历史的地方
        // Phase Z:挂起-恢复状态
        //   _hasPendingInputRequest=true 表示上次 SendAsync 以 InputRequest chunk 结束,等 ContinueAsync 恢复
        //   _lastRequestId 关联 MAF ToolApprovalRequestContent.RequestId,ContinueAsync 带的 response 要对上
        private bool _hasPendingInputRequest;
        private string? _lastRequestId;
        private bool _disposed;

        // 工具调用 args / result 序列化用的共享 options -- Encoder 用 UnicodeRanges.All,
        //   覆盖所有 CJK / emoji / RTL;TracePanel / SessionStore / 决策日志看到的是原文,不是 \uXXXX 转义
        //   不用 UnsafeRelaxedJsonEscaping:那会放行 < > &,SessionStore 落盘的 JSON 会被 grep + /sessions 读回,保留 HTML-meta 转义更稳
        internal static readonly JsonSerializerOptions s_argsJsonOpts = new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(
                System.Text.Unicode.UnicodeRanges.All)
        };

        public ClawCode(MafAgent.AIAgent innerAgent, AgentConfig config, IFrameworkTrace trace, IFrameworkApprovalCallback approvalCallback, SummarizationMode summarization = SummarizationMode.Truncate,
#pragma warning disable MAAI001
            CompactionStrategy? compactionStrategy = null,
#pragma warning restore MAAI001
            ICommandPermissionPolicy? permissions = null,
            ITodoStore? todoStore = null)
        {
            _innerAgent = innerAgent ?? throw new ArgumentNullException(nameof(innerAgent));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _trace = trace ?? throw new ArgumentNullException(nameof(trace));
            _approvalCallback = approvalCallback ?? throw new ArgumentNullException(nameof(approvalCallback));
            _sessionId = SessionId.New();
            _summarization = summarization;
            _compactionStrategy = compactionStrategy;
            _permissions = permissions;
            _todoStore = todoStore;
            // 构造期计算一次:空 Id 用新生成的(每次实例都稳定),非空直接透传 config 里的
            _id = string.IsNullOrWhiteSpace(_config.Id.Value) ? AgentId.New() : _config.Id;
        }


        public AgentId Id => _id;

        public string Name => string.IsNullOrWhiteSpace(_config.Name) ? "ClawCode" : _config.Name;

        /// <summary>
        /// 内部 MAF <c>AIAgent</c> 引用 —— 仅供 Phase 1.3 <c>NamedAgentRegistry</c> 装配层取出注册。
        /// 平时调用方用 <see cref="IClawAgent"/> 接口即可,无需触达 MAF 类型。
        /// </summary>
        public Microsoft.Agents.AI.AIAgent InnerAgent => _innerAgent;

        public SessionId CurrentSessionId => _sessionId;

        /// <summary>
        /// 当前 agent 是否处于"等待用户输入"的挂起状态。
        /// true = 上次 SendAsync 以 <see cref="AgentStreamChunk.InputRequest"/> 结束,等待 <see cref="ContinueAsync"/> 恢复。
        /// false = 上一轮已 TurnComplete,下次应走 <see cref="SendAsync"/>。
        /// </summary>
        public bool HasPendingInputRequest => _hasPendingInputRequest;

        public async ValueTask DisposeAsync()
        {
            //先释放 session,再释放 agent —— 反过来不行,session 内部可能持有对 agent 的引用。
            if (_disposed) return;
            _disposed = true;
            if (_session is IAsyncDisposable sessionDisposable)
            {
                await sessionDisposable.DisposeAsync().ConfigureAwait(false);
                _session = null;
            }
            if (_innerAgent is IAsyncDisposable agentDisposable)
            {
                await agentDisposable.DisposeAsync().ConfigureAwait(false);
            }
        }

        // 抛弃当前会话,下次 SendAsync 走 _session == null 分支自动 new 一个
        //   旧 session 是 IAsyncDisposable:必须 await DisposeAsync 释放内部状态(MAF
        //   session 在 state bag 里挂着的 chat history / provider 引用都得清),
        //   不能直接 _session=null 让 GC 兜底(GC 不调用 DisposeAsync,可能泄漏句柄/连接)
        //   改成 async Task:跟 IClawAgent 接口签名兼容,调用方 await 即可
        public async Task ResetSessionAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var old = _session;
            _session = null;   // 先清字段,再异步释放(防 Dispose 期间 SendAsync 误用)
            if (old is IAsyncDisposable disposable)
            {
                try
                {
                    await disposable.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // 释放失败吞掉 —— /reset 是 best-effort 释放,不能让用户用不了 /reset
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        // 序列化当前 MAF session 为 JSON 字符串
        //   无活跃 session → 返回 null(刚启动没聊过天,save 没意义)
        //   MAF.SerializeSessionAsync 走 AgentRunContext 拿到当前 session 引用(我们没传 session 参数)
        public async ValueTask<string?> SerializeSessionAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (_session is null) return null;
            // GetRawText():JsonElement → 紧凑 JSON 字符串,落盘用紧凑格式省空间
            var je = await _innerAgent.SerializeSessionAsync(_session, cancellationToken: cancellationToken).ConfigureAwait(false);
            return je.GetRawText();
        }

        // 从 JSON 字符串恢复 MAF session
        //   1) 先释放旧 session(若存在):MafAgent.AgentSession 是 IAsyncDisposable,直接覆盖
        //      字段会让旧 session 内部 state bag / chat history 引用泄漏
        //   2) JsonDocument.Parse 把 string → JsonElement(MAF 接口需要)
        //   3) DeserializeSessionAsync 返回新 session,存进 _session
        //   JSON 解析失败 / 解析成功但 MAF 返 null → 返回 false(让 UI 提示"会话文件损坏")
        public async ValueTask<bool> RestoreSessionAsync(string sessionJson, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            try
            {
                using var doc = JsonDocument.Parse(sessionJson);
                // 0 长度或非 object → 不是 MAF 序列化的形状
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                // 释放旧 session(若有):跟 ResetSessionAsync 同样的 dispose 收口
                var old = _session;
                _session = null;
                if (old is IAsyncDisposable disposable)
                {
                    try
                    {
                        await disposable.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // 释放失败吞掉 —— /resume 拿到损坏 session 时不该因为旧 session 释放失败
                        // 反而把 /resume 整个干挂
                    }
                }
                _session = await _innerAgent.DeserializeSessionAsync(doc.RootElement, cancellationToken: cancellationToken).ConfigureAwait(false);
                return _session is not null;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// 拿当前 session 的 in-memory messages 转成 UI 简化形态(IpcChatMessage:role + text)。
        /// resume 后 VSCode 插件靠这个还原历史对话 webview -- 不返回完整 ChatMessage,避免泄漏
        /// tool call / function call 内部细节给前端。
        ///   - 无 session 或 in-memory history 拿不到 -> 返空数组(别让调用方崩)
        ///   - 只取 TextContent 拼成单字符串;非文本内容(图片/函数调用)按 [非文本] 占位
        ///   - Tool 角色的 tool result 文本也保留(用户能看见工具输出)
        /// </summary>
        public IReadOnlyList<IpcChatMessage> GetMessagesForUi()
        {
            ThrowIfDisposed();
            if (_session is null) return Array.Empty<IpcChatMessage>();
            if (!AgentSessionExtensions.TryGetInMemoryChatHistory(_session, out var messages))
            {
                return Array.Empty<IpcChatMessage>();
            }
            var result = new List<IpcChatMessage>(messages.Count);
            foreach (var m in messages)
            {
                var role = m.Role.Value switch
                {
                    "user" => "user",
                    "assistant" => "assistant",
                    "system" => "system",
                    "tool" => "tool",
                    _ => "other",
                };
                var sb = new System.Text.StringBuilder();
                foreach (var c in m.Contents)
                {
                    if (c is TextContent tc)
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(tc.Text);
                    }
                    else
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append("[非文本内容]");
                    }
                }
                result.Add(new IpcChatMessage(role, sb.ToString()));
            }
            return result;
        }

        public async IAsyncEnumerable<AgentStreamChunk> SendAsync(string userMessage, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (_session is null)
            {
                _session = await _innerAgent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
                // Phase 8:publish SessionStarted —— 每个 user 回合(从 _session=null 到下次 /reset)只 publish 一次
                //   给 trace 面板/审计一个"会话起点"信号,后续 ToolInvoking 等事件都基于这个 session
                //   await 不是 fire-and-forget:保证事件按因果顺序到订阅者,无界 channel 写不会阻塞
                await _trace.PublishAsync(new SessionStarted(Id,_sessionId), cancellationToken).ConfigureAwait(false);
            }

            // 准备要发给 LLM 的 message —— 首轮是 user 输入
            //   重试时改写成 "你刚才泄漏了 XML,这是错误示范,请重发" 的 system-style 反馈
            //   用 ChatMessage 数组而不是单 message:让 MAF 把它当成"用户上一轮的反馈"加入 history
            var pendingMessages = new List<ChatMessage>
            {
                new(ChatRole.User, userMessage),
            };
            // Phase 4:注入当前 todo 状态 reminder(类似 Claude Code 的 <system-reminder>)
            //   只在 todoStore 非空且有 todo 时注入(空列表不注入,省 token)
            //   用 ChatRole.User + <system-reminder> 标签(跟 Claude Code 一致;不用 ChatRole.System
            //   因为 OpenAI 协议下 System role 在某些模型会被忽略或特殊处理)
            //   todoStore 为 null 时(Subagent / 单测 / 老调用方)不注入,行为向后兼容
            if (_todoStore is not null)
            {
                var todos = _todoStore.GetAll();
                if (todos.Count > 0)
                {
                    var reminder = BuildTodoReminder(todos);
                    pendingMessages.Add(new ChatMessage(ChatRole.User, reminder));
                }
            }
            // 最多重试 1 次(总共 2 次 RunStreamingAsync)。Cap=2 是经验值:
            //   泄漏率 <50% 时 1 次 retry 足够;模型持续泄漏时 stop retry 让 UI 显示 [Format Error]
            //   防 LLM 死循环烧 token,跟 UseFunctionInvocation 的 MaximumIterationsPerRequest 同思路
            const int MaxAttempts = 2;
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 维护 CallId → (Name, ArgsJson) 的局部映射。
                // FunctionResultContent 不携带 name/args,必须靠这个反查。
                // 不同 SendAsync 调用之间 CallId 不共享,所以是局部变量,不是字段。
                var callMeta = new Dictionary<string, (string Name, string ArgsJson,Stopwatch Sw)>(StringComparer.Ordinal);

                // <think>...</think> 解析状态机:DeepSeek / QwQ 等模型把 CoT 塞进
                // 普通 TextContent 的 <think> 标签里,必须在 backend 拆出来作为独立 Reasoning chunk
                // 推给渲染层 —— 不然 WebView/TUI 都只能当正文打印,折叠不了
                // tagBuf 跨 chunk 累积:chunk 边界可能正好切在 "<thi" 这种半截标签
                var inThink = false;
                var tagBuf = new StringBuilder();
                // 泄漏工具调用解析的跨 chunk 缓冲:模型偶尔把内部 XML 当文本流,需要状态机续接半截块
                // null 表示没未完成块;非 null 表示上次尾巴含未闭合的 <invoke
                string? leakedPending = null;
                // 本轮是否检测到泄漏。Found = true → 末尾不 yield TurnComplete,改成注入 retry message 后再 RunStreamingAsync 一次
                var leakedThisRun = false;
                var leakedToolNames = new List<string>();  // 用来生成 retry 反馈 message

                // RunStreamingAsync 一次(messages 是当前要发的列表,首轮 = user,retry 轮 = [user 原, retry 反馈])
                await foreach (var update in _innerAgent.RunStreamingAsync(pendingMessages, _session, cancellationToken: cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            //MAF 流式返回的是 AgentResponseUpdate,它有一个 Contents 属性 —— 一帧里可能塞多个内容(text + 工具调用 + usage + reasoning + ...)。
                            //TextContent 拆 <think> 标签后走 Text / Reasoning 两条 chunk;UsageContent 转 Usage chunk 给渲染层实时显示
                            case TextContent text when !string.IsNullOrEmpty(text.Text):
                                // (1) 先剥掉模型意外泄漏的 <invoke>...</invoke> 块(已剥 wrapper)
                                //   兜底适配:某些模型(MiniMax / DeepSeek 等)偶尔会把它内部 native XML 工具调用格式
                                //   当成文本流式输出,OpenAI 协议下 MAF 看不到这些块当工具调用
                                //   剥掉后:从剥离产物里提取工具名 + 参数,合成 ToolCall chunk 给渲染层
                                //   MAF 不会执行这些合成调用 —— 下一轮(retry)让 LLM 用 OpenAI tool_calls 重新调
                                var (cleanedText, leakedCalls) = LeakedToolCallParser.Process(text.Text, ref leakedPending);
                                foreach (var leakedCall in leakedCalls)
                                {
                                    // 标 flag + 记录工具名 —— 末尾用来生成 retry message
                                    leakedThisRun = true;
                                    leakedToolNames.Add(leakedCall.ToolName);
                                    // 先 yield ToolCall —— 渲染层知道 LLM 决定调啥工具
                                    yield return leakedCall;
                                    // 再 yield 一条"失败"的 ToolResult,渲染层打印 [Format Error] 提示
                                    //   视觉上把"泄漏的调用"补成完整 ToolCall/ToolResult 对,聊天气泡不断
                                    yield return new AgentStreamChunk.ToolResult(
                                        leakedCall.ToolName,
                                        ResultText: "[Format Error] Leaked native-XML tool call (rendered only). MAF cannot execute XML blocks; please retry via OpenAI tool_calls protocol.",
                                        IsSuccess: false);
                                    // trace:tool.leaked 让 /checkpoint 能查到泄漏历史
                                    await _trace.PublishAsync(new DecisionRecorded(
                                        Decision: "tool.leaked",
                                        Context: leakedCall.ToolName,
                                        Outcome: "format-error",
                                        DurationMs: 0), cancellationToken).ConfigureAwait(false);
                                }
                                // (2) 拆 <think>...</think>:同一段 TextContent 可能含多段(reasoning↔正文切换)
                                //   解析后逐段 yield —— 渲染层拿到的就是分类好的流,不用自己再判标签
                                foreach (var seg in ParseThinkSegments(cleanedText, ref inThink, tagBuf))
                                {
                                    if (seg.IsReasoning)
                                    {
                                        yield return new AgentStreamChunk.Reasoning(seg.Content);
                                        await _trace.PublishAsync(new TextEmitted(seg.Content), cancellationToken).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        yield return new AgentStreamChunk.Text(seg.Content);
                                        await _trace.PublishAsync(new TextEmitted(seg.Content), cancellationToken).ConfigureAwait(false);
                                    }
                                }
                                break;

                            case FunctionCallContent fc:
                                var argsJson = JsonSerializer.Serialize(fc.Arguments, s_argsJsonOpts);
                                // 启 Stopwatch —— 从 fc 这一刻开始计时,到对应 fr 那刻算 elapsed
                                //   放在字典 value 里,跟 (Name, ArgsJson) 一起,fr 时一起取出来
                                callMeta[fc.CallId] = (fc.Name, argsJson, Stopwatch.StartNew());
                                yield return new AgentStreamChunk.ToolCall(fc.Name, argsJson);
                                // Phase 8:publish ToolInvoking —— LLM 决定调工具的那一刹那(还没真跑)
                                //   跟 ToolResult chunk 不同:ToolInvoking 是"决定",ToolResult 是"跑完"
                                //   trace 面板可以靠这两个事件 + 它们的 elapsedMs 算"工具执行耗时"
                                //   注意:ToolInvoking publish 在 yield 之后(同 Tools 调一次,ToolCompleted 在 fr 时)
                                await _trace.PublishAsync(new ToolInvoking(fc.Name, argsJson), cancellationToken).ConfigureAwait(false);
                                // Phase C:DecisionRecorded("tool.invoke") —— 工具被调用的决策点
                                //   跟 ToolInvoking 的差别:ToolInvoking 偏"trace 信号",DecisionRecorded 偏"决策日志"
                                //   /checkpoint 会从缓冲里取 DecisionRecorded(不取 ToolInvoking)拼快照
                                //   duration=0(调用瞬间,无耗时)
                                await _trace.PublishAsync(new DecisionRecorded(
                                    Decision: "tool.invoke",
                                    Context: $"{fc.Name}({TruncateArgs(argsJson, 50)})",
                                    Outcome: "called",
                                    DurationMs: 0), cancellationToken).ConfigureAwait(false);
                                break;

                            case FunctionResultContent fr:
                                // 反查:Result 只携带 CallId,name/args/stopwatch 从 callMeta 里找
                                //   "(unknown)" fallback 保留:如果 MAF 推来 fr 但没对应 fc(理论不该发生,防御性)
                                var (name, _, sw) = callMeta.TryGetValue(fr.CallId, out var meta)
                                    ? meta
                                    : ("(unknown)", "{}", Stopwatch.StartNew());
                                // 停 stopwatch + 算 elapsed —— 真正"工具执行耗时"
                                sw.Stop();
                                var elapsedMs = sw.ElapsedMilliseconds;
                                // fr.Result 是 object?,可能是 string 也可能是其他类型,统一序列化为字符串
                                var resultText = fr.Result switch
                                {
                                    null => "(no result)",
                                    string s => s,
                                    System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString() ?? "(empty)",
                                    _ => JsonSerializer.Serialize(fr.Result, s_argsJsonOpts)
                                };
                                var isError = fr.Exception is not null;
                                yield return new AgentStreamChunk.ToolResult(name, resultText, !isError);
                                //   Phase 8:publish ToolCompleted —— 工具跑完的那一刹那
                                //   带 elapsedMs(用 stopwatch 算的)—— trace 面板可以据此给慢工具标红
                                //   isError=true 表示 fr.Exception != null,跟 ToolResult 的 IsSuccess 是反义
                                //   不抛:PublishAsync 失败极罕见(无界 channel 写),生产级可以省 try/catch
                                await _trace.PublishAsync(new ToolCompleted(name, isError, elapsedMs), cancellationToken).ConfigureAwait(false);
                                // Phase C:DecisionRecorded("tool.completed") —— 工具完成的决策点
                                //   outcome=success/error(供 /checkpoint 后续过滤"哪些工具失败了")
                                //   durationMs 复用 stopwatch 算的 elapsedMs
                                await _trace.PublishAsync(new DecisionRecorded(
                                    Decision: "tool.completed",
                                    Context: name,
                                    Outcome: isError ? "error" : "success",
                                    DurationMs: (int)elapsedMs), cancellationToken).ConfigureAwait(false);
                                break;
                            case UsageContent usage:
                                // UsageContent.Details 携带 token 计数(MAF OpenAI 实现累加)
                                //   InputTokenCount / OutputTokenCount 是 nullable int —— provider 不返回时为 null
                                //   推 Usage chunk 给渲染层实时刷新,渲染层自行累加 / 显示
                                var details = usage.Details;
                                var inTok = (int)(details?.InputTokenCount ?? 0);
                                var outTok = (int)(details?.OutputTokenCount ?? 0);
                                var totalTok = (int)(details?.TotalTokenCount ?? 0);
                                yield return new AgentStreamChunk.Usage(inTok, outTok, totalTok);
                                break;
                            // Phase Z:ToolApprovalAgent 流出 ToolApprovalRequestContent -- 工具调用需要审批
                            //   1) 调 _permissions.Evaluate 拿 verdict:
                            //      - Deny -> 构造 approved=false 的 ToolApprovalResponseContent,继续流(不挂起)
                            //      - Ask  -> yield InputRequest chunk + yield break(挂起,等用户决定)
                            //   2) Ask 路径清 _hasPendingInputRequest=true 让 ChatLoop 检测到挂起状态
                            //   注:AutoApprovalRule 已把 policy.Allow 决策落地,这里只处理 Deny/Ask
                            case ToolApprovalRequestContent approval when approval.ToolCall is FunctionCallContent fc:
                                var commandLike = ExtractCommandLikeArg(fc.Name, fc.Arguments);
                                var verdict = _permissions?.Evaluate(fc.Name, commandLike);
                                if (verdict?.Verdict == CommandVerdict.Deny)
                                {
                                    // 自动拒绝:不挂起,流继续
                                    await _trace.PublishAsync(new InputRequestResolved(approval.RequestId, "auto-denied"), cancellationToken).ConfigureAwait(false);
                                    var denyResponse = approval.CreateResponse(approved: false, verdict?.Reason ?? "blocked by policy");
                                    // 把 deny response 包成 user message,放进 pendingMessages 让下一轮 RunStreamingAsync 收到
                                    //   不 append 到当前流(MAF 已 yield break) -- 改用本轮 attempt 重新跑 RunStreamingAsync
                                    pendingMessages = [new ChatMessage(ChatRole.User, [denyResponse])];
                                    // 通知渲染层:Deny 自动拒了(不挂起)
                                    await _trace.PublishAsync(new DecisionRecorded(
                                        Decision: "tool.auto-denied",
                                        Context: $"{fc.Name}({TruncateArgs(JsonSerializer.Serialize(fc.Arguments, s_argsJsonOpts), 50)})",
                                        Outcome: "denied",
                                        DurationMs: 0), cancellationToken).ConfigureAwait(false);
                                    continue;  // 跳出当前 attempt,下一轮 attempt 跑 RunStreamingAsync 把 deny response 喂给 LLM
                                }
                                // Ask 路径:yield InputRequest + yield break,挂起等用户决定
                                _hasPendingInputRequest = true;
                                _lastRequestId = approval.RequestId;
                                await _trace.PublishAsync(new InputRequestEmitted(approval.RequestId, fc.Name), cancellationToken).ConfigureAwait(false);
                                yield return new AgentStreamChunk.InputRequest(
                                    approval.RequestId,
                                    fc.Name,
                                    JsonSerializer.Serialize(fc.Arguments, s_argsJsonOpts),
                                    approval);
                                yield break;
                        }
                    }
                }

                // 末尾:泄漏且还没到 cap → 注入 retry message 再 RunStreamingAsync 一次
                if (leakedThisRun && attempt < MaxAttempts)
                {
                    // 通知渲染层:用户在看的输出中间插一条"正在重试"状态条
                    //   reason 包含工具名让用户知道"为啥重试",不暴露 XML 原文(已剥)
                    var toolList = string.Join(", ", leakedToolNames.Distinct());
                    yield return new AgentStreamChunk.AutoRetry($"模型把 {toolList} 泄漏成 native XML,已合成失败 ToolResult,正在要求 LLM 重试。");
                    // 拼 retry message —— 用 System role 让 LLM 把它当"系统反馈"接收
                    //   不是 ToolResult(那是 tool 的反馈);也不是 User(那是真用户的输入)
                    //   System message 在 OpenAI 协议下会被 model 看到并影响下一轮 tool_calls 协议选择
                    var retryMessage = new ChatMessage(
                        ChatRole.System,
                        $"你刚才的响应里有工具调用泄漏成了 native XML(如 <invoke name=\"{leakedToolNames[0]}\"> 或 <tool_call>...</tool_call>),MAF 无法识别,本轮已失败。\n" +
                        $"请用 OpenAI tool_calls 协议重发同一调用 —— 工具名不变、参数 JSON 不变,只是必须由 API 的 tool_calls 字段承载,不能再写成文本。\n" +
                        $"提示:用户那边已经看到了 [Format Error] 占位渲染,这是兜底输出,你不需要在文本里再次粘贴 XML。");
                    // 替换 messages 列表:把"刚才的请求"留下,追加 retry 反馈
                    //   注意:首轮 userMessage 已通过 pendingMessages[0] 发给 MAF;MAF 内部已经把它写进 session
                    //   这里只需追加 retry 反馈,让 MAF 在同一 session 内继续对话
                    pendingMessages = [retryMessage];
                    continue;  // 继续 attempt 循环,再 RunStreamingAsync 一次
                }

                // 走到这里 = 没泄漏,或已到 cap(泄漏但放弃)→ 终止本次 SendAsync
                break;
            }
            yield return new AgentStreamChunk.TurnComplete();
        }
        // Phase 7+:手动压缩当前会话历史(替代旧 ChatReducer.ReduceAsync 路径)
        //   1) 拿当前 session 的 in-memory messages(AgentSessionExtensions.TryGetInMemoryChatHistory)
        //   2) 调 CompactionProvider.CompactAsync(_compactionStrategy, messages, null, ct) 静态 helper
        //      等价于"跑一次 strategy.CompactCoreAsync,把压缩后的 messages 拿回来"
        //   3) 把结果写回 session(AgentSessionExtensions.SetInMemoryChatHistory)
        //
        //   边界:
        //   - 无 session -> 返 (0, 0, "no session")
        //   - _compactionStrategy null(summarization=Off) -> 返当前消息数,strategy="off"
        //   - LLM 摘要失败(SummarizationCompactionStrategy 内部 catch,IsExcluded 还原) -> 走原 list 路径
        public async Task<CompactResult> CompactAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (_session is null)
            {
                return new CompactResult(0, 0, "no session");
            }
            if (!AgentSessionExtensions.TryGetInMemoryChatHistory(_session, out var messages))
            {
                return new CompactResult(0, 0, "no in-memory history");
            }
            if (_compactionStrategy is null)
            {
                return new CompactResult(messages.Count, messages.Count, "off");
            }
            var strategyName = _summarization switch
            {
                SummarizationMode.Off => "off",
                SummarizationMode.Truncate => "truncate",
                SummarizationMode.Llm => "llm",
                _ => "unknown"
            };
            try
            {
#pragma warning disable MAAI001
                var compacted = await CompactionProvider.CompactAsync(
                    _compactionStrategy, messages, logger: null, cancellationToken).ConfigureAwait(false);
#pragma warning restore MAAI001
                var compactedList = compacted as IList<ChatMessage> ?? compacted.ToList();
                AgentSessionExtensions.SetInMemoryChatHistory(_session, compactedList.ToList());
                return new CompactResult(messages.Count, compactedList.Count, strategyName);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return new CompactResult(messages.Count, messages.Count, "error");
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ClawCode));
            }
        }

        // JSON args 截断 —— DecisionRecorded context 太长 trace 表格撑爆
        //   50 字符够 LLM 看"调了啥参数",长 JSON/长路径截断即可
        private static string TruncateArgs(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";

        // Phase 4:拼当前 todo 状态的 <system-reminder> 字符串(对标 Claude Code 的 system-reminder 语义)
        //   每轮 SendAsync 注入一次,让 LLM 在 plan/execute 时始终看到"当前在做什么、下一步是什么"
        //   格式:
        //     <system-reminder>
        //     Current todo list:
        //       [x] <completed content>
        //       [~] <in-progress content> (in progress: <activeForm>)
        //       [ ] <pending content>
        //     Update with TodoWrite tool when status changes.
        //     </system-reminder>
        //   [x]=completed / [~]=in_progress / [ ]=pending -- 视觉上跟 markdown 任务列表一致
        //   in_progress 项额外带 ActiveForm("正在做什么"的进行时),其它状态不带(省 token)
        //   由 SendAsync 在 todoStore 有内容时调用,空列表不调用(由调用方保证)
        //   显式 fully-qualified TodoItem:Microsoft.Agents.AI 也定义了同名 TodoItem,避免歧义
        private static string BuildTodoReminder(IReadOnlyList<Core.Models.TodoItem> todos)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<system-reminder>");
            sb.AppendLine("Current todo list:");
            foreach (var t in todos)
            {
                // Status 是 string(不是 enum):LLM JSON 直接透传,switch 用字符串模式匹配
                //   "completed" / "in_progress" / 其他(p含 pending 也走这里 -- 默认 "[ ]")
                var mark = t.Status switch
                {
                    TodoStatuses.Completed => "[x]",
                    TodoStatuses.InProgress => "[~]",
                    _ => "[ ]",
                };
                var line = $"  {mark} {t.Content}";
                if (t.Status == TodoStatuses.InProgress)
                {
                    line += $" (in progress: {t.ActiveForm})";
                }
                sb.AppendLine(line);
            }
            sb.AppendLine("Update with TodoWrite tool when status changes.");
            sb.AppendLine("</system-reminder>");
            return sb.ToString();
        }

        // 从 FunctionCallContent.Arguments 抽 policy.Evaluate 用的 command/path 字段
        //   Bash/PowerShell/RunScript 抽 "command",Write/Edit 抽 "path",其它返空串(让 policy 默认 Ask)
        //   跟 AgentFactory.EvaluateForTool 的同名逻辑同源,这里单写一份避免跨程序集 internal 依赖
        private static string ExtractCommandLikeArg(string toolName, IDictionary<string, object?>? arguments)
        {
            var key = toolName switch
            {
                "Bash" or "PowerShell" or "RunScript" => "command",
                "Write" or "Edit" => "path",
                _ => null,
            };
            if (key is null || arguments is null || !arguments.TryGetValue(key, out var v) || v is null)
            {
                return string.Empty;
            }
            return v switch
            {
                string s => s,
                System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString() ?? string.Empty,
                _ => v.ToString() ?? string.Empty,
            };
        }

        // Phase Z:用用户输入的审批响应恢复挂起的 agent,继续产出 AgentStreamChunk 流。
        //   调用前置:_hasPendingInputRequest==true(否则 throw InvalidOperationException)。
        //   response 包成 ChatMessage(ChatRole.User, [response]) 喂给 _innerAgent.RunStreamingAsync,
        //   MAF ToolApprovalAgent 收到 response 后内部判断:
        //     - ToolApprovalResponseContent(approved=true)  -> 放行对应 ToolCall,工具执行,继续 yield ToolResult/Text
        //     - ToolApprovalResponseContent(approved=false) -> 把拒绝结果塞回 FunctionResultContent,LLM 看到"被拒",决定下一步
        //     - AlwaysApproveToolApprovalResponseContent    -> 把规则写入 ToolApprovalState.Rules,以后同工具同参数自动放行
        //   流可能再次以 InputRequest 结束(批量审批场景)。
        public async IAsyncEnumerable<AgentStreamChunk> ContinueAsync(AIContent response, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (!_hasPendingInputRequest)
            {
                throw new InvalidOperationException("No pending InputRequest to continue. Call SendAsync first.");
            }
            if (_session is null)
            {
                _hasPendingInputRequest = false;
                yield break;
            }

            var callMeta = new Dictionary<string, (string Name, string ArgsJson, Stopwatch Sw)>(StringComparer.Ordinal);
            var inThink = false;
            var tagBuf = new StringBuilder();
            string? leakedPending = null;

            var continueMessages = new List<ChatMessage>
            {
                new(ChatRole.User, [response]),
            };

            await foreach (var update in _innerAgent.RunStreamingAsync(continueMessages, _session, cancellationToken: cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextContent text when !string.IsNullOrEmpty(text.Text):
                            var (cleanedText, leakedCalls) = LeakedToolCallParser.Process(text.Text, ref leakedPending);
                            foreach (var leakedCall in leakedCalls)
                            {
                                yield return leakedCall;
                                yield return new AgentStreamChunk.ToolResult(
                                    leakedCall.ToolName,
                                    ResultText: "[Format Error] Leaked native-XML tool call (rendered only).",
                                    IsSuccess: false);
                                await _trace.PublishAsync(new DecisionRecorded(
                                    Decision: "tool.leaked",
                                    Context: leakedCall.ToolName,
                                    Outcome: "format-error",
                                    DurationMs: 0), cancellationToken).ConfigureAwait(false);
                            }
                            foreach (var seg in ParseThinkSegments(cleanedText, ref inThink, tagBuf))
                            {
                                if (seg.IsReasoning)
                                {
                                    yield return new AgentStreamChunk.Reasoning(seg.Content);
                                    await _trace.PublishAsync(new TextEmitted(seg.Content), cancellationToken).ConfigureAwait(false);
                                }
                                else
                                {
                                    yield return new AgentStreamChunk.Text(seg.Content);
                                    await _trace.PublishAsync(new TextEmitted(seg.Content), cancellationToken).ConfigureAwait(false);
                                }
                            }
                            break;
                        case FunctionCallContent fc:
                            var argsJson = JsonSerializer.Serialize(fc.Arguments);
                            callMeta[fc.CallId] = (fc.Name, argsJson, Stopwatch.StartNew());
                            yield return new AgentStreamChunk.ToolCall(fc.Name, argsJson);
                            await _trace.PublishAsync(new ToolInvoking(fc.Name, argsJson), cancellationToken).ConfigureAwait(false);
                            await _trace.PublishAsync(new DecisionRecorded(
                                Decision: "tool.invoke",
                                Context: $"{fc.Name}({TruncateArgs(argsJson, 50)})",
                                Outcome: "called",
                                DurationMs: 0), cancellationToken).ConfigureAwait(false);
                            break;
                        case FunctionResultContent fr:
                            var (name, _, sw) = callMeta.TryGetValue(fr.CallId, out var meta)
                                ? meta
                                : ("(unknown)", "{}", Stopwatch.StartNew());
                            sw.Stop();
                            var elapsedMs = sw.ElapsedMilliseconds;
                            var resultText = fr.Result switch
                            {
                                null => "(no result)",
                                string s => s,
                                System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString() ?? "(empty)",
                                _ => JsonSerializer.Serialize(fr.Result)
                            };
                            var isError = fr.Exception is not null;
                            yield return new AgentStreamChunk.ToolResult(name, resultText, !isError);
                            await _trace.PublishAsync(new ToolCompleted(name, isError, elapsedMs), cancellationToken).ConfigureAwait(false);
                            await _trace.PublishAsync(new DecisionRecorded(
                                Decision: "tool.completed",
                                Context: name,
                                Outcome: isError ? "error" : "success",
                                DurationMs: (int)elapsedMs), cancellationToken).ConfigureAwait(false);
                            break;
                        case UsageContent usage:
                            var details = usage.Details;
                            var inTok = (int)(details?.InputTokenCount ?? 0);
                            var outTok = (int)(details?.OutputTokenCount ?? 0);
                            var totalTok = (int)(details?.TotalTokenCount ?? 0);
                            yield return new AgentStreamChunk.Usage(inTok, outTok, totalTok);
                            break;
                        case ToolApprovalRequestContent approval when approval.ToolCall is FunctionCallContent fcContinue:
                            _hasPendingInputRequest = true;
                            _lastRequestId = approval.RequestId;
                            await _trace.PublishAsync(new InputRequestEmitted(approval.RequestId, fcContinue.Name), cancellationToken).ConfigureAwait(false);
                            yield return new AgentStreamChunk.InputRequest(
                                approval.RequestId,
                                fcContinue.Name,
                                JsonSerializer.Serialize(fcContinue.Arguments, s_argsJsonOpts),
                                approval);
                            yield break;
                    }
                }
            }
            _hasPendingInputRequest = false;
            var resolvedId = _lastRequestId ?? string.Empty;
            _lastRequestId = null;
            await _trace.PublishAsync(new InputRequestResolved(resolvedId, "completed"), cancellationToken).ConfigureAwait(false);
            yield return new AgentStreamChunk.TurnComplete();
        }

        // <think>...</think> 状态机:把一段 TextContent 文本拆成 (IsReasoning, Content) 序列
        //   跨 chunk 的半截标签靠 tagBuf 累积,前缀匹配失败时把已累积字符当普通文本吐回
        //   inThink / tagBuf 都是 ref —— 状态跨 chunk 在同一次 SendAsync 内保持
        //   一次 SendAsync 结束后局部变量自然丢弃,下一轮从 outside 重新开始(模型不会跨轮 think)
        private static List<(bool IsReasoning, string Content)> ParseThinkSegments(
            string input, ref bool inThink, StringBuilder tagBuf)
        {
            var result = new List<(bool, string)>();
            var buf = new StringBuilder();

            for (var i = 0; i < input.Length; i++)
            {
                var c = input[i];
                if (tagBuf.Length > 0)
                {
                    tagBuf.Append(c);
                    var s = tagBuf.ToString();
                    if (s == "<think>")
                    {
                        if (buf.Length > 0) { result.Add((inThink, buf.ToString())); buf.Clear(); }
                        inThink = true;
                        tagBuf.Clear();
                    }
                    else if (s == "</think>")
                    {
                        if (buf.Length > 0) { result.Add((inThink, buf.ToString())); buf.Clear(); }
                        inThink = false;
                        tagBuf.Clear();
                    }
                    else if (!"<think>".StartsWith(s, StringComparison.Ordinal)
                          && !"</think>".StartsWith(s, StringComparison.Ordinal))
                    {
                        // 不是标签前缀,tagBuf 内容当普通文本回填到 buf(按当前 inThink 状态)
                        buf.Append(s);
                        tagBuf.Clear();
                    }
                    // else: 还是可能的前缀,继续累积
                }
                else if (c == '<')
                {
                    tagBuf.Append(c);
                }
                else
                {
                    buf.Append(c);
                }
            }
            if (buf.Length > 0) result.Add((inThink, buf.ToString()));
            // tagBuf 不清空 —— 跨 chunk 保持,下次调用继续累积
            return result;
        }
    }

    /// <summary>
    /// UI 用消息简化形态 -- 只保留 role + 文本,tool call / function call 等内部细节不外泄。
    /// 跨 ClawCode.Agents(产生方)和 ClawCode.Host(IPC 序列化方)共用,所以放 Agents 这边
    /// (Host 反向引用 Agents,放 Host 会循环依赖)。
    /// 反模式:不要在这里加 tool_call_id / function_name 之类字段 -- 前端不需要,泄漏反而绑死协议。
    /// </summary>
    public sealed record IpcChatMessage(string Role, string Content);
}
