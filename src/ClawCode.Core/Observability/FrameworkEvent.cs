using ClawCode.Core.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Observability
{
    /// <summary>
    /// ClawCode 框架在运行期主动发出来的事件。TUI 用它驱动 trace 面板,
    /// Gateway 后续可以转成 SSE 推给前端做"实时观察"。
    /// 所有事件都是 record,带时间戳。
    /// </summary>
    public abstract record FrameworkEvent(DateTimeOffset Timestamp)
    {
        /// <summary>session 开始(用户首次发消息)。</summary>
        public sealed record SessionStarted(AgentId AgentId, SessionId SessionId) : FrameworkEvent(DateTimeOffset.UtcNow);
        /// <summary>模型吐出一个文本片段(用于 trace,不阻塞主输出)。</summary>
        public sealed record TextEmitted(string Content) : FrameworkEvent(DateTimeOffset.UtcNow);
        /// <summary>即将调用某个工具(审批前触发,审批回调可借此弹窗)。</summary>
        public sealed record ToolInvoking(string ToolName, string ArgumentsJson)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>工具执行完成。</summary>
        public sealed record ToolCompleted(string ToolName, bool IsError, long ElapsedMs)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>工具调用进入审批环节(等待 IFrameworkApprovalCallback 决定)。</summary>
        public sealed record AwaitingApproval(string ToolName, string ArgumentsJson)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>审批结果。</summary>
        public sealed record ApprovalResolved(string ToolName, bool Approved)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>
        /// agent 流出 <see cref="ClawCode.Core.Models.AgentStreamChunk.InputRequest"/> chunk,挂起等待用户响应。
        /// 跟 <see cref="AwaitingApproval"/> 的区别:AwaitingApproval 是同步 callback 审批(IFrameworkApprovalCallback);
        ///   InputRequestEmitted 是 MAF ToolApprovalAgent 流式挂起-恢复模型的信号。
        /// </summary>
        /// <param name="RequestId">MAF ToolApprovalRequestContent.RequestId,跨 /resume 持久化,关联 request/response 对</param>
        /// <param name="ToolName">工具名</param>
        public sealed record InputRequestEmitted(string RequestId, string ToolName)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>
        /// 用户对 <see cref="InputRequestEmitted"/> 的响应已收到,agent 恢复执行。
        /// </summary>
        /// <param name="RequestId">关联的 RequestId</param>
        /// <param name="Outcome">approved / rejected / auto-denied(policy.Deny 自动拒绝,不问用户)</param>
        public sealed record InputRequestResolved(string RequestId, string Outcome)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>
        /// 决策记录 —— Phase C 引入。代表 ClawCode 在某个关键节点"做了一个决定"。
        /// 跟 ToolInvoking/ToolCompleted 的区别:ToolInvoking 是"模型决定调工具"(LLM 层决策),
        ///   DecisionRecorded 是"框架内部决策"(policy 评估 / 审批放行 / 工具执行结果 等);
        ///   粒度比工具事件更细 —— 一次工具调用可能产生多条 DecisionRecorded
        ///   (policy.evaluate → approval.ask → tool.execute)
        /// </summary>
        /// <param name="Decision">决策点标识,点分路径,例 "policy.evaluate" / "approval.outside-workspace" / "tool.execute" / "tool.completed"</param>
        /// <param name="Context">上下文(工具名 + 关键参数或命令,便于 trace/snapshot 重放时理解当时为什么这么决定)</param>
        /// <param name="Outcome">结果(allowed / denied / blocked / approved / rejected / success / error ... 自由字符串,展示层只负责打印)</param>
        /// <param name="DurationMs">耗时,毫秒 —— 0 表示不计(同步决策 / 事件性记录)</param>
        public sealed record DecisionRecorded(string Decision, string Context, string Outcome, int DurationMs)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>
        /// Phase 2(async upgrade):后台 subagent 派发(todo 异步任务对应 TaskCreate)。
        /// 由 <see cref="ClawCode.Agents.Subagent.SubagentTaskRegistry.TryStartLaunch"/> 在 new entry 时发。
        /// </summary>
        /// <param name="TaskId">"sub-XXXXXX" 形式 ID</param>
        /// <param name="Description">调用者传的描述(truncate 60 字符在展示层做)</param>
        public sealed record BackgroundTaskLaunched(string TaskId, string Description)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>
        /// Phase 2(async upgrade):后台 subagent 走到终态(Completed/Failed/Cancelled/TimedOut)。
        /// 由 SubagentTaskRegistry.MarkCompleted/MarkFailed/MarkCancelled/MarkTimedOut 在状态翻完时发。
        /// </summary>
        /// <param name="TaskId">"sub-XXXXXX"</param>
        /// <param name="Status">终态值(Completed/Failed/Cancelled/TimedOut)</param>
        /// <param name="ElapsedMs">从 StartedAt 到 CompletedAt 的毫秒数,Running 状态时为 0</param>
        public sealed record BackgroundTaskCompleted(string TaskId, string Status, long ElapsedMs)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>
        /// Plan mode(Phase 26):LLM 调 EnterPlanMode 进入 plan mode。仅记 reason 供 trace,完整
        /// 上下文(包括 plan 内容)留到 ExitPlanMode 时再 publish。
        /// </summary>
        public sealed record PlanModeEntered(string? Reason)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>
        /// Plan mode:LLM 调 ExitPlanMode 把 plan 交给用户审批。在调 IPlanApprovalCallback 前发,
        /// 让 trace 面板显示"等待审批";完整 plan 内容由展示层(UIModeCallback / TUI)决定怎么显示,
        /// 这里只记长度 + 短预览,不塞原文(plan 可能很长)。
        /// </summary>
        /// <param name="PlanLength">plan 文本字符数</param>
        /// <param name="PlanPreview">plan 前 60 字符(trace 一行展示用)</param>
        public sealed record PlanModeApprovalRequested(int PlanLength, string PlanPreview)
            : FrameworkEvent(DateTimeOffset.UtcNow);

        /// <summary>
        /// Plan mode:用户审批完,翻 approval 终态。Approved=false 时 Feedback 是用户给的反馈
        /// (强制非空,UI 层 TuiPlanApprovalCallback 强制 Validate),供 LLM 拿到继续优化。
        /// </summary>
        public sealed record PlanModeExited(bool Approved, string? Feedback)
            : FrameworkEvent(DateTimeOffset.UtcNow);
    }
}
