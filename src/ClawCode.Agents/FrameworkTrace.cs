using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Channels;

namespace ClawCode.Agents
{
    /// <summary>
    /// 默认的 trace 实现:无界 channel + 多订阅者各自独立消费。
    /// Phase 2 暂时没人订阅(主循环只读 AgentStreamChunk,trace 还没接入),
    /// Phase 8 TUI 那边会接一个订阅者,把事件显示成 trace 面板。
    /// </summary>
    public class FrameworkTrace : IFrameworkTrace
    {
        public readonly Channel<FrameworkEvent> _channel = Channel.CreateUnbounded<FrameworkEvent>();

        public ChannelReader<FrameworkEvent> Reader => _channel.Reader;

        ValueTask IFrameworkTrace.PublishAsync(FrameworkEvent evt, CancellationToken cancellationToken)
        {
            return _channel.Writer.WriteAsync(evt, cancellationToken);
        }
    }
}
