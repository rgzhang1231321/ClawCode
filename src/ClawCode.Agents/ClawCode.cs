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
    public sealed class ClawCode : IClawAgent
    {
        private readonly MafAgent.AIAgent _innerAgent;        // MAF 包好的 agent,真正干活的人
        private readonly AgentConfig _config;                 // 业务配置(人设/工具集/工作区)
        private readonly IFrameworkTrace _trace;              // 事件总线(Phase 8 才真正用)
        private readonly IFrameworkApprovalCallback _approvalCallback;  // 审批回调(Phase 7 才用)
        private readonly SessionId _sessionId;                // 我们自己的会话 id,跟 MAF 的 _session 不是一个东西!
        private MafAgent.AgentSession? _session;              // MAF 的 session,真正存聊天历史的地方
        private bool _disposed;

        public ClawCode(MafAgent.AIAgent innerAgent, AgentConfig config, IFrameworkTrace trace, IFrameworkApprovalCallback approvalCallback)
        {
            _innerAgent = innerAgent ?? throw new ArgumentNullException(nameof(innerAgent));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _trace = trace ?? throw new ArgumentNullException(nameof(trace));
            _approvalCallback = approvalCallback ?? throw new ArgumentNullException(nameof(approvalCallback));
            _sessionId = SessionId.New();
        }


        public AgentId Id => string.IsNullOrWhiteSpace(_config.Id.Value) ? AgentId.New() : _config.Id;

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

        public Task ResetSessionAsync(CancellationToken cancellationToken = default)
        {
            _session = null;
            return Task.CompletedTask;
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
        //   1) 先 ResetSessionAsync 清掉旧 session(让 MAF 重新挂上,带新行为)
        //   2) JsonDocument.Parse 把 string → JsonElement(MAF 接口需要)
        //   3) DeserializeSessionAsync 返回新 session,存进 _session
        //   JSON 解析失败 → 返回 false(让 UI 提示"会话文件损坏")
        public async ValueTask<bool> RestoreSessionAsync(string sessionJson, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            try
            {
                using var doc = JsonDocument.Parse(sessionJson);
                // 0 长度或非 object → 不是 MAF 序列化的形状
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                // 先调 ResetSessionAsync(_session=null)再 Deserialize,确保 _session 字段是 MAF 给的新实例
                _session = null;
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
            // null 表示没未完成块;非 null 表示上次尾巴含未闭合的 <tool_call>
            string? leakedPending = null;

            var message = new ChatMessage(ChatRole.User, userMessage);
            await foreach (var update in _innerAgent.RunStreamingAsync(message, _session, cancellationToken: cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        //MAF 流式返回的是 AgentResponseUpdate,它有一个 Contents 属性 —— 一帧里可能塞多个内容(text + 工具调用 + usage + reasoning + ...)。
                        //TextContent 拆 <think> 标签后走 Text / Reasoning 两条 chunk;UsageContent 转 Usage chunk 给渲染层实时显示
                        case TextContent text when !string.IsNullOrEmpty(text.Text):
                            // (1) 先剥掉模型意外泄漏的 <tool_call><invoke>...</tool_call> 块
                            //   兜底适配:某些模型(MiniMax 等)偶尔会把它内部 native XML 工具调用格式
                            //   当成文本流式输出,OpenAI 协议下 MAF 看不到这些块当工具调用
                            //   剥掉后:从剥离产物里提取工具名 + 参数,合成 ToolCall chunk 给渲染层
                            //   MAF 不会执行这些合成调用 —— LLM 需下一轮用 OpenAI tool_calls 重新调
                            var (cleanedText, leakedCalls) = LeakedToolCallParser.Process(text.Text, ref leakedPending);
                            foreach (var leakedCall in leakedCalls)
                            {
                                yield return leakedCall;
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
                            break;
                        case UsageContent usage:
                            // UsageContent.Details 携带 token 计数(MAF OpenAI 实现累加)
                            //   InputTokenCount / OutputTokenCount 是 nullable int —— provider 不返回时为 null
                            //   推 Usage chunk 给渲染层实时刷新,渲染层自行累加 / 显示
                            var details = usage.Details;
                            var inTok = (int)(details?.InputTokenCount ?? 0);
                            var outTok = (int)(details?.OutputTokenCount ?? 0);
                            yield return new AgentStreamChunk.Usage(inTok, outTok);
                            break;
                    }
                }
            }
            yield return new AgentStreamChunk.TurnComplete();
        }
        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ClawCode));
            }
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
}