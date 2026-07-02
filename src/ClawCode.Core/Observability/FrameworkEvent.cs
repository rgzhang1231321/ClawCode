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
    }
}
