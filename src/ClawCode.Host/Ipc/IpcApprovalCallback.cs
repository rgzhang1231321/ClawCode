using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:<see cref="IFrameworkApprovalCallback"/> 的 IPC 实现。
    /// 给同步审批路径(BashTool / PowerShellTool / EditFileTool 越界访问)用。
    /// </summary>
    /// <remarks>
    /// 跟 TUI 版 TuiApprovalCallback 的核心区别:
    ///   <list type="bullet">
    ///     <item>TUI 用 Console.WriteLine + ReadLine 读 y/n;</item>
    ///     <item>IPC 用 <see cref="IpcProtocolWriter"/> 推 chunk input_request 给插件,
    ///       再 await <see cref="PendingResponsePool{Boolean}"/> 等插件回 approve 请求。</item>
    ///   </list>
    /// 跟 <see cref="IpcChatRenderer.ReadApprovalAsync"/> 的区别(两条审批路径):
    ///   <list type="bullet">
    ///     <item><b>IpcApprovalCallback</b>:走 <see cref="IFrameworkApprovalCallback"/>,
    ///       用于命令审批(BashTool 等)+ 越界访问审批。返回 <c>bool</c> / <c>ToolApprovalDecision</c>,
    ///       <b>不需要 Source</b>。</item>
    ///     <item><b>IpcChatRenderer.ReadApprovalAsync</b>:走 <see cref="IChatRenderer"/>,
    ///       用于 MAF ToolApprovalAgent 的流式 InputRequest。返回 <see cref="Microsoft.Extensions.AI.AIContent"/>,
    ///       <b>需要 Source</b> 构造响应(在 IpcLoop 里做)。</item>
    ///   </list>
    /// 两条路径用两个独立 pool(<see cref="PendingResponsePool{T}"/> 模板):一个是 bool 池(本类),一个是 AIContent 池(IpcChatRenderer 用)。
    /// </remarks>
    public sealed class IpcApprovalCallback : IFrameworkApprovalCallback
    {
        private readonly WorkspaceAccessSession? _session;
        private readonly IFrameworkTrace? _trace;
        private readonly IpcProtocolWriter _writer;
        // 同步审批响应池:本类的 RequestApprovalAsync 等这里
        private readonly PendingResponsePool<bool> _approvalPool;

        public IpcApprovalCallback(
            WorkspaceAccessSession? session,
            IFrameworkTrace? trace,
            IpcProtocolWriter writer,
            PendingResponsePool<bool> approvalPool)
        {
            _session = session;
            _trace = trace;
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _approvalPool = approvalPool ?? throw new ArgumentNullException(nameof(approvalPool));
        }

        /// <summary>
        /// 通用工具审批(BashTool / PowerShellTool 调)。
        /// 1. grant 缓存命中 → 直接放行
        /// 2. publish AwaitingApproval → 推 chunk input_request(tools without Source) → 等 approve
        /// 3. publish ApprovalResolved + DecisionRecorded → grant 缓存 + 返回结果
        /// </summary>
        public async ValueTask<bool> RequestApprovalAsync(string toolName, string argumentJson, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(toolName);

            // 1) 解析 argumentJson 拿 command 字段做 grant key -- 跟 TUI 同款
            string displayCommand;
            try
            {
                using var doc = JsonDocument.Parse(argumentJson);
                displayCommand = doc.RootElement.TryGetProperty("command", out var cmd)
                    ? cmd.GetString() ?? argumentJson
                    : argumentJson;
            }
            catch (JsonException)
            {
                displayCommand = argumentJson;
            }

            // 2) grant 缓存命中 → 直接放行
            if (_session?.IsGranted(toolName, displayCommand) == true)
            {
                return true;
            }

            // 3) publish AwaitingApproval(让 trace 看到"等待审批")
            if (_trace is not null)
            {
                try
                {
                    await _trace.PublishAsync(
                        new AwaitingApproval(toolName, argumentJson),
                        cancellationToken).ConfigureAwait(false);
                }
                catch { /* trace 不挡主路径 */ }
            }

            // 4) 推 chunk input_request 给插件(requestId 本地生成,4 个 option)
            var requestId = Guid.NewGuid().ToString();
            await _writer.WriteAsync(
                new ChunkEvent(
                    IpcChunkKinds.InputRequest,
                    RequestId: requestId,
                    ToolName: toolName,
                    ArgsJson: argumentJson,
                    Options: IpcInputRequestOptions.All),
                cancellationToken).ConfigureAwait(false);

            // 5) 等插件回 approve / deny
            //   cancel 时 OCE 透传 → 视为 false(拒绝)
            bool approved;
            try
            {
                approved = await _approvalPool.WaitForAsync(requestId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                approved = false;
            }

            // 6) publish ApprovalResolved + DecisionRecorded
            if (_trace is not null)
            {
                try
                {
                    await _trace.PublishAsync(
                        new ApprovalResolved(toolName, approved),
                        cancellationToken).ConfigureAwait(false);
                    await _trace.PublishAsync(
                        new DecisionRecorded(
                            Decision: "approval.ask",
                            Context: $"{toolName}: {Truncate(displayCommand, 60)}",
                            Outcome: approved ? "approved" : "rejected",
                            DurationMs: 0),
                        cancellationToken).ConfigureAwait(false);
                }
                catch { /* swallow */ }
            }

            // 7) grant 缓存 + 返回
            if (approved)
            {
                _session?.Grant(toolName, displayCommand);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 越界访问审批(文件工具内部直接调,不走 MAF 流)。
        /// 类似 RequestApprovalAsync:grant 缓存 → push input_request → 等 approve → 返回 ToolApprovalDecision。
        /// </summary>
        public async ValueTask<ToolApprovalDecision> RequestOutsideWorkspaceAccessAsync(
            string operation,
            string path,
            string? diffPreview = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(operation);
            ArgumentException.ThrowIfNullOrEmpty(path);

            // 0) grant 缓存命中
            if (_session?.IsGranted(operation, path) == true)
            {
                return new ToolApprovalDecision(true);
            }

            // 1) publish AwaitingApproval -- 越界 operation + path
            if (_trace is not null)
            {
                try
                {
                    await _trace.PublishAsync(
                        new AwaitingApproval(operation, path),
                        cancellationToken).ConfigureAwait(false);
                }
                catch { /* swallow */ }
            }

            // 2) 推 chunk input_request(diff 预览塞到 promptText 里)
            var requestId = Guid.NewGuid().ToString();
            var promptText = string.IsNullOrEmpty(diffPreview) ? null : diffPreview;
            await _writer.WriteAsync(
                new ChunkEvent(
                    IpcChunkKinds.InputRequest,
                    RequestId: requestId,
                    ToolName: $"workspace:{operation}",
                    ArgsJson: JsonSerializer.Serialize(new { operation, path }),
                    PromptText: promptText,
                    Options: IpcInputRequestOptions.All),
                cancellationToken).ConfigureAwait(false);

            // 3) 等插件回 approve / deny
            bool approved;
            try
            {
                approved = await _approvalPool.WaitForAsync(requestId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                approved = false;
            }

            // 4) publish ApprovalResolved + DecisionRecorded
            if (_trace is not null)
            {
                try
                {
                    await _trace.PublishAsync(
                        new ApprovalResolved(operation, approved),
                        cancellationToken).ConfigureAwait(false);
                    await _trace.PublishAsync(
                        new DecisionRecorded(
                            Decision: "approval.outside-workspace",
                            Context: $"{operation} → {path}",
                            Outcome: approved ? "approved" : "rejected",
                            DurationMs: 0),
                        cancellationToken).ConfigureAwait(false);
                }
                catch { /* swallow */ }
            }

            // 5) grant + 返回
            if (approved)
            {
                _session?.Grant(operation, path);
                return new ToolApprovalDecision(true);
            }
            return new ToolApprovalDecision(false, $"user denied {operation} access to '{path}'");
        }

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
    }
}