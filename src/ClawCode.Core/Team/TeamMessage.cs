using System;

namespace ClawCode.Core.Team
{
    /// <summary>
    /// team 内部一条 peer-to-peer 消息 —— Phase 2 引入。表示"某 agent 给某 agent(或全体)发的一条内容",
    /// 以及它是否是对某个 SendMessage 请求的回复。
    /// </summary>
    /// <remarks>
    /// **风格决定**(见 project_clawcode_maf_discoveries 第 2 条):
    ///   用 property-init 风格 record,**不用** positional record —— <c>Microsoft.Extensions.Configuration.Binder</c>
    ///   对 positional record + 数组绑定不可靠。TeamMessage 本身不进 Bind(它是运行期数据不是配置),
    ///   但统一风格避免以后误用。
    ///
    /// **分层决定**:Core 层零 MAF 依赖 —— 这个 record 只用 BCL 类型(string / DateTimeOffset / bool),
    ///   不引 <c>Microsoft.Agents.AI</c>。Agents 层的 InProcessTeamBus 负责把它跟 MAF agent 桥接。
    ///
    /// **AckToken 语义**:
    ///   - 发送方(SendAsync)生成 <see cref="AckToken"/>,把它记在 pending 表里等回复。
    ///   - 回复消息 <see cref="IsReply"/>=true 且 <see cref="ReplyToAckToken"/> 指回原 token,
    ///     发送方靠它把回复匹配到当初的 SendAsync。
    /// </remarks>
    public sealed record TeamMessage
    {
        /// <summary>发送方 agent 名字(broadcast 时是广播者;回复时是回复者)。</summary>
        public required string From { get; init; }

        /// <summary>接收方 agent 名字(broadcast 时是被投递到的每个 agent 各自的名字)。</summary>
        public required string To { get; init; }

        /// <summary>消息正文。</summary>
        public required string Body { get; init; }

        /// <summary>发送时间(UTC),缺省 = 构造时刻。</summary>
        public DateTimeOffset SentAt { get; init; } = DateTimeOffset.UtcNow;

        /// <summary>
        /// 关联的 ack token。发送方在 <see cref="ITeamBus.SendAsync"/> 生成并持有;
        /// 回复消息用 <see cref="ReplyToAckToken"/> 指回它。broadcast 消息为 null(不要求回复)。
        /// </summary>
        public string? AckToken { get; init; }

        /// <summary>true = 这条是某 SendMessage 的回复(而非新发起的消息)。</summary>
        public bool IsReply { get; init; }

        /// <summary>
        /// <see cref="IsReply"/>=true 时,标记这条回复对应哪个原始 <see cref="AckToken"/>。
        /// 发送方靠它把回复匹配回当初的 SendAsync 请求。
        /// </summary>
        public string? ReplyToAckToken { get; init; }
    }
}
