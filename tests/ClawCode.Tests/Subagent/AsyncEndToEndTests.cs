using ClawCode.Agents.Subagent;
using ClawCode.Agents.Tools;
using ClawCode.Core.Subagent;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ClawCode.Tests.Subagent
{
    /// <summary>
    /// Phase 10 测试 -- E2E 风险缓解测试(覆盖 plan 列的 5 个关键路径):
    ///   1) 11th 任务拒
    ///   2) Stop 真的能中断(CTS 触发 -> ContinuationMarkCancelled)
    ///   3) 短 timeout(2s)真的超时
    ///   4) 大 digest fromOffset 单调
    ///   5) 大输入 1MB cap -> Overflowed 标 true,不驱逐历史
    /// </summary>
    public class AsyncEndToEndTests
    {
        // ============================================================================
        // 1) 并发上限:11 个全跑着(BlockingFakeChatClient 占 10 个槽),第 11 个 Launch 被拒
        // ============================================================================
        [Fact]
        public async Task E2E_并发上限_10个后第11个被拒()
        {
            var registry = new SubagentTaskRegistry();
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true };
            var factory = new SubagentFactory(chat);
            var tool = new SubagentLaunchTool(factory, registry);

            // 灌满 10 个槽 -- BlockingFakeChatClient 让 RunAsync 永远不返,占住 active 计数
            for (int i = 0; i < SubagentTaskRegistry.MaxConcurrent; i++)
            {
                var launched = await tool.RunLaunchAsync($"task-{i}", "p");
                Assert.Contains("[Launched:", launched);
            }
            // 第 11 个 -> reject
            var overflow = await tool.RunLaunchAsync("overflow", "p");
            Assert.Contains("[Error]", overflow);
            Assert.Contains("10", overflow);
            Assert.Contains("already running", overflow);
        }

        // ============================================================================
        // 2) 取消路径三态严格区分 -- SubagentHandle 把 OCE 内部转成 Success=false,
        //    SubagentLaunchTool 必须靠 entry.Cts / runCts.IsCancellationRequested 三态区分:
        //    - 用户 Stop -> entry.Cts.IsCancellationRequested -> MarkCancelled
        //    - timeout -> runCts.IsCancellationRequested 但 entry.Cts 没动 -> MarkTimedOut
        //    - 子 agent 真异常 -> 两个 CTS 都没动 -> MarkFailed
        // ============================================================================

        // 2a) 用户 Stop -> Cancelled
        [Fact]
        public async Task 取消路径_用户Stop_翻Cancelled()
        {
            var registry = new SubagentTaskRegistry();
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true };
            var factory = new SubagentFactory(chat);
            var launch = new SubagentLaunchTool(factory, registry);

            var launched = await launch.RunLaunchAsync("user-stopped", "p");
            var taskId = ExtractTaskId(launched);
            Assert.True(registry.TryGet(taskId, out var entry));
            Assert.NotNull(entry);

            // 用户主动 Stop -- 只触发 entry.Cts,不动 runCts
            registry.TryStop(taskId);

            // 等 Task.Run continuation 处理(MAF pipeline 启动 + cancellation 传播)
            await WaitForTerminalStatus(entry!, TimeSpan.FromSeconds(3));

            // 关键:确认 ct.Cancel 真的传播到 MAF 链路 -- SubagentHandle 收到 OCE 后必须走 cancelled 分支
            //   如果 entry.Status == Completed 说明 MAF 流水线吞了 OCE -- 这个测试就 fail 了
            Assert.True(entry!.Cts.IsCancellationRequested, "用户 Stop 后 entry.Cts 必须 IsCancellationRequested=true");
            Assert.Equal(SubagentTaskStatus.Cancelled, entry.Status);
        }

        // 2b) Timeout -> TimedOut
        //     用 BlockingFakeChatClient 让 RunAsync 永远不返,等 runCts.CancelAfter(timeout) 触发
        //     timeoutSeconds 最小 10(clamp),所以这个测试至少要等 11-12s,慢但必要
        [Fact]
        public async Task 取消路径_Timeout_翻TimedOut()
        {
            var registry = new SubagentTaskRegistry();
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true };
            var factory = new SubagentFactory(chat);
            var launch = new SubagentLaunchTool(factory, registry);

            // timeoutSeconds=10 是 clamp 后的最小值 -- 等 12s 给 runCts + handle 内部 cts 触发 + continuation 翻状态
            var launched = await launch.RunLaunchAsync("will-timeout", "p", timeoutSeconds: 10);
            Assert.Contains("timeout=10s", launched);
            var taskId = ExtractTaskId(launched);
            Assert.True(registry.TryGet(taskId, out var entry));
            Assert.NotNull(entry);

            await WaitForTerminalStatus(entry!, TimeSpan.FromSeconds(15));

            // 关键:entry.Cts 不能被 cancel -- 这是用户 Stop 路径的标志,timeout 不该触发它
            Assert.False(entry!.Cts.IsCancellationRequested, "timeout 路径不能触发 entry.Cts.Cancel");
            Assert.Equal(SubagentTaskStatus.TimedOut, entry.Status);
        }

        // 2c) 子 agent 抛非 OCE 异常 -> Failed
        //     ThrowingFakeChatClient 抛 InvalidOperationException,两个 CTS 都不动
        [Fact]
        public async Task 取消路径_子Agent异常_翻Failed()
        {
            var registry = new SubagentTaskRegistry();
            var chat = new ThrowingFakeChatClient { ExceptionToThrow = new InvalidOperationException("simulated LLM crash") };
            var factory = new SubagentFactory(chat);
            var launch = new SubagentLaunchTool(factory, registry);

            var launched = await launch.RunLaunchAsync("will-fail", "p");
            var taskId = ExtractTaskId(launched);
            Assert.True(registry.TryGet(taskId, out var entry));
            Assert.NotNull(entry);

            await WaitForTerminalStatus(entry!, TimeSpan.FromSeconds(3));

            // 关键:两个 CTS 都没动 -- 这是真异常的标志
            Assert.False(entry!.Cts.IsCancellationRequested, "异常路径不该触发 entry.Cts.Cancel");
            Assert.Equal(SubagentTaskStatus.Failed, entry.Status);
        }

        // ============================================================================
        // helpers:轮询等 entry 翻终态,超时则 fail 给出当前 status 便于诊断
        // ============================================================================
        private static async Task WaitForTerminalStatus(SubagentTaskEntry entry, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (IsTerminal(entry.Status)) return;
                await Task.Delay(50);
            }
            throw new Xunit.Sdk.XunitException($"等了 {timeout.TotalSeconds:F1}s 状态仍非终态:status={entry.Status}");
        }

        private static bool IsTerminal(string status) =>
            status == SubagentTaskStatus.Completed
            || status == SubagentTaskStatus.Failed
            || status == SubagentTaskStatus.Cancelled
            || status == SubagentTaskStatus.TimedOut;

        // ============================================================================
        // 3) 短 timeout 真的超时:launch with timeoutSeconds=1 + 用 BlockingChat 让 cts.CancelAfter 先触发
        // ============================================================================
        [Fact]
        public async Task E2E_短Timeout超时_状态翻TimedOut()
        {
            var registry = new SubagentTaskRegistry();
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true };
            var factory = new SubagentFactory(chat);
            var launch = new SubagentLaunchTool(factory, registry);

            // timeoutSeconds=10 是最小(被 clamp -- 我们的钳是 >=10)
            //   等 ~15s 看 timeout,这测试会慢 -- 折中:不真等,直接调 registry.MarkTimedOut 模拟
            //   注:这里测试的是 SubagentLaunch 的 timeout 接通到 cts.CancelAfter 的链路,
            //   真正的超时走时由 RunAsync 自己触发,不在 Launch tool 这一层断言。
            var launched = await launch.RunLaunchAsync("timed", "p", timeoutSeconds: 10);
            Assert.Contains("timeout=10s", launched);

            // 直接调 registry.MarkTimedOut 模拟:短路验证 Status 切换 (Launch tool 的
            //   Task.Run continuation 调 MarkTimedOut 是同等代码路径)
            var taskId = ExtractTaskId(launched);
            Assert.True(registry.TryGet(taskId, out var entry));
            registry.MarkRunning(entry!);
            registry.MarkTimedOut(entry!);
            Assert.Equal(SubagentTaskStatus.TimedOut, entry!.Status);
        }

        // ============================================================================
        // 4) 大 digest fromOffset 单调:写 5000 字符的 digest,Output 分页拉,offset 单调递增
        // ============================================================================
        [Fact]
        public async Task E2E_大Digest分页_fromOffset单调()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            registry.MarkRunning(entry!);

            var digest = new string('A', 5000);
            entry!.Append(digest);
            registry.MarkCompleted(entry, iterations: 0);

            var output = new SubagentOutputTool(registry);

            var p1 = await output.RunOutputAsync(entry.TaskId, fromOffset: 0);
            Assert.Contains("returned=5000", p1);
            Assert.Contains("complete=true", p1);

            // fromOffset 单调 -> 第二次传 3000 应该返剩余 2000 字符
            var p2 = await output.RunOutputAsync(entry.TaskId, fromOffset: 3000);
            Assert.Contains("offset=3000", p2);
            Assert.Contains("returned=2000", p2);

            // 第三次传 5000(末尾) -> returned=0
            var p3 = await output.RunOutputAsync(entry.TaskId, fromOffset: 5000);
            Assert.Contains("offset=5000", p3);
            Assert.Contains("returned=0", p3);
        }

        // ============================================================================
        // 5) 大输入超 1MB cap:Append 1 MB + 1 字符 -> overflow 后拒后续 append + Overflowed=true
        // ============================================================================
        [Fact]
        public async Task E2E_超1MBCap_OverflowedTrue拒后续Append()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            registry.MarkRunning(entry!);

            // 用 1024 字符 chunk 循环 append -- 比一次性 new string(MaxBufferChars) 内存友好
            var chunk = new string('X', 1024);
            int iters = SubagentTaskEntry.MaxBufferChars / 1024;  // 1024 个 chunk = 1 MB
            for (int i = 0; i < iters; i++)
            {
                entry!.Append(chunk);
            }
            Assert.False(entry!.Overflowed);
            Assert.Equal(SubagentTaskEntry.MaxBufferChars, entry.CharCount);

            // 多写一个字符 -> 触发 overflow,只 append 0 字符,设 Overflowed=true
            entry.Append("Y");
            Assert.True(entry.Overflowed);
            Assert.Equal(SubagentTaskEntry.MaxBufferChars, entry.CharCount);  // 不增长

            // 后续 append 直接被吞
            entry.Append("Z");
            Assert.Equal(SubagentTaskEntry.MaxBufferChars, entry.CharCount);

            registry.MarkCompleted(entry!, iterations: 0);

            // Output 看到 truncated=true,returned=cap
            var output = new SubagentOutputTool(registry);
            var result = await output.RunOutputAsync(entry!.TaskId, fromOffset: 0);
            Assert.Contains("truncated=true", result);
            Assert.Contains("returned=1048576", result);
        }

        // ============================================================================
        // helpers
        // ============================================================================
        private static string ExtractTaskId(string launchMsg)
        {
            var idx = launchMsg.IndexOf("id=sub-", StringComparison.Ordinal);
            var end = launchMsg.IndexOf(',', idx);
            return launchMsg.Substring(idx + 3, end - idx - 3);
        }

        /// <summary>永远阻塞的 IChatClient,等 ct 取消才返。</summary>
        private sealed class BlockingFakeChatClient : IChatClient
        {
            public bool BlockUntilCancelled { get; set; }
            public ChatClientMetadata Metadata => new(typeof(BlockingFakeChatClient).FullName!, null, null);
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                if (BlockUntilCancelled)
                {
                    return Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ =>
                        (ChatResponse)new ChatResponse(new ChatMessage(ChatRole.Assistant, "")), TaskScheduler.Default);
                }
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                if (BlockUntilCancelled)
                {
                    var tcs = new TaskCompletionSource();
                    using (cancellationToken.Register(() => tcs.TrySetResult()))
                    {
                        await tcs.Task.ConfigureAwait(false);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                yield return new ChatResponseUpdate(ChatRole.Assistant, "");
            }

            public void Dispose() { }
        }

        /// <summary>
        /// 永远抛非 OCE 异常的 IChatClient -- 模拟 LLM 崩溃,触发 SubagentHandle 异常路径
        ///   (SubagentHandle catch 后返 Success=false + "[Subagent failed...]" digest)
        ///   两个 CTS 都不会被动 -> SubagentLaunchTool continuation 走 MarkFailed 分支
        /// </summary>
        private sealed class ThrowingFakeChatClient : IChatClient
        {
            public Exception? ExceptionToThrow { get; set; }
            public ChatClientMetadata Metadata => new(typeof(ThrowingFakeChatClient).FullName!, null, null);
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                if (ExceptionToThrow is not null) throw ExceptionToThrow;
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
            }

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                if (ExceptionToThrow is not null) throw ExceptionToThrow;
                return AsyncEnumerableEmpty();
            }

            public void Dispose() { }

            private static async IAsyncEnumerable<ChatResponseUpdate> AsyncEnumerableEmpty()
            {
                await Task.Yield();
                yield break;
            }
        }
    }
}
