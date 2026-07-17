using Microsoft.Extensions.AI;
using System;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:CLI 进程内缓存最近一次 yield 给调用方的 <see cref="ToolApprovalRequestContent"/>。
    /// </summary>
    /// <remarks>
    /// D2 决策(对齐 docs/ipc-protocol.md §6):
    ///   <list type="bullet">
    ///     <item>CLI 持有 Source(MAF ToolApprovalRequestContent),插件只发 <c>request_id</c> + <c>decision</c>。</item>
    ///     <item>Source 不跨进程序列化,只能按 <see cref="Microsoft.Extensions.AI.ToolApprovalRequestContent.RequestId"/>
    ///       在内存缓存里查回。</item>
    ///     <item>MAF ToolApprovalAgent 一次只 yield 一个 InputRequest,其余入队 QueuedApprovalRequests。
    ///       所以单槽缓存足够(见 docs/ipc-protocol.md §6.2)。</item>
    ///   </list>
    /// 线程安全:多异步源(Renderer 写 + IpcLoop 读)并发访问,内部加锁。
    /// 重入防护:<see cref="TryTake"/> 取走 Source 后立刻清空缓存,防止同一 requestId 二次匹配。
    /// </remarks>
    public sealed class SourceCache
    {
        private readonly object _lock = new();
        private string? _requestId;
        private ToolApprovalRequestContent? _source;

        /// <summary>
        /// 写入 / 覆盖缓存。MAF 一轮 InputRequest 流结束时调一次。
        /// </summary>
        public void Set(string requestId, ToolApprovalRequestContent source)
        {
            ArgumentException.ThrowIfNullOrEmpty(requestId);
            ArgumentNullException.ThrowIfNull(source);
            lock (_lock)
            {
                _requestId = requestId;
                _source = source;
            }
        }

        /// <summary>
        /// 按 requestId 取走缓存里的 Source 并清空槽位。
        /// 返回 null = requestId 不匹配 / 缓存为空(已被取走)。
        /// </summary>
        public ToolApprovalRequestContent? TryTake(string requestId)
        {
            ArgumentException.ThrowIfNullOrEmpty(requestId);
            lock (_lock)
            {
                if (_requestId != requestId || _source is null) return null;
                var src = _source;
                _source = null;
                _requestId = null;
                return src;
            }
        }

        /// <summary>
        /// 看一眼当前缓存的 requestId(不清空)。用于 IPC approve 时校验。
        /// </summary>
        public string? PeekRequestId()
        {
            lock (_lock)
            {
                return _requestId;
            }
        }

        /// <summary>
        /// 清空缓存(cancel / shutdown 时用)。丢弃 Source 不调 ContinueAsync。
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _source = null;
                _requestId = null;
            }
        }
    }
}