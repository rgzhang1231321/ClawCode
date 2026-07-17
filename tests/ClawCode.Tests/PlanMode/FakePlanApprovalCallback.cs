using ClawCode.Core.PlanMode;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.PlanMode
{
    /// <summary>
    /// IPlanApprovalCallback 的测试 fake -- 测试预设下次返回 approve / reject / cancel。
    /// 跟 TuiPlanApprovalCallback 不同的地方:不弹 UI,直接返配置好的结果。
    /// </summary>
    public sealed class FakePlanApprovalCallback : IPlanApprovalCallback
    {
        /// <summary>下次 ApprovePlanAsync 调用返回的结果。</summary>
        public PlanApprovalResult NextResult { get; set; } = new(true, null);

        /// <summary>调用次数,断言用。</summary>
        public int CallCount { get; private set; }

        /// <summary>最后一次收到的 plan,断言用。</summary>
        public string? LastPlan { get; private set; }

        public ValueTask<PlanApprovalResult> ApprovePlanAsync(string plan, CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastPlan = plan;
            return new ValueTask<PlanApprovalResult>(NextResult);
        }
    }
}