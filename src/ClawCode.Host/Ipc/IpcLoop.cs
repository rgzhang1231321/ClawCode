using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Host.Configuration;
using ClawCode.Host.Persistence;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:IPC 主循环。读 stdin 的 NDJSON 请求 → 路由到对应 handler → 推 NDJSON 事件到 stdout。
    /// </summary>
    /// <remarks>
    /// 跟 TUI 版 <see cref="ClawCode.TUI.ChatLoop"/> 的核心区别(D4):
    ///   <list type="number">
    ///     <item><b>请求来源</b>:TUI 用 AnsiConsole.Prompt 读用户输入;IPC 用 <see cref="IpcProtocolReader"/> 读 stdin。</item>
    ///     <item><b>输出目的</b>:TUI 用 Spectre.Console 渲染文本;IPC 用 <see cref="IpcProtocolWriter"/> 写 stdout。</item>
    ///     <item><b>审批响应</b>:TUI 用 Console.ReadLine 读 y/n;IPC 等 PendingResponsePool 被 IpcLoop.HandleApproveAsync 解锁。</item>
    ///     <item><b>取消语义</b>:TUI 用 Ctrl+C 触发 cts.Cancel();IPC 是 cancel 请求 + CTS.Cancel 二者并行。</item>
    ///   </list>
    /// 请求处理串行化:同一时刻只处理一个请求(MafFlow 单 agent 实例不支持并发流)。
    /// 顺序:
    ///   <list type="number">
    ///     <item>握手:hello → hello_ack(版本不匹配回 error protocol_mismatch)</item>
    ///     <item>主请求处理:send / approve / cancel / reset / save / resume / list_sessions / checkpoint / compact / shutdown</item>
    ///     <item>trace pump 后台任务独立运行(独立的 cts,跟主循环解耦)</item>
    ///     <item>dispose 顺序:停 trace pump → dispose agent → dispose host</item>
    ///   </list>
    /// </remarks>
    public sealed class IpcLoop : IAsyncDisposable
    {
        private readonly BuiltHost _host;
        private readonly IpcProtocolReader _reader;
        private readonly IpcProtocolWriter _writer;
        private readonly SourceCache _sourceCache;
        private readonly PendingResponsePool<AIContent> _approvalPool;       // MAF InputRequest 路径
        private readonly PendingResponsePool<bool> _commandApprovalPool;     // 同步审批路径
        private readonly IpcChatRenderer _renderer;

        // 运行期状态
        private IClawAgent? _agent;
        private bool _helloReceived;
        private bool _shutdownRequested;
        private CancellationTokenSource? _sendCts;       // 给 send / approve cancel 用(独立,不与主循环共用)
        private CancellationTokenSource? _traceCts;      // trace pump 独立 cts
        private Task? _tracePumpTask;
        private bool _disposed;

        public IpcLoop(
            BuiltHost host,
            IpcProtocolReader reader,
            IpcProtocolWriter writer,
            SourceCache sourceCache,
            PendingResponsePool<AIContent> approvalPool,
            PendingResponsePool<bool> commandApprovalPool,
            IpcChatRenderer renderer)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _sourceCache = sourceCache ?? throw new ArgumentNullException(nameof(sourceCache));
            _approvalPool = approvalPool ?? throw new ArgumentNullException(nameof(approvalPool));
            _commandApprovalPool = commandApprovalPool ?? throw new ArgumentNullException(nameof(commandApprovalPool));
            _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        }

        /// <summary>
        /// 主循环:起 trace pump + 持续按行读 stdin + 路由请求。
        /// stdin EOF 让 reader 自然结束(隐式 shutdown,跟 TUI 的 Ctrl+C 路径对齐)。
        /// </summary>
        public async Task RunAsync(CancellationToken ct = default)
        {
            StartTracePump(ct);
            try
            {
                await foreach (var req in _reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (_shutdownRequested) break;
                    await DispatchRequestAsync(req, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                await StopTracePumpAsync().ConfigureAwait(false);
            }
        }

        // ============================================================
        // 请求分发
        // ============================================================

        private async Task DispatchRequestAsync(IpcRequest req, CancellationToken ct)
        {
            try
            {
                switch (req)
                {
                    case HelloRequest h:
                        await HandleHelloAsync(h, ct).ConfigureAwait(false);
                        break;
                    case SendRequest s:
                        await EnsureHelloAsync(s.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleSendAsync(s, ct).ConfigureAwait(false);
                        break;
                    case CancelRequest c:
                        await EnsureHelloAsync(c.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleCancelAsync(c, ct).ConfigureAwait(false);
                        break;
                    case ResetRequest r:
                        await EnsureHelloAsync(r.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleResetAsync(r, ct).ConfigureAwait(false);
                        break;
                    case ApproveRequest ap:
                        await EnsureHelloAsync(ap.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleApproveAsync(ap, ct).ConfigureAwait(false);
                        break;
                    case SaveRequest sv:
                        await EnsureHelloAsync(sv.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleSaveAsync(sv, ct).ConfigureAwait(false);
                        break;
                    case ResumeRequest rs:
                        await EnsureHelloAsync(rs.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleResumeAsync(rs, ct).ConfigureAwait(false);
                        break;
                    case ListSessionsRequest ls:
                        await EnsureHelloAsync(ls.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleListSessionsAsync(ls, ct).ConfigureAwait(false);
                        break;
                    case CheckpointRequest cp:
                        await EnsureHelloAsync(cp.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleCheckpointAsync(cp, ct).ConfigureAwait(false);
                        break;
                    case CompactRequest cm:
                        await EnsureHelloAsync(cm.Id, ct).ConfigureAwait(false);
                        if (_helloReceived) await HandleCompactAsync(cm, ct).ConfigureAwait(false);
                        break;
                    case ShutdownRequest sh:
                        await HandleShutdownAsync(sh, ct).ConfigureAwait(false);
                        break;
                    default:
                        await _writer.WriteAsync(
                            new ErrorEvent(
                                IpcErrorCodes.UnknownRequest,
                                $"unknown request type: {req.GetType().Name}",
                                Fatal: false),
                            ct).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 主循环 ct 取消:不写 result(进程即将退出)
            }
            catch (Exception ex)
            {
                // 兜底:任何 handler 内部异常都包装成 result(ok=false),不让 CLI 崩溃
                await _writer.WriteAsync(
                    new ErrorEvent(
                        IpcErrorCodes.InternalError,
                        $"unhandled exception: {ex.GetType().Name}: {ex.Message}",
                        Fatal: false),
                    ct).ConfigureAwait(false);
                Console.Error.WriteLine($"[IpcLoop] unhandled: {ex}");
            }
        }

        // 握手前置检查:hello 之前的请求回 error not_ready
        private async Task EnsureHelloAsync(string reqId, CancellationToken ct)
        {
            if (_helloReceived) return;
            await _writer.WriteAsync(
                new ResultEvent(
                    reqId,
                    Ok: false,
                    Error: new IpcErrorDetail(
                        IpcErrorCodes.NotReady,
                        "hello handshake required before any other request",
                        Fatal: false)),
                ct).ConfigureAwait(false);
        }

        // ============================================================
        // 握手
        // ============================================================

        private Task HandleHelloAsync(HelloRequest req, CancellationToken ct)
        {
            if (req.ProtocolVersion != IpcProtocolVersion.Current)
            {
                _writer.Write(new ErrorEvent(
                    IpcErrorCodes.ProtocolMismatch,
                    $"protocol version mismatch: client={req.ProtocolVersion}, cli={IpcProtocolVersion.Current}",
                    Fatal: true));
                // fatal protocol_mismatch 之后不再回 hello_ack,等插件关 stdin 触发 EOF
                return Task.CompletedTask;
            }

            _helloReceived = true;
            var snapshot = BuildAgentConfigSnapshot();
            _writer.Write(new HelloAckEvent(
                ProtocolVersion: IpcProtocolVersion.Current,
                CliVersion: "0.1.0",
                AgentConfigSnapshot: snapshot,
                Capabilities: new ServerCapabilities()));
            return Task.CompletedTask;
        }

        private AgentConfigSnapshot BuildAgentConfigSnapshot()
        {
            // 拼出 agent config snapshot(对齐 §2.3 字段表)
            //   hasApiKey 用 ApiKey 非空作布尔标志(协议禁止回传 Key 明文)
            //   mcpServers / skills 从 BuiltHost 拼出来
            var mcpNames = _host.ToolsConfig is not null
                ? _host.McpSession is not null
                    ? Array.Empty<string>()  // BuiltHost 没暴露 mcp names,留空数组
                    : Array.Empty<string>()
                : Array.Empty<string>();
            // 简化:BuiltHost 没暴露 mcp / skills names -> 留空数组(协议允许空列表)
            return new AgentConfigSnapshot(
                Model: _host.Config?.Name ?? "",
                Endpoint: "",                                       // BuiltHost 没暴露 endpoint,留空
                WorkspaceRoot: _host.Config?.WorkspaceRoot ?? "",
                McpServers: Array.Empty<string>(),
                Skills: Array.Empty<string>(),
                Summarization: _host.Summarization.ToString().ToLowerInvariant(),
                MaxTokenCompact: _host.MaxTokenCompact,
                HasApiKey: !string.IsNullOrWhiteSpace(_host.ToolsConfig is null ? "" : "true"));
        }

        // ============================================================
        // Send / Approve / Cancel 主体流
        // ============================================================

        private async Task HandleSendAsync(SendRequest req, CancellationToken ct)
        {
            try
            {
                EnsureAgent();
                // Phase 6:trace 编辑器上下文(暂时不用,但不报错 -- stderr 走诊断日志,不混 stdout)
                TraceSendContext(req);
                _sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var stream = _agent!.SendAsync(req.Message, _sendCts.Token);
                await _renderer.RenderStreamingAsync(stream, _sendCts.Token).ConfigureAwait(false);

                // 流以 InputRequest 结束(已 InputRequest 了)或 TurnComplete 结束 -- 都视成功
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 取消:不算错误,回 result(ok=true)
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _writer.WriteAsync(
                    new ResultEvent(req.Id,
                        Ok: false,
                        Error: new IpcErrorDetail(
                            IpcErrorCodes.AgentError,
                            ex.Message,
                            Fatal: false)),
                    ct).ConfigureAwait(false);
            }
            finally
            {
                _sendCts?.Dispose();
                _sendCts = null;
            }
        }

        /// <summary>
        /// Phase 6:把 SendRequest.Context 摘要写到 stderr(诊断日志,对齐 §1.5 stderr 用途)。
        /// CLI 暂时不消费 context 内容,只确认协议能正确反序列化。
        /// 后续 phase 可基于 context.activeFile / selection 给 LLM 提示。
        /// </summary>
        private void TraceSendContext(SendRequest req)
        {
            if (req.Context is null)
            {
                Console.Error.WriteLine("[IpcLoop] send: no editor context");
                return;
            }
            var ctx = req.Context;
            var sel = ctx.Selection is null
                ? "(none)"
                : $"L{ctx.Selection.StartLine}-L{ctx.Selection.EndLine} ({ctx.Selection.Text.Length}c)";
            Console.Error.WriteLine(
                $"[IpcLoop] send context: activeFile={ctx.ActiveFile ?? "(none)"} languageId={ctx.LanguageId ?? "(none)"} selection={sel} diagnostics={ctx.Diagnostics?.Length ?? 0} referencedFiles={ctx.ReferencedFiles?.Length ?? 0}");
        }

        private async Task HandleApproveAsync(ApproveRequest req, CancellationToken ct)
        {
            // 两条路径:
            //   1) agent.HasPendingInputRequest -- MAF ToolApprovalAgent 的 InputRequest
            //      -> 从 SourceCache 取 Source -> 构造 AIContent -> ContinueAsync
            //   2) 否则 -- IpcApprovalCallback.RequestApprovalAsync 的响应
            //      -> _commandApprovalPool.TryResolve(req.RequestId, approved)

            if (_agent?.HasPendingInputRequest == true)
            {
                var source = _sourceCache.TryTake(req.RequestId);
                if (source is null)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.UnknownRequestId,
                                $"request_id '{req.RequestId}' not found (canceled or expired)",
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                    return;
                }
                AIContent response = req.Decision switch
                {
                    IpcDecisionTypes.Approve => source.CreateResponse(approved: true, req.Reason),
                    IpcDecisionTypes.Deny => source.CreateResponse(approved: false, req.Reason),
                    IpcDecisionTypes.AlwaysApproveTool => source.CreateAlwaysApproveToolResponse(req.Reason),
                    IpcDecisionTypes.AlwaysApproveToolWithArgs => source.CreateAlwaysApproveToolWithArgumentsResponse(req.Reason),
                    _ => throw new InvalidOperationException($"unknown decision: {req.Decision}"),
                };

                try
                {
                    _sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var stream = _agent.ContinueAsync(response, _sendCts.Token);
                    await _renderer.RenderStreamingAsync(stream, _sendCts.Token).ConfigureAwait(false);
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id, Ok: true),
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id, Ok: true),
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.AgentError,
                                ex.Message,
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                }
                finally
                {
                    _sendCts?.Dispose();
                    _sendCts = null;
                }
            }
            else
            {
                // 同步审批响应:解 IpcApprovalCallback 的锁
                var approved = req.Decision == IpcDecisionTypes.Approve
                              || req.Decision == IpcDecisionTypes.AlwaysApproveTool
                              || req.Decision == IpcDecisionTypes.AlwaysApproveToolWithArgs;
                _commandApprovalPool.TryResolve(req.RequestId, approved);
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
        }

        private async Task HandleCancelAsync(CancelRequest req, CancellationToken ct)
        {
            try
            {
                // cancel 只取消当前 send / approve,不取消已完成 / 已发出的回执
                _sendCts?.Cancel();
                // 丢 Source(不再响应已挂起的 InputRequest)
                _sourceCache.Clear();
                // 解开所有挂起的 approval pool,让 waiter 走 cancel 路径
                _approvalPool.TryCancel(req.Id, ct);
                _commandApprovalPool.TryCancel(req.Id, ct);
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _writer.WriteAsync(
                    new ResultEvent(req.Id,
                        Ok: false,
                        Error: new IpcErrorDetail(
                            IpcErrorCodes.InternalError,
                            ex.Message,
                            Fatal: false)),
                    ct).ConfigureAwait(false);
            }
        }

        // ============================================================
        // 持久化 / 重置 / 退出相关 handler
        // ============================================================

        private async Task HandleResetAsync(ResetRequest req, CancellationToken ct)
        {
            try
            {
                EnsureAgent();
                await _agent!.ResetSessionAsync(ct).ConfigureAwait(false);
                _sourceCache.Clear();
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _writer.WriteAsync(
                    new ResultEvent(req.Id,
                        Ok: false,
                        Error: new IpcErrorDetail(
                            IpcErrorCodes.AgentError, ex.Message, Fatal: false)),
                    ct).ConfigureAwait(false);
            }
        }

        private async Task HandleSaveAsync(SaveRequest req, CancellationToken ct)
        {
            try
            {
                if (_agent is null)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.InvalidState,
                                "no active agent (send a message first)",
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                    return;
                }
                var json = await _agent.SerializeSessionAsync(ct).ConfigureAwait(false);
                if (json is null)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.InvalidState,
                                "session is empty (no messages yet)",
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                    return;
                }
                var sessionId = _agent.CurrentSessionId.Value;
                var file = new SessionFile
                {
                    Id = sessionId,
                    Name = req.Name ?? "",
                    AgentId = _agent.Id.Value,
                    Model = _host.Config?.Name ?? "",
                    SessionJson = json,
                };
                await _host.SessionStore.SaveAsync(file, ct).ConfigureAwait(false);
                await _writer.WriteAsync(
                    new SessionSavedEvent(sessionId, req.Name),
                    ct).ConfigureAwait(false);
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _writer.WriteAsync(
                    new ResultEvent(req.Id,
                        Ok: false,
                        Error: new IpcErrorDetail(
                            IpcErrorCodes.AgentError, ex.Message, Fatal: false)),
                    ct).ConfigureAwait(false);
            }
        }

        private async Task HandleResumeAsync(ResumeRequest req, CancellationToken ct)
        {
            try
            {
                if (_agent is null) EnsureAgent();
                var items = await _host.SessionStore.ListAsync(ct).ConfigureAwait(false);
                SessionListItem? hit = null;
                foreach (var it in items)
                {
                    if (it.Id.Equals(req.IdOrName, StringComparison.Ordinal))
                    {
                        hit = it;
                        break;
                    }
                }
                if (hit is null)
                {
                    foreach (var it in items)
                    {
                        if (it.Name.Equals(req.IdOrName, StringComparison.OrdinalIgnoreCase))
                        {
                            hit = it;
                            break;
                        }
                    }
                }
                if (hit is null)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.InvalidState,
                                $"session not found: '{req.IdOrName}'",
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                    return;
                }
                var file = await _host.SessionStore.LoadAsync(hit.Id, ct).ConfigureAwait(false);
                if (file is null)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.AgentError,
                                $"failed to load session: '{hit.Id}'",
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                    return;
                }
                // 对齐 TUI ChatLoop.ResumeSessionAsync:释放旧 agent -> 重建 -> Restore。
                //   MAF 的 DeserializeSessionAsync 在 agent 已跑过对话时,旧 session 残留的
                //   state bag 会干扰 InMemoryChatHistoryProvider state 还原,导致
                //   TryGetInMemoryChatHistory 拿不到 messages -> GetMessagesForUi 返空 ->
                //   前端只显示"已加载会话 xxx"没有对话气泡。必须新建 agent 实例才能干净还原。
                if (_agent is IAsyncDisposable oldAgent)
                {
                    try { await oldAgent.DisposeAsync().ConfigureAwait(false); }
                    catch { /* swallow:旧 agent 释放失败不阻塞 resume */ }
                }
                _agent = null;
                EnsureAgent();
                var ok = await _agent!.RestoreSessionAsync(file.SessionJson, ct).ConfigureAwait(false);
                if (!ok)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.AgentError,
                                "session data corrupted or format incompatible",
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                    return;
                }
                // 拉历史消息:VSCode 插件靠 session_resumed 还原 webview 显示
                // IpcChatMessage 来自 ClawCode.Agents,而 IClawAgent 故意不暴露
                // in-memory chat history。这里 cast 到具体类 ClawCode -- IpcLoop
                // 已经是 Host 强耦合 Agents 实现的位置,cast 不引入新耦合。
                // 完整限定避免与命名空间同名冲突(ClawCode.Agents.ClawCode)。
                var concrete = _agent as ClawCode.Agents.ClawCode
                    ?? throw new InvalidOperationException(
                        "IpcLoop 需要 ClawCode 具体类型以读取 UI 消息,但拿到 "
                        + _agent?.GetType().FullName);
                var uiMessages = concrete.GetMessagesForUi();
                await _writer.WriteAsync(
                    new SessionResumedEvent(hit.Id, uiMessages.ToArray()),
                    ct).ConfigureAwait(false);
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _writer.WriteAsync(
                    new ResultEvent(req.Id,
                        Ok: false,
                        Error: new IpcErrorDetail(
                            IpcErrorCodes.AgentError, ex.Message, Fatal: false)),
                    ct).ConfigureAwait(false);
            }
        }

        private async Task HandleListSessionsAsync(ListSessionsRequest req, CancellationToken ct)
        {
            try
            {
                var items = await _host.SessionStore.ListAsync(ct).ConfigureAwait(false);
                var ipcItems = items.Select(it => new IpcSessionItem(
                    Id: it.Id,
                    Name: it.Name,
                    CreatedAt: it.CreatedAt,
                    UpdatedAt: it.UpdatedAt,
                    Model: it.Model,
                    SizeBytes: it.SizeBytes)).ToArray();
                await _writer.WriteAsync(
                    new SessionsListedEvent(ipcItems),
                    ct).ConfigureAwait(false);
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _writer.WriteAsync(
                    new ResultEvent(req.Id,
                        Ok: false,
                        Error: new IpcErrorDetail(
                            IpcErrorCodes.AgentError, ex.Message, Fatal: false)),
                    ct).ConfigureAwait(false);
            }
        }

        private async Task HandleCheckpointAsync(CheckpointRequest req, CancellationToken ct)
        {
            try
            {
                if (_host.CheckpointStore is null)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.InvalidState,
                                "checkpoint store not enabled",
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                    return;
                }
                // 跟 TUI 的 ChatLoop 类似:从 BuiltHost.Trace 收集 DecisionRecorded
                // Phase 3 stub:简化实现 -- 走 trace Reader 拉一批事件后过滤
                //   完整实现参考 TracePanel.SnapshotDecisions,Phase 4 单独重构
                var decisions = await SnapshotDecisionsAsync(ct).ConfigureAwait(false);
                var sessionId = _agent?.CurrentSessionId.Value ?? "unknown";
                var path = _host.CheckpointStore.Write(sessionId, decisions, ct);
                await _writer.WriteAsync(
                    new CheckpointWrittenEvent(path),
                    ct).ConfigureAwait(false);
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _writer.WriteAsync(
                    new ResultEvent(req.Id,
                        Ok: false,
                        Error: new IpcErrorDetail(
                            IpcErrorCodes.AgentError, ex.Message, Fatal: false)),
                    ct).ConfigureAwait(false);
            }
        }

        private async Task HandleCompactAsync(CompactRequest req, CancellationToken ct)
        {
            try
            {
                if (_agent is null)
                {
                    await _writer.WriteAsync(
                        new ResultEvent(req.Id,
                            Ok: false,
                            Error: new IpcErrorDetail(
                                IpcErrorCodes.InvalidState,
                                "no active agent (send a message first)",
                                Fatal: false)),
                        ct).ConfigureAwait(false);
                    return;
                }
                var result = await _agent.CompactAsync(ct).ConfigureAwait(false);
                await _writer.WriteAsync(
                    new CompactedEvent(result.Before, result.After, result.Strategy),
                    ct).ConfigureAwait(false);
                await _writer.WriteAsync(
                    new ResultEvent(req.Id, Ok: true),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _writer.WriteAsync(
                    new ResultEvent(req.Id,
                        Ok: false,
                        Error: new IpcErrorDetail(
                            IpcErrorCodes.AgentError, ex.Message, Fatal: false)),
                    ct).ConfigureAwait(false);
            }
        }

        private async Task HandleShutdownAsync(ShutdownRequest req, CancellationToken ct)
        {
            await _writer.WriteAsync(
                new ResultEvent(req.Id, Ok: true),
                ct).ConfigureAwait(false);
            _shutdownRequested = true;
        }

        // ============================================================
        // 辅助方法
        // ============================================================

        private void EnsureAgent()
        {
            if (_agent is null)
            {
                _agent = _host.Factory.Create(_host.Config, _host.MemoryStore, _host.Summarization, _host.MaxTokenCompact);
            }
        }

        // 从 trace 缓冲里捞 DecisionRecorded 做成快照列表。
        // Phase 3 简化:用 ChannelReader.ReadAllAsync 能读的尽量读,读完就过滤
        //   真正 TUI 的 TracePanel 内部用了 ChannelBuffer,Phase 4 重构时把这部分抽
        //   出来做成 ITacePanel 接口给两边共用。现在先做最小可用版本。
        private async Task<IReadOnlyList<FrameworkEvent.DecisionRecorded>> SnapshotDecisionsAsync(CancellationToken ct)
        {
            var list = new List<FrameworkEvent.DecisionRecorded>();
            // 注意:不能 await ReadAllAsync 否则永远不会结束。改用 TryRead 一个一个读
            //   直到 ReadAsync 返回 false(无更多事件)。
            //   这里只读"当前缓冲里已有"的;后续来的是在 /checkpoint 之后发的,留到下次 /checkpoint 再说。
            var ctLocal = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ctLocal.CancelAfter(TimeSpan.FromMilliseconds(50));   // 给个短超时避免永久 block
            try
            {
                await foreach (var evt in _host.Trace.Reader.ReadAllAsync(ctLocal.Token).ConfigureAwait(false))
                {
                    if (evt is FrameworkEvent.DecisionRecorded d) list.Add(d);
                }
            }
            catch (OperationCanceledException)
            {
                // 超时退出 / ct 取消退出 -- 正常路径
            }
            finally
            {
                ctLocal.Dispose();
            }
            return list;
        }

        // ============================================================
        // trace pump
        // ============================================================

        private void StartTracePump(CancellationToken outerCt)
        {
            _traceCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            _tracePumpTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var evt in _host.Trace.Reader.ReadAllAsync(_traceCts!.Token).ConfigureAwait(false))
                    {
                        var ipc = ToTraceEvent(evt);
                        if (ipc is not null)
                        {
                            try { await _writer.WriteAsync(ipc, _traceCts.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) { break; }
                            catch { /* swallow */ }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // 正常退出
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[IpcLoop] trace pump error: {ex.Message}");
                }
            }, _traceCts.Token);
        }

        private async Task StopTracePumpAsync()
        {
            if (_traceCts is null) return;
            try
            {
                _traceCts.Cancel();
                if (_tracePumpTask is not null)
                {
                    try { await _tracePumpTask.ConfigureAwait(false); } catch { /* swallow */ }
                }
            }
            finally
            {
                _traceCts.Dispose();
                _traceCts = null;
            }
        }

        /// <summary>
        /// 把 <see cref="FrameworkEvent"/> 的 9 个规范化子类映射成 <see cref="TraceEvent"/>。
        /// 未规范化的 5 个子类(<see cref="FrameworkEvent.BackgroundTaskLaunched"/> 等)
        /// 按协议 §4.3 留待后续按需补充,本次发送 ErrorEvent("trace_unmapped", fatal=false)。
        /// </summary>
        internal static IpcEvent? ToTraceEvent(FrameworkEvent evt)
        {
            return evt switch
            {
                FrameworkEvent.SessionStarted s => new TraceEvent(
                    Event: "session_started",
                    AgentId: s.AgentId.Value,
                    SessionId: s.SessionId.Value),
                FrameworkEvent.TextEmitted t => new TraceEvent(
                    Event: "text_emitted",
                    Content: t.Content),
                FrameworkEvent.ToolInvoking ti => new TraceEvent(
                    Event: "tool_invoking",
                    ToolName: ti.ToolName,
                    ArgumentsJson: ti.ArgumentsJson),
                FrameworkEvent.ToolCompleted tc => new TraceEvent(
                    Event: "tool_completed",
                    ToolName: tc.ToolName,
                    IsError: tc.IsError,
                    ElapsedMs: tc.ElapsedMs),
                FrameworkEvent.AwaitingApproval aa => new TraceEvent(
                    Event: "awaiting_approval",
                    ToolName: aa.ToolName,
                    ArgumentsJson: aa.ArgumentsJson),
                FrameworkEvent.ApprovalResolved ar => new TraceEvent(
                    Event: "approval_resolved",
                    ToolName: ar.ToolName,
                    Approved: ar.Approved),
                FrameworkEvent.InputRequestEmitted ire => new TraceEvent(
                    Event: "input_request_emitted",
                    RequestId: ire.RequestId,
                    ToolName: ire.ToolName),
                FrameworkEvent.InputRequestResolved irr => new TraceEvent(
                    Event: "input_request_resolved",
                    RequestId: irr.RequestId,
                    Outcome: irr.Outcome),
                FrameworkEvent.DecisionRecorded dr => new TraceEvent(
                    Event: "decision_recorded",
                    Decision: dr.Decision,
                    Context: dr.Context,
                    ResultOutcome: dr.Outcome,
                    DurationMs: dr.DurationMs),
                // 未规范化的 5 个子类(见 docs/ipc-protocol.md §4.3 注):本次不发,
                //   避免往 stdout 写不可被插件解析的事件。Phase 4 按需补字段表。
                FrameworkEvent.BackgroundTaskLaunched => null,
                FrameworkEvent.BackgroundTaskCompleted => null,
                FrameworkEvent.PlanModeEntered => null,
                FrameworkEvent.PlanModeApprovalRequested => null,
                FrameworkEvent.PlanModeExited => null,
                _ => null,
            };
        }

        // ============================================================
        // dispose
        // ============================================================

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                // 1) 停 trace pump
                await StopTracePumpAsync().ConfigureAwait(false);
                // 2) dispose agent
                if (_agent is not null)
                {
                    await _agent.DisposeAsync().ConfigureAwait(false);
                }
                // 3) dispose reader / writer
                await _reader.DisposeAsync().ConfigureAwait(false);
                await _writer.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[IpcLoop] dispose error: {ex.Message}");
            }
        }
    }
}