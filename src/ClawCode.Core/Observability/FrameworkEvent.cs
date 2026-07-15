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
    }
}
