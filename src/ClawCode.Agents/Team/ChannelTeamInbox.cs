using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Channels;
using ClawCode.Core.Team;

namespace ClawCode.Agents.Team
{
    /// <summary>
    /// per-agent 收件箱容器 —— 每个命名 agent 一条 bounded <see cref="Channel{T}"/>。纯数据/通道封装,
    /// 无业务逻辑(投递路由 / ack 匹配 / 广播都在 <see cref="InProcessTeamBus"/> 里)。
    /// </summary>
    /// <remarks>
    /// **为什么自实现 Channel inbox 而不用 MAF**(project_clawcode_maf_discoveries 第 3 条):
    ///   <c>BackgroundAgentsProvider</c> 设计上是给父 agent LLM 调 6 个工具的,不是 callable API,
    ///   无法"从代码直接 send to peer named X"。peer mailbox 必须自实现 <c>Channel&lt;TeamMessage&gt;</c>。
    ///
    /// **bounded 不是 unbounded**:capacity=64 + <see cref="BoundedChannelFullMode.DropOldest"/> ——
    ///   防止某 agent 从不读 inbox 导致内存无限增长;满了丢最老的(未读消息里最不重要的通常是旧的)。
    ///
    /// **线程安全**:<see cref="ConcurrentDictionary{TKey,TValue}"/> + Channel 本身线程安全,
    ///   多个 agent 并发 send / read 无需额外锁。
    /// </remarks>
    public sealed class ChannelTeamInbox
    {
        // capacity=64:单 agent 未读上限;超过丢最老。够大不至于正常场景丢消息,又不至于内存炸。
        private const int Capacity = 64;

        private readonly ConcurrentDictionary<string, Channel<TeamMessage>> _channels =
            new(System.StringComparer.Ordinal);

        /// <summary>取指定 agent 的 channel(缺则懒创建一条 bounded channel)。</summary>
        private Channel<TeamMessage> GetOrAdd(string agentName) =>
            _channels.GetOrAdd(agentName, static _ =>
                Channel.CreateBounded<TeamMessage>(new BoundedChannelOptions(Capacity)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = false,
                    SingleWriter = false,
                }));

        /// <summary>取指定 agent 的只读端(缺则创建)。给需要流式消费的调用方用。</summary>
        public ChannelReader<TeamMessage> GetReader(string agentName) =>
            GetOrAdd(agentName).Reader;

        /// <summary>把消息投递到 <see cref="TeamMessage.To"/> 对应 agent 的 channel。</summary>
        public void Deliver(TeamMessage msg)
        {
            var channel = GetOrAdd(msg.To);
            // bounded + DropOldest 语义下 TryWrite 几乎总成功(满则内部丢最老再写)。
            channel.Writer.TryWrite(msg);
        }

        /// <summary>
        /// 把指定 agent channel 里的现有未读全部同步收走(drain 语义)——
        /// <see cref="ITeamBus.ReadInboxAsync"/> 用。不是流式:只收"现在已在通道里"的,不等新消息。
        /// </summary>
        public IReadOnlyList<TeamMessage> DrainUnread(string agentName)
        {
            var reader = GetOrAdd(agentName).Reader;
            var drained = new List<TeamMessage>();
            while (reader.TryRead(out var msg))
            {
                drained.Add(msg);
            }
            return drained;
        }
    }
}
