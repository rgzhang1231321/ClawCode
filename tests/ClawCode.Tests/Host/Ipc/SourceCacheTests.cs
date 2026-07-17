using ClawCode.Host.Ipc;
using Microsoft.Extensions.AI;
using System;
using System.Threading;
using Xunit;

namespace ClawCode.Tests.Host.Ipc
{
    /// <summary>
    /// Phase 3:SourceCache 单槽缓存单测。
    /// 对齐 docs/ipc-protocol.md §6:D2 决策 + 单槽即可。
    /// </summary>
    public class SourceCacheTests
    {
        // 构造一个最小的 ToolApprovalRequestContent 给 SourceCache 用
        //   注意 ToolApprovalRequestContent 需要一个 FunctionCallContent -- 用 dummy
        private static ToolApprovalRequestContent MakeSource(string requestId) =>
            new(requestId, new FunctionCallContent(requestId, "TestTool", new System.Collections.Generic.Dictionary<string, object?>()));

        [Fact]
        public void Set_然后_Take_返回Source()
        {
            var cache = new SourceCache();
            var src = MakeSource("req-1");
            cache.Set("req-1", src);
            var taken = cache.TryTake("req-1");
            Assert.Same(src, taken);
        }

        [Fact]
        public void Take_不同RequestId_返回null()
        {
            var cache = new SourceCache();
            cache.Set("req-1", MakeSource("req-1"));
            var taken = cache.TryTake("req-other");
            Assert.Null(taken);
            // req-1 还在
            Assert.NotNull(cache.TryTake("req-1"));
        }

        [Fact]
        public void Take_同RequestId两次_第二次返回null()
        {
            var cache = new SourceCache();
            cache.Set("req-1", MakeSource("req-1"));
            Assert.NotNull(cache.TryTake("req-1"));
            Assert.Null(cache.TryTake("req-1"));   // 重入防护
        }

        [Fact]
        public void Set_覆盖_新Source替换旧Source()
        {
            var cache = new SourceCache();
            var src1 = MakeSource("req-1");
            var src2 = MakeSource("req-1");
            cache.Set("req-1", src1);
            cache.Set("req-1", src2);   // 覆盖
            Assert.Same(src2, cache.TryTake("req-1"));
        }

        [Fact]
        public void Clear_之后TryTake返回null()
        {
            var cache = new SourceCache();
            cache.Set("req-1", MakeSource("req-1"));
            cache.Clear();
            Assert.Null(cache.TryTake("req-1"));
            Assert.Null(cache.PeekRequestId());
        }

        [Fact]
        public void PeekRequestId_不消耗缓存()
        {
            var cache = new SourceCache();
            cache.Set("req-1", MakeSource("req-1"));
            Assert.Equal("req-1", cache.PeekRequestId());
            // peek 后还能 take
            Assert.NotNull(cache.TryTake("req-1"));
        }

        [Fact]
        public void Set_空RequestId_抛异常()
        {
            var cache = new SourceCache();
            Assert.Throws<ArgumentException>(() => cache.Set("", MakeSource("x")));
            Assert.Throws<ArgumentNullException>(() => cache.Set("req-1", null!));
        }

        [Fact]
        public void TryTake_空RequestId_抛异常()
        {
            var cache = new SourceCache();
            Assert.Throws<ArgumentException>(() => cache.TryTake(""));
        }

        [Fact]
        public void 并发Set_TryTake_线程安全()
        {
            // 简单并发测试:多线程 Set + TryTake,不应崩溃
            // 不严格验证状态机(单槽语义下很难测试),只要不死锁不抛异常就算通过
            var cache = new SourceCache();
            using var startGate = new ManualResetEventSlim(false);
            var tasks = new System.Collections.Generic.List<Thread>();
            for (var i = 0; i < 8; i++)
            {
                var tid = i;
                tasks.Add(new Thread(() =>
                {
                    startGate.Wait();
                    for (var k = 0; k < 100; k++)
                    {
                        cache.Set($"req-{tid}-{k}", MakeSource($"req-{tid}-{k}"));
                        cache.TryTake($"req-{tid}-{k}");
                    }
                }));
                tasks[i].Start();
            }
            startGate.Set();
            foreach (var t in tasks) t.Join();
            // 不报错 = 通过
            Assert.True(true);
        }
    }
}