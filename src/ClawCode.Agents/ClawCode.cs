using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private readonly SummarizationMode _summarization;    // Phase 20:压缩模式(从 AgentFactory 透传)
        // 构造时计算一次的 AgentId —— 避免表达式属性每次访问都生成新 ID
        //   之前用 `Id => string.IsNullOrWhiteSpace(_config.Id.Value) ? AgentId.New() : _config.Id;`
        //   每次读 Id 都跑三元表达式,_config.Id 为空时每次都 AgentId.New(),会破坏 Id 稳定性
        //   (外部用 Id 做 session/trace key 的话,每次读都不一样,关联会断)
        private readonly AgentId _id;
        private MafAgent.AgentSession? _session;              // MAF 的 session,真正存聊天历史的地方
        private bool _disposed;

        public ClawCode(MafAgent.AIAgent innerAgent, AgentConfig config, IFrameworkTrace trace, IFrameworkApprovalCallback approvalCallback, SummarizationMode summarization = SummarizationMode.Truncate)
        {
            _innerAgent = innerAgent ?? throw new ArgumentNullException(nameof(innerAgent));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _trace = trace ?? throw new ArgumentNullException(nameof(trace));
            _approvalCallback = approvalCallback ?? throw new ArgumentNullException(nameof(approvalCallback));
            _sessionId = SessionId.New();
            _summarization = summarization;
            // 构造期计算一次:空 Id 用新生成的(每次实例都稳定),非空直接透传 config 里的
            _id = string.IsNullOrWhiteSpace(_config.Id.Value) ? AgentId.New() : _config.Id;
        }


        public AgentId Id => _id;

        public string Name => string.IsNullOrWhiteSpace(_config.Name) ? "ClawCode" : _config.Name;

        public SessionId CurrentSessionId => _sessionId;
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
                                var argsJson = JsonSerializer.Serialize(fc.Arguments);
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
                                    _ => JsonSerializer.Serialize(fr.Result)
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
        // Phase 20:手动压缩当前会话历史
        //   1) 拿当前 session 的 in-memory messages(MEAI 10.7 InMemoryChatHistoryProvider
        //      把状态存在 session.StateBag 里,AgentSessionExtensions.TryGetInMemoryChatHistory 拿)
        //   2) 调 ChatReducer.ReduceAsync(强制跑一次压缩)
        //   3) 把压缩结果写回 session(Azure:AgentSessionExtensions.SetInMemoryChatHistory)
        //
        //   边界:
        //   - 无 session(刚启动没聊过)→ 返 (0, 0, "no session")
        //   - summarization=Off(没挂 reducer)→ 返当前消息数,strategy="off"(给用户提示)
        //   - 压缩前后消息数一样(reducer 决定无需压缩)→ 返 (n, n, strategy)
        //   - LLM 摘要失败(LlmSummaryChatReducer 内部 catch)→ 走"还原 list"路径,结果=压缩前,strategy="llm"(其实没压成)
        public async Task<CompactResult> CompactAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (_session is null)
            {
                return new CompactResult(0, 0, "no session");
            }

            // 拿当前 session 里的 in-memory messages(MAF/M.E.AI 10.7 stable API)
            //   失败(messages=null)表示 session 没挂 InMemoryChatHistoryProvider(理论上不应该,
            //   AgentFactory 装配时一定会挂,除非未来扩展加别的 provider)
            if (!AgentSessionExtensions.TryGetInMemoryChatHistory(_session, out var messages))
            {
                return new CompactResult(0, 0, "no in-memory history");
            }

            // 拿 ChatHistoryProvider 上的 ChatReducer(只读属性)
            //   MAF ChatClientAgent.ChatHistoryProvider getter(基类 AIAgent 不暴露这个,
            //   _innerAgent 在 AgentFactory 里就是 ChatClientAgent,直接强转)
            //   ChatReducer 又是 InMemoryChatHistoryProvider 上的具体属性(基类 ChatHistoryProvider 没有)
            //   null = 走 MAF 默认(没挂 reducer,summarization=Off) → 视作 "off"
            var chatClientAgent = _innerAgent as MafAgent.ChatClientAgent;
            var inMemoryProvider = chatClientAgent?.ChatHistoryProvider as MafAgent.InMemoryChatHistoryProvider;
            var reducer = inMemoryProvider?.ChatReducer;
            if (reducer is null)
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
                // 真 async —— LlmSummaryChatReducer 会调 LLM,网络抖动几秒很正常
                //   之前 .GetAwaiter().GetResult() 在 TUI 主线程会冻结 Spectre.Console 渲染
                //   ConfigureAwait(false) 避免回弹到 UI sync context
                var reduced = await reducer.ReduceAsync(messages, cancellationToken).ConfigureAwait(false);
                if (reduced is null)
                {
                    return new CompactResult(messages.Count, messages.Count, strategyName);
                }
                // SetInMemoryChatHistory 第二个参数要 List<ChatMessage>(不是 IList),显式 ToList
                var reducedList = reduced as List<ChatMessage> ?? reduced.ToList();
                // 写回 session 的 in-memory state(替换原 messages)
                AgentSessionExtensions.SetInMemoryChatHistory(_session, reducedList);
                return new CompactResult(messages.Count, reducedList.Count, strategyName);
            }
            catch (OperationCanceledException)
            {
                throw;   // 取消语义不能吞
            }
            catch (Exception)
            {
                // 任何意外 → 返当前消息数,strategy="error",不破坏 session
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
}