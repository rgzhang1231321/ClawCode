using ClawCode.Agents.Subagent;
using ClawCode.Core.Subagent;
using Microsoft.Extensions.AI;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// SubagentStop 工具 -- 用户/LLM 取消后台 subagent(对标 Claude Code TaskStop)。
    /// </summary>
    /// <remarks>
    /// 行为:
    ///   1) registry.TryStop(taskId) -- 调 entry.Cts.Cancel() 触发底层 RunAsync 中断
    ///   2) 给 200ms grace 等 Task.Run continuation 跑完 MarkCancelled
    ///   3) 查状态:
    ///      - Cancelled -> "[Stopped: id=..., status=cancelled, elapsed=Xms]"
    ///      - 已是其他终态(Completed/Failed/TimedOut) -> "[Already done: id=..., status=completed]"
    ///      - 仍在 Running(CTS 没生效或 task 卡死) -> "[Stop requested: id=..., status=cancelling]"
    ///   4) 未找到 id -> [Error] Unknown task id
    ///
    /// Grace 200ms 设计:
    ///   - Cts.Cancel 是异步的 -- RunAsync 内部 catch OCE 后才走 MarkCancelled
    ///   - 真实场景下通常 &lt; 50ms,200ms 给 LLM tool 调用足够宽容
    ///   - 超过 200ms 仍 Running 说明 task 卡死(cancellation 没生效),LLM 看到 "cancelling" 知道要换策略
    /// </remarks>
    public sealed class SubagentStopTool
    {
        private readonly SubagentTaskRegistry _registry;
        private readonly TimeSpan _gracePeriod;

        public SubagentStopTool(SubagentTaskRegistry registry, TimeSpan? gracePeriod = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _gracePeriod = gracePeriod ?? TimeSpan.FromMilliseconds(200);
        }

        public static AIFunction Create(SubagentTaskRegistry registry, TimeSpan? gracePeriod = null)
        {
            return AIFunctionFactory.Create(
                new SubagentStopTool(registry, gracePeriod).RunStopAsync,
                name: "SubagentStop",
                description: "Stop a background subagent task by id. " +
                    "Cancels the underlying LLM stream; status becomes 'cancelled' within ~200ms. " +
                    "If the task is already done, returns its final status. " +
                    "If it doesn't stop within the grace period, returns 'cancelling' (task may be stuck).");
        }

        [Description("Stop a background subagent task by id. Returns final status or 'cancelling' if it doesn't stop within 200ms.")]
        public async Task<string> RunStopAsync(
            [Description("Task id returned by SubagentLaunch (e.g. 'sub-7a3f9k')")]
            string taskId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                return "[Error] SubagentStop requires a non-empty 'taskId' argument.";

            if (!_registry.TryGet(taskId, out var entry) || entry is null)
                return $"[Error] Unknown task id: {taskId}";

            // 已是终态 -> 不再 Stop(避免覆盖 Completed 等)
            if (IsTerminal(entry!.Status))
            {
                var finalInfo = _registry.Snapshot(entry);
                return $"[Already done: id={taskId}, status={finalInfo.Status}, elapsed={finalInfo.ElapsedMs ?? 0}ms]";
            }

            // 触发 cancel
            if (!_registry.TryStop(taskId))
            {
                // race:刚刚还是 running,现在 TryStop 返 false(已 dispose 或刚终态)
                var afterRace = _registry.Snapshot(entry);
                return $"[Already done: id={taskId}, status={afterRace.Status}, elapsed={afterRace.ElapsedMs ?? 0}ms]";
            }

            // 等 grace -- 轮询查 status,等 task 真翻到终态
            //   不再固定 Delay 一次:Task.Run continuation 可能 threadpool 调度慢,
            //   500ms 内还没跑完 CreateSessionAsync -> 看起来卡在 Running
            //   轮询 50ms 一次,直到终态或 grace 超时
            var deadline = DateTime.UtcNow + _gracePeriod;
            while (DateTime.UtcNow < deadline)
            {
                var polled = _registry.Snapshot(entry);
                if (IsTerminal(polled.Status))
                {
                    if (polled.Status == SubagentTaskStatus.Cancelled)
                    {
                        return $"[Stopped: id={taskId}, status=cancelled, elapsed={polled.ElapsedMs ?? 0}ms]";
                    }
                    // race:Stop 后 task 自己翻到其他终态(Completed / Failed / TimedOut)
                    //   不太常见,但可能 -- SubagentHandle 跑完了正常返回 Success=true
                    return $"[Already done: id={taskId}, status={polled.Status}, elapsed={polled.ElapsedMs ?? 0}ms]";
                }
                try
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;  // tool 调用本身被取消,跳出查最终状态
                }
            }

            var info = _registry.Snapshot(entry);
            if (info.Status == SubagentTaskStatus.Cancelled)
            {
                return $"[Stopped: id={taskId}, status=cancelled, elapsed={info.ElapsedMs ?? 0}ms]";
            }
            // 仍未到 Cancelled -- task 卡死
            return $"[Stop requested: id={taskId}, status=cancelling, current_status={info.Status}, elapsed={info.ElapsedMs ?? 0}ms]";
        }

        private static bool IsTerminal(string status) =>
            status == SubagentTaskStatus.Completed
            || status == SubagentTaskStatus.Failed
            || status == SubagentTaskStatus.Cancelled
            || status == SubagentTaskStatus.TimedOut;
    }
}
