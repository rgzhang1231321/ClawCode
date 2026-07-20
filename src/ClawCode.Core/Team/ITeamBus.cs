using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Core.Team
{
    /// <summary>
    /// 进程内 team 消息总线 —— Phase 2 抽象。让一个命名 agent 直接给另一个命名 agent 发消息、
    /// 广播、读收件箱、等回复。与 <see cref="ClawCode.Core.Orchestration.INamedAgentRegistry"/> 共享
    /// 同一份命名 agent 字典(plan §1.5 + §2.5)。
    /// </summary>
    /// <remarks>
    /// **为什么需要这个抽象**(对齐 ISubagentHandle / IOrchestrator 三点原则):
    ///   1) 隔离 MAF 类型 —— Core 层零 <c>Microsoft.Agents.AI</c> 依赖;实现在 Agents 层。
    ///   2) 单一入口 —— send / broadcast / read / await 四个方法覆盖 team 通信语义。
    ///   3) 包装底层通道 —— 实现内部用 <c>Channel&lt;TeamMessage&gt;</c> per-agent inbox
    ///      (见 project_clawcode_maf_discoveries 第 3 条:BackgroundAgentsProvider 不适用于
    ///       "从代码直接 send to peer",必须自实现 Channel inbox)。
    ///
    /// **Sender 视角**:实现(InProcessTeamBus)构造时绑定一个 <c>selfAgentName</c> —— "这个 bus 代表 agent X"。
    ///   <see cref="SendAsync"/> 隐含 from = selfAgentName,回复会投递到 selfAgentName 的 inbox。
    ///
    /// **失败语义**:接口方法可能抛 <see cref="TeamException"/>(AgentNotFound / InboxClosed / Timeout);
    ///   上层 Tool 负责 catch 成 <c>"[Error] ..."</c> 字符串返给 LLM,不把异常透出去。
    /// </remarks>
    public interface ITeamBus
    {
        /// <summary>
        /// 给指定命名 agent 发消息并(通常)要求回复。**立即返回 ack token,不阻塞** ——
        /// 目标 agent 的推理在后台跑;调用方拿 token 后用 <see cref="AwaitReplyAsync"/> 等回复。
        /// </summary>
        /// <param name="toAgentName">接收方 agent 名字,必须在命名 agent 字典里注册过。</param>
        /// <param name="body">消息正文。</param>
        /// <param name="requireReply">是否要求回复(几乎总是 true;false 时仍返 token 但不会有人 await)。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>ack token(<c>Guid.NewGuid().ToString("N")</c>),传给 <see cref="AwaitReplyAsync"/> 等回复。</returns>
        Task<string> SendAsync(string toAgentName, string body, bool requireReply, CancellationToken ct);

        /// <summary>
        /// 向 team 里所有已知命名 agent 广播一条消息,不要求回复。消息落进每个 agent 的 inbox,
        /// 由各自的 <see cref="ReadInboxAsync"/> 拉取。
        /// </summary>
        Task BroadcastAsync(string body, CancellationToken ct);

        /// <summary>
        /// 读取(并清空)指定 agent 的未读收件箱。drain 语义:读后清空,下次只看到新到的。
        /// </summary>
        Task<IReadOnlyList<TeamMessage>> ReadInboxAsync(string agentName, CancellationToken ct);

        /// <summary>
        /// 阻塞等待某个 <see cref="SendAsync"/> 的回复,最多等 <paramref name="timeout"/>。
        /// 超时抛 <see cref="TeamException"/>(Reason=Timeout)。
        /// </summary>
        /// <param name="ackToken"><see cref="SendAsync"/> 返回的 ack token。</param>
        /// <param name="timeout">最多等多久。</param>
        /// <param name="ct">取消令牌。</param>
        Task<TeamMessage> AwaitReplyAsync(string ackToken, TimeSpan timeout, CancellationToken ct);
    }
}
