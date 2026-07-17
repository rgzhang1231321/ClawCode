using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using Microsoft.Extensions.AI;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:<see cref="IChatRenderer"/> 的 IPC 实现。
    /// 把 <see cref="AgentStreamChunk"/> 流转成 <see cref="ChunkEvent"/> NDJSON 推到 stdout。
    /// </summary>
    /// <remarks>
    /// 跟 TUI 版 ChatDisplay 的核心区别(D4):
    ///   <list type="bullet">
    ///     <item>TUI 用 Spectre.Console 把 chunk 渲染成终端 UI(Panel + Markup + 颜色);</li>
    ///     <item>IPC 用 <see cref="IpcProtocolWriter"/> 把 chunk 序列化成一行 NDJSON;</li>
    ///     <item>遇到 <see cref="AgentStreamChunk.InputRequest"/> 时:<b>把 Source 存进 SourceCache</b>,
    ///       wire 上只发 RequestId + 元信息(对齐 D2:Source 不跨进程);</li>
    ///     <item>遇到 InputRequest 流立即结束(无 TurnComplete,等 ContinueAsync 恢复);</li>
    ///     <li><see cref="ReadApprovalAsync"/> 不弹终端 UI,而是 await PendingResponsePool,
    ///       等 IpcLoop 收到 approve 请求后 TryResolve 解锁。</li>
    ///   </list>
    /// 注意:IPC 流式渲染不复用 ChatLoop 的 while(HasPendingInputRequest) 循环逻辑 --
    /// IpcLoop 自己负责 await renderer.ReadApprovalAsync + agent.ContinueAsync + 再 RenderStreamingAsync。
    /// </remarks>
    public sealed class IpcChatRenderer : IChatRenderer
    {
        private readonly IpcProtocolWriter _writer;
        private readonly SourceCache _sourceCache;
        // 给 ReadApprovalAsync 用:等 IpcLoop 收到 approve 请求后 resolve 成 AIContent
        private readonly PendingResponsePool<AIContent> _approvalPool;
        // 最近一次渲染的 InputRequest chunk -- 给 GetLastPendingInputRequestAsync 用
        //   注意:IpcLoop 实际上不用 GetLastPendingInputRequestAsync(它直接从 SourceCache 拿),
        //   但 IChatRenderer 接口要求实现,保留以兼容契约
        private AgentStreamChunk.InputRequest? _lastPending;
        private readonly object _pendingLock = new();

        public IpcChatRenderer(
            IpcProtocolWriter writer,
            SourceCache sourceCache,
            PendingResponsePool<AIContent> approvalPool)
        {
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _sourceCache = sourceCache ?? throw new ArgumentNullException(nameof(sourceCache));
            _approvalPool = approvalPool ?? throw new ArgumentNullException(nameof(approvalPool));
        }

        /// <summary>
        /// 流式渲染:把 agent chunk 流转成 ChunkEvent NDJSON。
        /// 遇到 InputRequest 时:存 SourceCache + 写 input_request chunk + return(流结束,等 ContinueAsync)。
        /// 遇到 TurnComplete 时:写 turn_complete chunk。
        /// </summary>
        public async Task RenderStreamingAsync(
            IAsyncEnumerable<AgentStreamChunk> stream,
            CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                switch (chunk)
                {
                    case AgentStreamChunk.Text t:
                        await _writer.WriteAsync(
                            new ChunkEvent(IpcChunkKinds.Text, Content: t.Content),
                            cancellationToken).ConfigureAwait(false);
                        break;

                    case AgentStreamChunk.Reasoning r:
                        await _writer.WriteAsync(
                            new ChunkEvent(IpcChunkKinds.Reasoning, Content: r.Content),
                            cancellationToken).ConfigureAwait(false);
                        break;

                    case AgentStreamChunk.Usage u:
                        await _writer.WriteAsync(
                            new ChunkEvent(
                                IpcChunkKinds.Usage,
                                InputTokens: u.InputTokens,
                                OutputTokens: u.OutputTokens,
                                TotalTokens: u.total_tokens),
                            cancellationToken).ConfigureAwait(false);
                        break;

                    case AgentStreamChunk.ToolCall c:
                        await _writer.WriteAsync(
                            new ChunkEvent(
                                IpcChunkKinds.ToolCall,
                                ToolName: c.ToolName,
                                ArgumentsJson: c.ArgumentsJson),
                            cancellationToken).ConfigureAwait(false);
                        break;

                    case AgentStreamChunk.ToolResult r:
                        await _writer.WriteAsync(
                            new ChunkEvent(
                                IpcChunkKinds.ToolResult,
                                ToolName: r.ToolName,
                                ResultText: r.ResultText,
                                IsSuccess: r.IsSuccess),
                            cancellationToken).ConfigureAwait(false);
                        break;

                    case AgentStreamChunk.AutoRetry ar:
                        await _writer.WriteAsync(
                            new ChunkEvent(IpcChunkKinds.AutoRetry, Reason: ar.Reason),
                            cancellationToken).ConfigureAwait(false);
                        break;

                    case AgentStreamChunk.InputRequest ir:
                        // 关键(D2):Source 存进进程内缓存,wire 上只发 RequestId + 元信息
                        _sourceCache.Set(ir.RequestId, ir.Source);
                        lock (_pendingLock)
                        {
                            _lastPending = ir;
                        }
                        await _writer.WriteAsync(
                            new ChunkEvent(
                                IpcChunkKinds.InputRequest,
                                RequestId: ir.RequestId,
                                ToolName: ir.ToolName,
                                ArgsJson: ir.ArgsJson,
                                PromptText: ir.PromptText,
                                Options: IpcInputRequestOptions.All),
                            cancellationToken).ConfigureAwait(false);
                        // 流结束,不 await TurnComplete -- 等外部 ContinueAsync 恢复
                        return;

                    case AgentStreamChunk.TurnComplete:
                        await _writer.WriteAsync(
                            new ChunkEvent(IpcChunkKinds.TurnComplete),
                            cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }

        /// <summary>
        /// 取出最近一次渲染的 InputRequest chunk。
        /// IPC 实际不依赖这个(IpcLoop 直接从 SourceCache 拿 Source),但 IChatRenderer 契约要求实现。
        /// </summary>
        public Task<AgentStreamChunk.InputRequest?> GetLastPendingInputRequestAsync(
            CancellationToken cancellationToken = default)
        {
            lock (_pendingLock)
            {
                return Task.FromResult(_lastPending);
            }
        }

        /// <summary>
        /// 等用户审批响应。
        /// 不弹终端 UI,而是 await PendingResponsePool -- 等 IpcLoop 收到 approve 请求后 TryResolve 解锁。
        /// 返回的 AIContent 是 MAF 构造好的 ToolApprovalResponseContent / AlwaysApproveToolApprovalResponseContent,
        /// 直接给 IClawAgent.ContinueAsync 用。
        /// </summary>
        /// <remarks>
        /// 注意:这里不构造 AIContent -- 真正的 source.CreateResponse 调用在 IpcLoop.HandleApproveAsync 里做
        ///   (因为 IpcLoop 有 SourceCache 能拿到 Source,renderer 这里也有 pool 但拿到的是构造好的结果)。
        /// IpcChatRenderer 的 ReadApprovalAsync 只负责"等",构造在 IpcLoop 里。
        /// </remarks>
        public Task<AIContent> ReadApprovalAsync(
            AgentStreamChunk.InputRequest req,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(req);
            return _approvalPool.WaitForAsync(req.RequestId, cancellationToken);
        }

        /// <summary>
        /// 测试 / 诊断用:清空 last pending(取消当前 InputRequest 时调)。
        /// </summary>
        internal void ClearLastPending()
        {
            lock (_pendingLock)
            {
                _lastPending = null;
            }
        }
    }
}