using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;

namespace ClawCode.Tests.TestHelpers
{
    /// <summary>
    /// 假的 IFrameworkTrace:用真实 Channel(跟生产 FrameworkTrace 一致),
    /// 额外维护 Published 列表方便测试断言"哪些事件被发出来了"。
    /// </summary>
    public sealed class FakeFrameworkTrace : IFrameworkTrace
    {
        // 无界 channel:跟生产实现一致,测试不会触发 backpressure
        private readonly Channel<FrameworkEvent> _channel = Channel.CreateUnbounded<FrameworkEvent>();

        public ChannelReader<FrameworkEvent> Reader => _channel.Reader;

        // 已发布事件快照:lock 保护,多线程访问安全
        //   生产 FrameworkTrace 没这个 —— 测试专用,因为测试要断言事件序列
        public List<FrameworkEvent> Published { get; } = new();

        public ValueTask PublishAsync(FrameworkEvent evt, CancellationToken cancellationToken = default)
        {
            lock (Published) Published.Add(evt);
            return _channel.Writer.WriteAsync(evt, cancellationToken);
        }

        // 拿一份快照:测试断言时用,避免直接持有 Published 引用被并发修改
        public List<FrameworkEvent> ReadAllPublished()
        {
            lock (Published) return new List<FrameworkEvent>(Published);
        }
    }
}
