using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Interfaces
{
    /// <summary>
    /// ClawCode 内部事件总线。Agents 项目在关键节点 push 事件,
    /// TUI/Gateway 订阅。Channel-based,异步、多订阅者。
    /// </summary>
    public interface IFrameworkTrace
    {
        /// <summary>
        /// 订阅者通过这个 channel 持续读事件。
        /// </summary>
        System.Threading.Channels.ChannelReader<FrameworkEvent> Reader { get; }

        /// <summary>
        /// Agents 项目内部调用,向所有订阅者广播一个事件。
        /// </summary>
        /// <param name="evt"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        ValueTask PublishAsync(FrameworkEvent evt, CancellationToken cancellationToken = default);
    }
}
