using ClawCode.Agents.Middleware;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ClawCode.Tests.Middleware
{
    /// <summary>
    /// RetryChatClient 单元测试。覆盖 llm-retry 计划的 11 个场景:
    /// 1) 首次成功,无重试
    /// 2) 前 N 次失败 → 第 N+1 次成功 → 重试 N 次后返回成功
    /// 3) 连续 MaxAttempts+1 次失败 → 抛最后一次异常,不无限循环
    /// 4) 抛 ArgumentException → 不重试,直接抛
    /// 5) 抛 429 HttpOperationException → 重试
    /// 6) 抛 401 HttpOperationException → 不重试
    /// 7) CancellationToken 取消 → 不重试,抛 OperationCanceledException
    /// 8) 流式首 chunk 前失败 + 后续成功 → 重试后正常 yield 全部 chunks
    /// 9) 流式流之中失败 + 后续成功 → 重试后从头 yield(已 yield chunks 不撤回)
    /// 10) 退避时延:delayFactory 注入返固定 TimeSpan,验证 attempt 1/2/3 的调用序列
    /// 11) trace 事件:接 FakeFrameworkTrace,验证每次重试 publish DecisionRecorded("llm.retry", ...)
    /// </summary>
    public class RetryChatClientTests
    {
        // 测试用的"假"协议层异常 —— 包含 StatusCode 属性(反射用)。
        // 实际项目里这是 HttpOperationException(Azure)或 OpenAI client 抛的异常。
        // 测试不引 Azure 包,自己造一个最小等价物。
        public sealed class FakeHttpOperationException : Exception
        {
            public int StatusCode { get; }
            public FakeHttpOperationException(int statusCode, string message) : base(message)
            {
                StatusCode = statusCode;
            }
        }

        // 不用真实 token 数,test 用的最小 config
        private static LlmRetryConfig TestConfig(int maxAttempts = 3) => new()
        {
            Enabled = true,
            MaxAttempts = maxAttempts,
            InitialDelayMs = 500,
            BackoffMultiplier = 2.0,
            MaxDelayMs = 30_000
        };

        // 注入 delayFactory 让单测瞬时返回,不会等真实时间(否则 3 次重试 = 数秒)
        private static readonly Func<int, TimeSpan> InstantDelay = _ => TimeSpan.Zero;

        // ============== 1. GetResponseAsync 首次成功,不重试 ==============
        [Fact]
        public async Task GetResponseAsync_首次成功_不重试()
        {
            var inner = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var retry = new RetryChatClient(inner, TestConfig(), delayFactory: InstantDelay);

            var result = await retry.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None);

            Assert.Equal("ok", result.Messages.First().Text);
            Assert.Single(inner.Calls);  // 只调了一次
        }

        // ============== 2. 前 N 次抛 HttpRequestException,第 N+1 次成功 ==============
        [Fact]
        public async Task GetResponseAsync_前两次抛HttpRequestException_第三次成功()
        {
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new HttpRequestException("conn1"),
                    new HttpRequestException("conn2"),
                    null  // 第 3 次不出异常
                }),
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "recovered"))
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 3), delayFactory: InstantDelay);

            var result = await retry.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None);

            Assert.Equal("recovered", result.Messages.First().Text);
            Assert.Equal(3, inner.Calls.Count);  // 调了 3 次
        }

        // ============== 3. 连续 MaxAttempts+1 次抛 HttpRequestException → 抛最后一次 ==============
        [Fact]
        public async Task GetResponseAsync_连续MaxAttemptsPlusOne次失败_抛最后一次异常不无限循环()
        {
            // 5 次都抛,MaxAttempts=3 → 1 首次 + 3 重试 = 4 次尝试,全失败 → 抛最后一次
            var lastException = new HttpRequestException("boom-3");
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new HttpRequestException("boom-1"),
                    new HttpRequestException("boom-2"),
                    new HttpRequestException("boom-3"),
                    lastException,
                    new HttpRequestException("never-reached")  // 第 5 次不会跑
                }),
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 3), delayFactory: InstantDelay);

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
                retry.GetResponseAsync(
                    new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None));

            Assert.Equal("boom-3", ex.Message);  // 第 4 次的异常(第 3 次重试)
            Assert.Equal(4, inner.Calls.Count);
        }

        // ============== 4. 抛 ArgumentException → 不重试,直接抛 ==============
        [Fact]
        public async Task GetResponseAsync_抛ArgumentException_不重试直接抛()
        {
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[] { new ArgumentException("bad-arg") }),
            };
            var retry = new RetryChatClient(inner, TestConfig(), delayFactory: InstantDelay);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                retry.GetResponseAsync(
                    new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None));

            Assert.Single(inner.Calls);  // 不重试,只调一次
        }

        // ============== 5. 抛 429 FakeHttpOperationException → 重试 ==============
        [Fact]
        public async Task GetResponseAsync_抛429_重试()
        {
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new FakeHttpOperationException(429, "rate-limited"),
                    null  // 第 2 次成功
                }),
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 5), delayFactory: InstantDelay);

            var result = await retry.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None);

            Assert.Equal("ok", result.Messages.First().Text);
            Assert.Equal(2, inner.Calls.Count);  // 1 失败 + 1 成功
        }

        // ============== 6. 抛 401 FakeHttpOperationException → 不重试 ==============
        [Fact]
        public async Task GetResponseAsync_抛401_不重试()
        {
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[] { new FakeHttpOperationException(401, "unauth") })
            };
            var retry = new RetryChatClient(inner, TestConfig(), delayFactory: InstantDelay);

            await Assert.ThrowsAsync<FakeHttpOperationException>(() =>
                retry.GetResponseAsync(
                    new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None));

            Assert.Single(inner.Calls);
        }

        // ============== 7. CancellationToken 取消 → 不重试 ==============
        [Fact]
        public async Task GetResponseAsync_CancellationToken取消_不重试直接抛()
        {
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[] { new HttpRequestException("net") })
            };
            var retry = new RetryChatClient(inner, TestConfig(), delayFactory: InstantDelay);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            // 验证:catch 子句 !ct.IsCancellationRequested 守门 → cancel 时不进入 catch,直接冒泡
            // 当前实现里 ThrowIfCancellationRequested 也会先抛 OperationCanceledException
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                retry.GetResponseAsync(
                    new[] { new ChatMessage(ChatRole.User, "hi") }, null, cts.Token));
        }

        // ============== 8. 流式首 chunk 前失败 + 后续成功 ==============
        [Fact]
        public async Task GetStreaming_首chunk前失败_重试后正常yield全部chunks()
        {
            var inner = new FakeChatClient
            {
                GetStreamingExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new HttpRequestException("first-fail"),
                    null  // 第 2 次成功
                }),
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "a"),
                    new(ChatRole.Assistant, "b"),
                    new(ChatRole.Assistant, "c")
                },
                ThrowAfterYieldingNChunks = 0  // 首 chunk 前抛
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 5), delayFactory: InstantDelay);

            var received = new List<string>();
            await foreach (var update in retry.GetStreamingResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None))
            {
                foreach (var content in update.Contents)
                {
                    if (content is TextContent tc) received.Add(tc.Text);
                }
            }

            Assert.Equal(new[] { "a", "b", "c" }, received);
            Assert.Equal(2, inner.Calls.Count);  // 1 失败 + 1 成功
        }

        // ============== 9. 流式流之中失败 + 后续成功 → 重试后从头 yield ==============
        [Fact]
        public async Task GetStreaming_流之中失败_重试后从头yield已yield不撤回()
        {
            // 第 1 轮:第 1 轮第 2 个 chunk 后抛(FakeChatClient 里 ThrowAfterYieldingNChunks=2)
            //   → InnerClient yield 了 [a, b] 后抛 → 已 yield 给下游的 [a, b] **不撤回**
            // 第 2 轮:正常 yield [a, b, c] → 下游总共收到 [a, b, a, b, c]
            var inner = new FakeChatClient
            {
                GetStreamingExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new HttpRequestException("mid-stream"),
                    null  // 第 2 次不抛
                }),
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "a"),
                    new(ChatRole.Assistant, "b"),
                    new(ChatRole.Assistant, "c")
                },
                ThrowAfterYieldingNChunks = 2  // yield 2 个 chunk 后抛(a, b 已 yield)
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 5), delayFactory: InstantDelay);

            var received = new List<string>();
            await foreach (var update in retry.GetStreamingResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None))
            {
                foreach (var content in update.Contents)
                {
                    if (content is TextContent tc) received.Add(tc.Text);
                }
            }

            // 下游看到:前半段 [a, b] + 重试重头来的 [a, b, c] = [a, b, a, b, c]
            // 这是 plan 里讲明的 UX 副作用(已 yield 不撤回)
            Assert.Equal(new[] { "a", "b", "a", "b", "c" }, received);
            Assert.Equal(2, inner.Calls.Count);
        }

        // ============== 10. delayFactory 在 attempt 1/2/3 上的调用序列 ==============
        [Fact]
        public async Task GetResponseAsync_delayFactory在每次重试时被调用attempt号正确()
        {
            var recordedAttempts = new List<int>();
            Func<int, TimeSpan> recording = attempt =>
            {
                recordedAttempts.Add(attempt);
                return TimeSpan.Zero;
            };

            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new HttpRequestException("1"),
                    new HttpRequestException("2"),
                    null  // 第 3 次成功
                }),
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 3), delayFactory: recording);

            await retry.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None);

            // 第 1 次失败后调 delayFactory(1),第 2 次失败后调 delayFactory(2),第 3 次成功不调
            Assert.Equal(new[] { 1, 2 }, recordedAttempts);
        }

        // ============== 11. trace 事件:每次重试发 llm.retry DecisionRecorded ==============
        [Fact]
        public async Task GetResponseAsync_每次重试publish_llm_retry_DecisionRecorded()
        {
            var trace = new FakeFrameworkTrace();
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new HttpRequestException("first"),
                    new HttpRequestException("second"),
                    null
                }),
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 3), trace, InstantDelay);

            await retry.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None);

            var retries = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "llm.retry")
                .ToList();
            Assert.Equal(2, retries.Count);  // 2 次失败 → 2 次重试事件
            Assert.All(retries, r => Assert.Equal("retrying", r.Outcome));
            Assert.Contains(retries, r => r.Context.Contains("HttpRequestException"));
        }

        // ============== 附加测试:5xx status (503) 也重试(为对称覆盖 5xx 整个范围)==============
        [Fact]
        public async Task GetResponseAsync_抛503_重试()
        {
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new FakeHttpOperationException(503, "service-unavailable"),
                    null
                }),
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 5), delayFactory: InstantDelay);

            var result = await retry.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None);

            Assert.Equal("ok", result.Messages.First().Text);
            Assert.Equal(2, inner.Calls.Count);
        }

        // ============== 附加测试:500 不重试边界(500 在 5xx 范围内 → 应该重试)==============
        [Fact]
        public async Task GetResponseAsync_抛500_重试()
        {
            var inner = new FakeChatClient
            {
                GetResponseExceptions = new Queue<Exception?>(new Exception?[]
                {
                    new FakeHttpOperationException(500, "internal"),
                    null
                }),
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var retry = new RetryChatClient(inner, TestConfig(maxAttempts: 5), delayFactory: InstantDelay);

            var result = await retry.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "hi") }, null, CancellationToken.None);

            Assert.Equal("ok", result.Messages.First().Text);
            Assert.Equal(2, inner.Calls.Count);
        }

        // ============== 附加测试:Reflected FakeHttpOperationException 真的能被 IsTransient 识别 ==============
        // (内部防御:确认我们造的测试异常跟生产 HttpOperationException 形状一致,反射 read StatusCode 能工作)
        [Fact]
        public void IsTransient_可以反射读到_FakeHttpOperationException_StatusCode()
        {
            var ex = new FakeHttpOperationException(429, "x");
            var prop = ex.GetType().GetProperty("StatusCode");
            Assert.NotNull(prop);
            Assert.Equal(429, prop.GetValue(ex));
        }
    }
}
