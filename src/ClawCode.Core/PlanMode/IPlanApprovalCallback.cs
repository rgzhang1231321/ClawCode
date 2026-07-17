using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Core.PlanMode
{
    /// <summary>
    /// Plan 审批回调 -- 由 UI 层实现(参考 <c>IFrameworkApprovalCallback</c> 模式)。
    /// Agent 工具(<c>ExitPlanModeTool</c>)await 拿到结果,决定翻 active=true 还是 false。
    /// </summary>
    public interface IPlanApprovalCallback
    {
        /// <summary>
        /// 调 UI 把 plan 展示给用户,等 approve / reject 决策。
        /// 实现应该:
        ///   1. 展示 plan 内容(panel / 全文)
        ///   2. 询问 approve / reject
        ///   3. reject 时强制收集反馈(给 LLM 优化用)
        ///   4. 返回结果
        /// </summary>
        /// <param name="plan">完整 markdown 计划文本(可能很长,UI 应支持翻页/折叠)</param>
        /// <param name="cancellationToken">取消令牌 -- Ctrl+C 等情况下 UI 应能中断,实现抛 OCE 透传给 ChatLoop</param>
        ValueTask<PlanApprovalResult> ApprovePlanAsync(string plan, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Plan 审批决策 record(跟 <c>ToolApprovalDecision</c> 同模式)。
    /// record class -- 跨 await 传递,值类型在异步栈上不安全。
    /// </summary>
    /// <param name="Approved">用户是否批准</param>
    /// <param name="Feedback">reject 时用户给的反馈(强制非空);approve 时 null</param>
    public sealed record PlanApprovalResult(bool Approved, string? Feedback = null);
}