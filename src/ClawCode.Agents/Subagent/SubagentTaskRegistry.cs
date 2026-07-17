using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.Subagent;

namespace ClawCode.Agents.Subagent
{
    /// <summary>
    /// 后台 subagent 任务的内存 registry -- 持有所有 <see cref="SubagentTaskEntry"/>,管理并发上限 + 生命周期。
    /// </summary>
    /// <remarks>
    /// 设计要点(对标 <c>TodoStore</c> 同模式):
    ///   - 单例 -- 跟 ChatLoop 生命周期一致;Program.cs 装配时 new 一次,所有 SubagentLaunch/Output/Status/List/Stop 工具共享同一份。
    ///   - 线程安全:<see cref="ConcurrentDictionary{TKey, TValue}"/> 存 entries + <see cref="Interlocked"/> 维护 running 计数。
    ///   - 不驱逐完成的任务 -- LLM 可能在完成后 30s 才来 Output。完成 entry 驻留到 <see cref="SubagentStop"/> 或 <see cref="DisposeAllAsync"/>。
    ///   - <see cref="MaxConcurrent"/> = 10,超出拒(返 null 给 LaunchTool,LaunchTool 返 [Error] 给 LLM)。
    ///
    /// Launch 协议(由 <see cref="SubagentLaunchTool"/> 调用):
    ///   1) TryStartLaunch():计 running+pending 数,&lt; MaxConcurrent 则 ++,返 entry;否则返 null。
    ///   2) 拿到 entry 后,LaunchTool 调 <see cref="SubagentFactory.StartReadOnlySubagent"/> 起 Task.Run。
    ///   3) Task.Run continuation 调 <see cref="MarkCompleted"/> / <see cref="MarkFailed"/> 翻状态 + Interlocked.Decrement。
    ///
    /// 不在 Core 依赖:
    ///   Registry 引用 Core.Subagent(SubagentTaskInfo/Status)+ Core.Observability(IFrameworkTrace 发事件)。
    ///   Core 不知道 Registry 存在 -- 边界清晰。
    /// </remarks>
    public sealed class SubagentTaskRegistry
    {
        /// <summary>同时最多 10 个 running/pending 任务 -- 拒比静默排队对 LLM 更清晰。</summary>
        public const int MaxConcurrent = 10;

        /// <summary>base36 字符集(0-9 a-z),6 字符组合 = 36^6 ≈ 21 亿,场景内碰撞概率几乎为 0。</summary>
        private const string Base36Alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";

        private readonly ConcurrentDictionary<string, SubagentTaskEntry> _entries = new();
        private int _activeCount;  // pending + running,Interlocked 维护
        private readonly IFrameworkTrace? _trace;

        public SubagentTaskRegistry(IFrameworkTrace? trace = null)
        {
            _trace = trace;
        }

        // =====================================================================
        // 1) Launch 协议:TryStartLaunch + MarkRunning + MarkCompleted/Failed
        // =====================================================================

        /// <summary>
        /// 申请一个新的 task slot -- 计数 +1,如果 &lt; MaxConcurrent 则返 entry,否则返 null(reject)。
        /// 调用方拿到 entry 后负责:
        ///   1) 调 <see cref="SubagentFactory.StartReadOnlySubagent"/> 起 Task.Run,把 entry.RunTask 填上
        ///   2) 在 Task.Run continuation 里调 MarkRunning / MarkCompleted / MarkFailed / MarkCancelled
        /// </summary>
        internal SubagentTaskEntry? TryStartLaunch(string description, string prompt)
        {
            // 检查并发上限 -- Interlocked 操作保证多线程下计数准确
            int current = Interlocked.CompareExchange(ref _activeCount, 0, 0);
            if (current >= MaxConcurrent) return null;

            // Increment 后如果超限,Decrement 回滚 + 返 null(reject)
            int after = Interlocked.Increment(ref _activeCount);
            if (after > MaxConcurrent)
            {
                Interlocked.Decrement(ref _activeCount);
                return null;
            }

            // 真正起一个 entry
            var cts = new CancellationTokenSource();
            var entry = new SubagentTaskEntry(GenerateTaskId(), description, prompt, cts);
            _entries[entry.TaskId] = entry;

            // Publish trace 事件 -- Phase 9 会接 TracePanel
            //   这里 _trace 可能为 null(测试场景),null 时不发,跟 SubagentFactory 同款
            if (_trace is not null)
            {
                _ = _trace.PublishAsync(new FrameworkEvent.BackgroundTaskLaunched(entry.TaskId, entry.Description), CancellationToken.None);
            }
            return entry;
        }

        /// <summary>Task.Run 进入实质执行(在 handle.RunAsync 之前调)。</summary>
        internal void MarkRunning(SubagentTaskEntry entry)
        {
            lock (entry.Lock)
            {
                if (entry.Status != SubagentTaskStatus.Pending) return;
                entry.Status = SubagentTaskStatus.Running;
                entry.StartedAt = DateTimeOffset.UtcNow;
            }
        }

        /// <summary>Task.Run 正常完成(Success=true)。</summary>
        internal void MarkCompleted(SubagentTaskEntry entry, int iterations)
        {
            lock (entry.Lock)
            {
                if (entry.Status is SubagentTaskStatus.Completed
                    or SubagentTaskStatus.Failed
                    or SubagentTaskStatus.Cancelled
                    or SubagentTaskStatus.TimedOut)
                {
                    // 已经被 Stop / 超时改过状态,不覆盖
                    return;
                }
                entry.Status = SubagentTaskStatus.Completed;
                entry.CompletedAt = DateTimeOffset.UtcNow;
                entry.Iterations = iterations;
            }
            Interlocked.Decrement(ref _activeCount);
            PublishCompleted(entry);
        }

        /// <summary>Task.Run 异常 / Success=false。</summary>
        internal void MarkFailed(SubagentTaskEntry entry)
        {
            lock (entry.Lock)
            {
                if (entry.Status is SubagentTaskStatus.Completed
                    or SubagentTaskStatus.Failed
                    or SubagentTaskStatus.Cancelled
                    or SubagentTaskStatus.TimedOut)
                {
                    return;
                }
                entry.Status = SubagentTaskStatus.Failed;
                entry.CompletedAt = DateTimeOffset.UtcNow;
            }
            Interlocked.Decrement(ref _activeCount);
            PublishCompleted(entry);
        }

        /// <summary>用户主动取消(SubagentStop)。</summary>
        public bool MarkCancelled(string taskId)
        {
            if (!_entries.TryGetValue(taskId, out var entry)) return false;
            lock (entry.Lock)
            {
                if (entry.Status is SubagentTaskStatus.Completed
                    or SubagentTaskStatus.Failed
                    or SubagentTaskStatus.Cancelled
                    or SubagentTaskStatus.TimedOut)
                {
                    return false;  // 已经终态
                }
                entry.Status = SubagentTaskStatus.Cancelled;
                entry.CompletedAt = DateTimeOffset.UtcNow;
            }
            Interlocked.Decrement(ref _activeCount);
            PublishCompleted(entry);
            return true;
        }

        /// <summary>超时 watchdog 标记(计时到点)。</summary>
        internal void MarkTimedOut(SubagentTaskEntry entry)
        {
            lock (entry.Lock)
            {
                if (entry.Status is SubagentTaskStatus.Completed
                    or SubagentTaskStatus.Failed
                    or SubagentTaskStatus.Cancelled
                    or SubagentTaskStatus.TimedOut)
                {
                    return;
                }
                entry.Status = SubagentTaskStatus.TimedOut;
                entry.CompletedAt = DateTimeOffset.UtcNow;
            }
            Interlocked.Decrement(ref _activeCount);
            PublishCompleted(entry);
        }

        // =====================================================================
        // 2) 查询 API:TryGet / List / Snapshot
        // =====================================================================

        internal bool TryGet(string taskId, out SubagentTaskEntry? entry) => _entries.TryGetValue(taskId, out entry);

        /// <summary>
        /// 列出所有 task 的公开快照(running 优先 + CreatedAt asc),给 SubagentList 工具用。
        /// </summary>
        public IReadOnlyList<SubagentTaskInfo> List()
        {
            // snapshot 后排序:running/pending 优先,然后按 CreatedAt
            return _entries.Values
                .Select(Snapshot)
                .OrderByDescending(i => i.Status == SubagentTaskStatus.Running || i.Status == SubagentTaskStatus.Pending)
                .ThenBy(i => i.CreatedAt)
                .ToList();
        }

        /// <summary>lock 内拍一份只读快照(避免 LLM 拿到 mutable entry)。</summary>
        internal SubagentTaskInfo Snapshot(SubagentTaskEntry entry)
        {
            lock (entry.Lock)
            {
                var now = DateTimeOffset.UtcNow;
                long? elapsed = null;
                if (entry.StartedAt is not null)
                {
                    var end = entry.CompletedAt ?? now;
                    elapsed = (long)(end - entry.StartedAt.Value).TotalMilliseconds;
                }
                return new SubagentTaskInfo(
                    TaskId: entry.TaskId,
                    Description: entry.Description,
                    Status: entry.Status,
                    CreatedAt: entry.CreatedAt,
                    StartedAt: entry.StartedAt,
                    CompletedAt: entry.CompletedAt,
                    ElapsedMs: elapsed,
                    Iterations: entry.Iterations,
                    Overflowed: entry.Overflowed);
            }
        }

        // =====================================================================
        // 3) Stop + Teardown
        // =====================================================================

        /// <summary>Stop -- Cancel CTS,标 Cancelled。返 false 表示已终态或没找到。</summary>
        public bool TryStop(string taskId)
        {
            if (!_entries.TryGetValue(taskId, out var entry)) return false;
            // 先 cts.Cancel() 触发底层 RunAsync 中断
            try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { /* 已 dispose */ }
            // MarkCancelled 在 200ms grace 内由 RunAsync 实际返出后调
            //   如果 task 卡死(cancellation 没生效),MarkCancelled 不会被调 -- entry 停在 Running
            //   这里不强转 Cancelled,留给调用方 StopTool 200ms 后查 + 报"still running"
            return true;
        }

        /// <summary>ChatLoop 退出时调:Cancel 所有 CTS + 等所有 running task 完成(超时兜底 5s)。</summary>
        public async Task DisposeAllAsync()
        {
            var entries = _entries.Values.ToList();
            foreach (var entry in entries)
            {
                try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            // 等所有 running Task 完成 -- 防止后台 task 在 ChatLoop 退出后还在跑
            //   task 卡死时 Task.WhenAll 会一直等,加 5s 兜底超时
            var runningTasks = entries
                .Where(e => e.RunTask is not null && !e.RunTask.IsCompleted)
                .Select(e => e.RunTask!)
                .ToArray();
            if (runningTasks.Length > 0)
            {
                var timeoutTask = Task.Delay(TimeSpan.FromSeconds(5));
                await Task.WhenAny(Task.WhenAll(runningTasks), timeoutTask).ConfigureAwait(false);
            }
            foreach (var entry in entries)
            {
                entry.Cts.Dispose();
            }
            _entries.Clear();
            Interlocked.Exchange(ref _activeCount, 0);
        }

        // =====================================================================
        // private helpers
        // =====================================================================

        private void PublishCompleted(SubagentTaskEntry entry)
        {
            if (_trace is null) return;
            var info = Snapshot(entry);
            _ = _trace.PublishAsync(
                new FrameworkEvent.BackgroundTaskCompleted(entry.TaskId, info.Status, info.ElapsedMs ?? 0),
                CancellationToken.None);
        }

        /// <summary>"sub-" + 6 字符 base36,Random.Shared 比较稳。</summary>
        private static string GenerateTaskId()
        {
            Span<char> buf = stackalloc char[6];
            for (int i = 0; i < 6; i++)
            {
                buf[i] = Base36Alphabet[Random.Shared.Next(Base36Alphabet.Length)];
            }
            return "sub-" + new string(buf);
        }
    }
}
