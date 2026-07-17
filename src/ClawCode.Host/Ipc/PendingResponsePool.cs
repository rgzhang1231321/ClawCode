using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:request_id -> TaskCompletionSource 池。
    /// 给 <see cref="IpcChatRenderer"/> + <see cref="IpcApprovalCallback"/> 共用:
    ///   - 一边 await 等待用户响应(插件发 approve 请求)
    ///   - 一边被 IpcLoop 收到 approve 后调 <see cref="TryResolve"/> 解锁
    /// </summary>
    /// <remarks>
    /// 线程安全:用 ConcurrentDictionary 持有 TCS,支持多异步源并发 wait / resolve。
    /// 取消语义:外部 ct 触发时,从池里移除并 SetCanceled,让 waiter 抛 OCE。
    /// 一次性:同一个 requestId resolve 一次后从池里移除,后续 resolve 返 false。
    /// </remarks>
    public sealed class PendingResponsePool<T>
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<T>> _pending = new(StringComparer.Ordinal);

        /// <summary>
        /// 注册一个等待项,返回 Task 等到 <see cref="TryResolve"/> 被调。
        /// 同一个 requestId 多次注册会覆盖(MAF 一轮只 yield 一个 InputRequest,够用)。
        /// 外部 ct 触发时:从池里移除 + SetCanceled(ct),让 waiter 抛 OCE 透传到上层。
        /// </summary>
        public Task<T> WaitForAsync(string requestId, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(requestId);
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            // 注册时把旧的(若有)SetCanceled 一下,避免泄漏;新 waiter 接管
            if (_pending.TryRemove(requestId, out var old))
            {
                old.TrySetCanceled();
            }
            _pending[requestId] = tcs;
            // ct 触发时清理池 + 取消 waiter
            ct.Register(() =>
            {
                if (_pending.TryRemove(requestId, out var pending))
                {
                    pending.TrySetCanceled(ct);
                }
            });
            return tcs.Task;
        }

        /// <summary>
        /// 用值解锁对应 requestId 的 waiter。
        /// 返回 true = 成功 resolve;false = 没找到对应 requestId(stale / 已 cancel / 已 resolve)。
        /// </summary>
        public bool TryResolve(string requestId, T value)
        {
            ArgumentException.ThrowIfNullOrEmpty(requestId);
            if (_pending.TryRemove(requestId, out var tcs))
            {
                return tcs.TrySetResult(value);
            }
            return false;
        }

        /// <summary>
        /// 用取消状态解锁对应 requestId 的 waiter(用于 cancel 路径:不要 approve,直接抛 OCE)。
        /// </summary>
        public bool TryCancel(string requestId, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(requestId);
            if (_pending.TryRemove(requestId, out var tcs))
            {
                return tcs.TrySetCanceled(ct);
            }
            return false;
        }

        /// <summary>当前池大小(诊断用)。</summary>
        public int Count => _pending.Count;
    }
}