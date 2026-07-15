using ClawCode.Agents.Subagent;
using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// SubagentBatchTool 单元测试 —— Phase 3。
    /// 验证主 agent 调 SubagentBatch(tasks) 时的批量并发派发行为:
    ///   1) 全成功路径:3 个子 agent 并发跑,header 显示 "3 succeeded"
    ///   2) 部分失败:1 个抛异常 + 2 个成功,header 显示 "2 succeeded, 1 failed"
    ///   3) 单个超时:BlockingFakeChatClient + 短 Timeout,失败段标 [Failed]
    ///   4) 空数组校验:返 [Error] ... non-empty
    ///   5) 超上限校验:6 个任务返 [Error] ... at most 5
    ///   6) prompt 空校验:tasks[1].prompt 空返 [Error] ... empty
    ///   7) 并发耗时:3 个任务每个延迟 200ms,并发总耗时 &lt; 500ms
    ///   8) 取消透传:外部 ct 取消,返 [Error] 或含 cancelled
    ///   9) trace 事件:3 个子 agent 并发,ToolInvoking 事件 ToolName 各不相同
    /// 不绕 AIFunction 反射层,直接调 RunBatchAsync。
    /// </summary>
    public class SubagentBatchToolTests
    {
        // ============================================================================
        // 1) 全成功路径
        // ============================================================================
        [Fact]
        public async Task RunBatch_3个子agent全成功_返回3段digest且header显示3Succeeded()
        {
            var chat = new ConcurrentFakeChatClient();
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "result-1")));
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "result-2")));
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "result-3")));

            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentBatchTool(factory, TimeSpan.FromSeconds(60));

            var tasks = new List<BatchTask>
            {
                new("task-1", "do 1"),
                new("task-2", "do 2"),
                new("task-3", "do 3"),
            };

            var result = await tool.RunBatchAsync(tasks);

            Assert.Contains("3 succeeded", result);
            Assert.Contains("0 failed", result);
            Assert.Contains("[Subagent 1/3: task-1]", result);
            Assert.Contains("[Subagent 2/3: task-2]", result);
            Assert.Contains("[Subagent 3/3: task-3]", result);
            Assert.Contains("result-1", result);
            Assert.Contains("result-2", result);
            Assert.Contains("result-3", result);
        }

        // ============================================================================
        // 2) 部分失败:1 个抛 + 2 个成功
        // ============================================================================
        [Fact]
        public async Task RunBatch_1个失败2个成功_header显示2Succeeded1Failed且失败段标Failed()
        {
            var chat = new ConcurrentFakeChatClient();
            // 顺序入队:1 个异常 + 2 个正常响应
            //   并发场景下哪个子 agent 拿到异常不确定,但不影响断言(只要求 1 failed)
            chat.EnqueueException(new InvalidOperationException("simulated LLM error"));
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok-1")));
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok-2")));

            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentBatchTool(factory, TimeSpan.FromSeconds(60));

            var tasks = new List<BatchTask>
            {
                new("task-1", "do 1"),
                new("task-2", "do 2"),
                new("task-3", "do 3"),
            };

            var result = await tool.RunBatchAsync(tasks);

            Assert.Contains("2 succeeded", result);
            Assert.Contains("1 failed", result);
            Assert.Contains("[Failed]", result);
            Assert.Contains("ok-1", result);
            Assert.Contains("ok-2", result);
        }

        // ============================================================================
        // 3) 单个超时
        // ============================================================================
        [Fact]
        public async Task RunBatch_1个超时_失败段标Failed且digest含TimedOut()
        {
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            // 短 Timeout:SubagentHandle 内部 cts.CancelAfter(100ms) 触发,
            //   返 [Subagent timed out after 100ms]
            var tool = new SubagentBatchTool(factory, TimeSpan.FromMilliseconds(100));

            var tasks = new List<BatchTask>
            {
                new("blocking-task", "do something that times out"),
            };

            var result = await tool.RunBatchAsync(tasks);

            Assert.Contains("[Failed]", result);
            Assert.True(
                result.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                result.Contains("cancelled", StringComparison.OrdinalIgnoreCase),
                $"expected digest to contain 'timed out' or 'cancelled', actual: {result}");
        }

        // ============================================================================
        // 4) 空数组校验
        // ============================================================================
        [Fact]
        public async Task RunBatch_空数组_返回ErrorNonEmpty()
        {
            var chat = new ConcurrentFakeChatClient();
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentBatchTool(factory);

            var result = await tool.RunBatchAsync(new List<BatchTask>());

            Assert.Contains("[Error]", result);
            Assert.Contains("non-empty", result);
            Assert.Empty(chat.Calls);
        }

        // ============================================================================
        // 5) 超上限校验:6 个任务
        // ============================================================================
        [Fact]
        public async Task RunBatch_6个任务_返回ErrorAtMost5()
        {
            var chat = new ConcurrentFakeChatClient();
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentBatchTool(factory);

            var tasks = new List<BatchTask>
            {
                new("t1", "p1"),
                new("t2", "p2"),
                new("t3", "p3"),
                new("t4", "p4"),
                new("t5", "p5"),
                new("t6", "p6"),
            };

            var result = await tool.RunBatchAsync(tasks);

            Assert.Contains("[Error]", result);
            Assert.Contains("at most 5", result);
            Assert.Empty(chat.Calls);
        }

        // ============================================================================
        // 6) tasks[1].prompt 空
        // ============================================================================
        [Fact]
        public async Task RunBatch_tasks1Prompt空_返回ErrorPromptEmpty()
        {
            var chat = new ConcurrentFakeChatClient();
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentBatchTool(factory);

            var tasks = new List<BatchTask>
            {
                new("t1", "valid prompt"),
                new("t2", "   "),
                new("t3", "valid prompt 3"),
            };

            var result = await tool.RunBatchAsync(tasks);

            Assert.Contains("[Error]", result);
            Assert.Contains("tasks[1].prompt is empty", result);
            Assert.Empty(chat.Calls);
        }

        // ============================================================================
        // 7) 并发耗时验证
        // ============================================================================
        [Fact]
        public async Task RunBatch_3个任务并发_总耗时小于500ms()
        {
            // 每个子 agent 延迟 200ms 模拟 LLM 延迟
            //   3 个并发(MaxConcurrency=3) → 总耗时 ≈ 200ms
            //   若串行 → 600ms+
            // 断言 < 500ms 留 buffer(SemaphoreSlim/Task.WhenAll 开销 + JIT)
            var chat = new ConcurrentFakeChatClient
            {
                DelayPerCall = TimeSpan.FromMilliseconds(200)
            };
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "r1")));
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "r2")));
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "r3")));

            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentBatchTool(factory, TimeSpan.FromSeconds(60));

            var tasks = new List<BatchTask>
            {
                new("t1", "p1"),
                new("t2", "p2"),
                new("t3", "p3"),
            };

            var sw = Stopwatch.StartNew();
            var result = await tool.RunBatchAsync(tasks);
            sw.Stop();

            // 3 个都成功(并发跑完了)
            Assert.Contains("3 succeeded", result);
            // 总耗时 < 500ms(并发);串行会 > 600ms
            Assert.True(sw.ElapsedMilliseconds < 500,
                $"expected parallel total < 500ms, actual: {sw.ElapsedMilliseconds}ms, result: {result}");
        }

        // ============================================================================
        // 8) CancellationToken 取消
        // ============================================================================
        [Fact]
        public async Task RunBatch_外部Ct取消_返回含Cancelled或Error()
        {
            // 3 个子 agent 都阻塞,100ms 后外部 ct 取消
            //   SubagentHandle 内部 linked cts 也取消 → Task.Delay 抛 OCE → catch 返 [Subagent cancelled]
            //   或者外层 try/catch 兜底返 [Error] SubagentBatch tool failed
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentBatchTool(factory, TimeSpan.FromSeconds(60));

            var tasks = new List<BatchTask>
            {
                new("t1", "p1"),
                new("t2", "p2"),
                new("t3", "p3"),
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var result = await tool.RunBatchAsync(tasks, cts.Token);

            // 期望:含 cancelled / OperationCanceled,或者外层 catch 兜底返 [Error]
            Assert.True(
                result.Contains("cancelled", StringComparison.OrdinalIgnoreCase) ||
                result.Contains("OperationCanceled", StringComparison.OrdinalIgnoreCase) ||
                result.Contains("[Error]", StringComparison.OrdinalIgnoreCase),
                $"expected cancellation-related result, actual: {result}");
        }

        // ============================================================================
        // 9) trace 事件验证
        // ============================================================================
        [Fact]
        public async Task RunBatch_3个并发_收集ToolInvoking事件且ToolName各不相同()
        {
            var chat = new ConcurrentFakeChatClient();
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "r1")));
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "r2")));
            chat.EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, "r3")));

            var trace = new FakeFrameworkTrace();
            var factory = new SubagentFactory(chat, trace);
            var tool = new SubagentBatchTool(factory, TimeSpan.FromSeconds(60));

            var tasks = new List<BatchTask>
            {
                new("t1", "p1"),
                new("t2", "p2"),
                new("t3", "p3"),
            };

            await tool.RunBatchAsync(tasks);

            // 收集所有 ToolInvoking 事件(SubagentHandle 在 RunAsync 开头发)
            var toolInvokingEvents = trace.ReadAllPublished()
                .OfType<FrameworkEvent.ToolInvoking>()
                .ToList();

            Assert.Equal(3, toolInvokingEvents.Count);
            var toolNames = toolInvokingEvents.Select(e => e.ToolName).ToHashSet();
            // 3 个事件 ToolName 各不相同
            Assert.Equal(3, toolNames.Count);
            Assert.Contains("Subagent-1/3", toolNames);
            Assert.Contains("Subagent-2/3", toolNames);
            Assert.Contains("Subagent-3/3", toolNames);
        }

        // ============================================================================
        // 测试用 fake(跟 SubagentToolTests 里的风格一致,private 嵌套类)
        // ============================================================================

        // 线程安全的 FakeChatClient 变体 —— 用于 SubagentBatch 并发场景
        //   FakeChatClient.Calls 是 List<>,NonStreamingResponses 是 Queue<>,都不是线程安全的
        //   SubagentBatch 一次起 3 个并发子 agent,共享一个 IChatClient,所以需要并发安全版本
        //   用 ConcurrentQueue + ConcurrentBag 保证入队/出队/记录调用都原子
        private sealed class ConcurrentFakeChatClient : IChatClient
        {
            private readonly ConcurrentQueue<ChatResponse> _responses = new();
            private readonly ConcurrentQueue<Exception> _exceptions = new();

            public ConcurrentBag<(IList<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = new();

            // 每次调用前等这么久(模拟 LLM 延迟,测试并发耗时用)
            public TimeSpan DelayPerCall { get; set; } = TimeSpan.Zero;

            public ChatClientMetadata Metadata => new(typeof(ConcurrentFakeChatClient).FullName!, null, null);
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void EnqueueResponse(ChatResponse response) => _responses.Enqueue(response);
            public void EnqueueException(Exception exception) => _exceptions.Enqueue(exception);

            public async Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                // ToList 物化:messages 是 IEnumerable,可能多次枚举
                Calls.Add((messages.ToList(), options));
                if (DelayPerCall > TimeSpan.Zero)
                    await Task.Delay(DelayPerCall, cancellationToken).ConfigureAwait(false);
                // 异常优先(模拟 LLM 抛错)
                if (_exceptions.TryDequeue(out var ex))
                    throw ex;
                if (_responses.TryDequeue(out var resp))
                    return resp;
                // 队列空兜底:返空响应(跟 FakeChatClient 一致)
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, ""));
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                Calls.Add((messages.ToList(), options));
                if (DelayPerCall > TimeSpan.Zero)
                    await Task.Delay(DelayPerCall, cancellationToken).ConfigureAwait(false);
                yield return new ChatResponseUpdate(ChatRole.Assistant, "");
            }

            public void Dispose() { }
        }

        // 跟 SubagentToolTests.cs 里的 ThrowingFakeChatClient 等价 —— 永远抛异常
        //   原样 copy,没改逻辑(只读字段不改字段,实际线程安全)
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

        // 跟 SubagentToolTests.cs 里的 BlockingFakeChatClient 等价 —— 阻塞到 ct 取消
        //   原样 copy,没改逻辑(只读字段不改字段,实际线程安全)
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
    }
}
