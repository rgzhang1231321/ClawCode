using System;

namespace ClawCode.Core.Team
{
    /// <summary>
    /// team 通信失败的原因分类 —— 让上层 Tool 能区分"名字不存在""通道关了""等超时"三种情况,
    /// 分别返回不同的 <c>[Error]</c> 提示给 LLM。
    /// </summary>
    public enum TeamFailureReason
    {
        /// <summary>目标 agent 名字未在命名 agent 字典里注册。</summary>
        AgentNotFound,

        /// <summary>目标 agent 的 inbox 通道已关闭(agent 已下线 / 进程收尾中)。</summary>
        InboxClosed,

        /// <summary><see cref="ITeamBus.AwaitReplyAsync"/> 等待超时。</summary>
        Timeout,
    }

    /// <summary>
    /// team 通信异常 —— 单一异常类型 + <see cref="Reason"/> 枚举,比给每种失败建一个子类更简单
    /// (plan §Task A 决定)。上层 Tool catch 后按 <see cref="Reason"/> 生成对应 <c>[Error]</c> 字符串。
    /// </summary>
    /// <remarks>
    /// **不复用** <see cref="ClawCode.Core.Orchestration.AgentNotFoundException"/> ——
    /// 那是 orchestration 层"编排时 agent 未注册"语义;team 层用自己的 <see cref="TeamException"/>
    /// 承载三种 team 特有失败,分层更清晰(plan §Task A)。AgentNotFound 在这里只是三个 Reason 之一。
    /// </remarks>
    public sealed class TeamException : Exception
    {
        /// <summary>失败原因分类。</summary>
        public TeamFailureReason Reason { get; }

        public TeamException(TeamFailureReason reason, string message)
            : base(message)
        {
            Reason = reason;
        }

        public TeamException(TeamFailureReason reason, string message, Exception? inner)
            : base(message, inner)
        {
            Reason = reason;
        }

        /// <summary>目标 agent 未注册。</summary>
        public static TeamException AgentNotFound(string name) =>
            new(TeamFailureReason.AgentNotFound,
                $"Named agent '{name}' was not registered. Add it to appsettings.json Workflow:Agents[]. ");

        /// <summary>inbox 通道已关闭。</summary>
        public static TeamException InboxClosed(string name) =>
            new(TeamFailureReason.InboxClosed,
                $"Inbox for agent '{name}' is closed (agent offline or shutting down).");

        /// <summary>等待回复超时。</summary>
        public static TeamException Timeout(string ackToken, TimeSpan waited) =>
            new(TeamFailureReason.Timeout,
                $"Timed out after {waited.TotalSeconds:F0}s waiting for reply to ack token '{ackToken}'.");
    }
}
