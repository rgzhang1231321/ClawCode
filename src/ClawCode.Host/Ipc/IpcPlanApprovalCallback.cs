using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using System;
using System.Threading;
using System.Threading.Tasks;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:<see cref="IPlanApprovalCallback"/> 的 IPC stub 实现。
    /// Phase 3 暂不实现 plan 审批(详见 docs 留 TODO),Phase 5 补完整 IPC plan 审批流时再替换。
    /// </summary>
    /// <remarks>
    /// Phase 3 行为:
    ///   - publish PlanModeApprovalRequested(让 trace 看到"等待 plan 审批")
    ///   - publish PlanModeExited(approved=false,feedback="ipc plan approval not implemented")
    ///   - 返回 approved=false(让 LLM 知道 plan 被拒,可以换条路径走)
    ///   - **不要** 抛 NotImplementedException(ExitPlanModeTool 依赖返回值决定后续动作,
    ///     抛错会污染主流程)
    ///
    /// Phase 5 TODO:
    ///   - 推一个新的 IPC 事件(plan_approval_requested)给插件
    ///   - 等插件回 approve_plan 请求
    ///   - 同款 PendingResponsePool 解锁
    /// </remarks>
    public sealed class IpcPlanApprovalCallback : IPlanApprovalCallback
    {
        private readonly IFrameworkTrace? _trace;

        public IpcPlanApprovalCallback(IFrameworkTrace? trace = null)
        {
            _trace = trace;
        }

        public async ValueTask<PlanApprovalResult> ApprovePlanAsync(string plan, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(plan))
            {
                return new PlanApprovalResult(false, "Plan is empty.");
            }

            // 1) publish PlanModeApprovalRequested -- 让 trace 看到"等待 plan 审批"
            if (_trace is not null)
            {
                try
                {
                    await _trace.PublishAsync(
                        new PlanModeApprovalRequested(
                            PlanLength: plan.Length,
                            PlanPreview: plan.Length <= 60 ? plan : plan[..60]),
                        cancellationToken).ConfigureAwait(false);
                }
                catch { /* swallow */ }
            }

            // 2) Phase 3 stub:plan 审批返回拒绝,告知 IPC 模式尚未支持
            var feedback = "IPC plan approval not implemented yet (Phase 5). Try --mode TUI for plan mode, or use /exit to skip plan mode.";
            if (_trace is not null)
            {
                try
                {
                    await _trace.PublishAsync(
                        new PlanModeExited(false, feedback),
                        cancellationToken).ConfigureAwait(false);
                }
                catch { /* swallow */ }
            }
            return new PlanApprovalResult(false, feedback);
        }
    }
}