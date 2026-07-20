using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Core.Orchestration
{
    /// <summary>
    /// 多 agent 编排入口 —— 主 agent 工具拿到这个就能跑一个 workflow(sequential / concurrent / handoff / ...)。
    /// </summary>
    /// <remarks>
    /// 为什么需要这个抽象(与 <see cref="ClawCode.Core.Subagent.ISubagentHandle"/> 同理):
    ///   1) 隔离:Core / 主 agent 只看到 IOrchestrator + record,不知道底下是 MAF 的
    ///      AgentWorkflowBuilder / Workflow / InProcessExecution,不能误调 MAF-only 的类型。
    ///   2) 单方法:RunAsync 是唯一入口,模型只看到"传一份 spec 拿一份 result"一个动作。
    ///   3) 包装 registry / 工厂 / trace / 事件订阅等全部内部状态,调用方不用关心。
    ///
    /// 实现类(ClawCode.Agents.Orchestration.MafOrchestrator,Phase 1.2)负责:
    ///   - 按 <see cref="OrchestrationSpec.Kind"/> 分派到对应 AgentWorkflowBuilder 构建 Workflow。
    ///   - 按 name 从命名 agent registry 解析 <see cref="OrchestrationSpec.Agents"/>(不传类型/实例)。
    ///   - 串行执行同一 Workflow 实例(MAF 单 Run 独占 ownership,并发同实例会抛)。
    ///   - 订阅 WorkflowOutputEvent 流,聚合成 <see cref="OrchestrationResult"/>。
    ///
    /// 失败语义:即使 workflow 内部异常/超时,也返回 OrchestrationResult(Success=false) 而不是 throw,
    /// 与 ISubagentHandle 一致 —— 调用方永远拿到 result,方便决定下一步。
    /// </remarks>
    public interface IOrchestrator
    {
        /// <summary>
        /// 按 spec 跑一个多 agent workflow,返回结构化结果。
        /// </summary>
        /// <param name="spec">编排规格(kind + agents + input + 各 kind 专属参数)。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        Task<OrchestrationResult> RunAsync(OrchestrationSpec spec, CancellationToken cancellationToken = default);
    }
}
