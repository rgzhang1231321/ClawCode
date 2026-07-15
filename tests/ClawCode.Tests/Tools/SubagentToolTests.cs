using ClawCode.Agents.Subagent;
using ClawCode.Agents.Tools;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// SubagentTool 单元测试 —— 验证主 agent 调 Task(description, prompt) 时:
    ///   1) 成功路径:返 "[Subagent: {desc}]\n[Iterations: N, Elapsed: Xms]\n\n{digest}"
    ///   2) header 含 [Subagent: ...] 前缀
    ///   3) header 含 Iterations / Elapsed 元数据(让主 agent 算代价)
    ///   4) 参数校验:空 description / 空 prompt → 返 [Error] 字符串不调子 agent
    ///   5) 子 agent 失败(LLM 抛):返 "[Subagent: ...] [Failed] [Elapsed: Xms]" 形式
    ///   6) 取消透传:外部 ct 取消 → 异常路径走 cancellation,返 [Failed] (具体 message 由 SubagentHandle 决定)
    /// 用 FakeChatClient / ThrowingFakeChatClient 替代真实 LLM,无网络依赖。
    /// </summary>
    public class SubagentToolTests
    {
        // ============================================================================
        // 1) 成功路径
        // ============================================================================
        [Fact]
        public async Task RunSubagent_纯文本响应_返结果含SubagentPrefix和Digest()
        {
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Found 3 TODO comments"))
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentTool(factory, TimeSpan.FromSeconds(60));

            var result = await tool.RunSubagentAsync("find TODO comments", "search for TODO");

            // header: "[Subagent: find TODO comments]"
            Assert.Contains("[Subagent: find TODO comments]", result);
            // digest 透传子 agent 的文本
            Assert.Contains("Found 3 TODO comments", result);
        }

        // ============================================================================
        // 2) header 含 Iterations / Elapsed 元数据
        // ============================================================================
        [Fact]
        public async Task RunSubagent_纯文本响应_结果含Iterations和Elapsed元数据()
        {
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentTool(factory, TimeSpan.FromSeconds(60));

            var result = await tool.RunSubagentAsync("test", "do something");

            // header 形如 "[Subagent: test]\n[Iterations: 0, Elapsed: 5ms]\n\ndone"
            //   纯文本响应 → Iterations=0
            //   Elapsed 是非负整数
            Assert.Contains("Iterations: 0", result);
            Assert.Contains("Elapsed: ", result);
            Assert.Matches(@"Elapsed: \d+ms", result);
        }

        [Fact]
        public async Task RunSubagent_调工具_结果含Iterations大于0()
        {
            // 第一轮:Assistant 调 Read → 第二轮:Assistant 出最终文本 → Iterations=1
            var testFile = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "clawcode_tasktool_" + Guid.NewGuid().ToString("N") + ".txt");
            System.IO.File.WriteAllText(testFile, "tasktool test content");
            try
            {
                var chat = new FakeChatClient
                {
                    NonStreamingResponses = new Queue<ChatResponse>(new[]
                    {
                        new ChatResponse(new ChatMessage(ChatRole.Assistant, new List<AIContent>
                        {
                            new FunctionCallContent("call-1", "Read", new Dictionary<string, object?>
                            {
                                ["path"] = testFile
                            })
                        })),
                        new ChatResponse(new ChatMessage(ChatRole.Assistant, "read ok")),
                    })
                };
                var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
                var tool = new SubagentTool(factory, TimeSpan.FromSeconds(60));

                var result = await tool.RunSubagentAsync("read file", "read the file");

                // 调了 1 次工具 → Iterations: 1
                Assert.Contains("Iterations: 1", result);
                Assert.Contains("read ok", result);
            }
            finally
            {
                try { System.IO.File.Delete(testFile); } catch { }
            }
        }

        // ============================================================================
        // 3) 参数校验
        // ============================================================================
        [Fact]
        public async Task RunSubagent_空description返Error字符串不调子Agent()
        {
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "should not be called"))
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentTool(factory);

            var result = await tool.RunSubagentAsync("", "some prompt");

            // 走 [Error] 路径,没调子 agent → ChatClient.Calls 应该空
            Assert.Contains("[Error]", result);
            Assert.Contains("description", result);
            Assert.Empty(chat.Calls);
        }

        [Fact]
        public async Task RunSubagent_空prompt返Error字符串不调子Agent()
        {
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "should not be called"))
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentTool(factory);

            var result = await tool.RunSubagentAsync("valid desc", "   ");

            Assert.Contains("[Error]", result);
            Assert.Contains("prompt", result);
            Assert.Empty(chat.Calls);
        }

        // ============================================================================
        // 4) 子 agent 失败(LLM 抛)→ header 标 [Failed] + SubagentTool 不 throw 异常
        // ============================================================================
        [Fact]
        public async Task RunSubagent_子Agent失败_结果含Failed标记且工具不Throw()
        {
            // ThrowingFakeChatClient 永远抛 → SubagentHandle 兜底返 Success=false →
            // SubagentTool 用失败 header 拼 [Failed] 标记 + SubagentHandle 提供的 [Subagent failed: ...] digest
            var chat = new ThrowingFakeChatClient
            {
                ExceptionToThrow = new InvalidOperationException("simulated LLM error")
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentTool(factory, TimeSpan.FromSeconds(60));

            // 不应该 throw —— 返字符串
            var result = await tool.RunSubagentAsync("test", "do something");

            Assert.NotNull(result);
            Assert.NotEmpty(result);
            Assert.Contains("[Subagent: test]", result);
            Assert.Contains("[Failed]", result);
            Assert.Contains("[Subagent failed", result);
        }

        // ============================================================================
        // 5) 取消透传:外部 ct 取消 → SubagentHandle 兜底返 [Subagent cancelled] → header 标 [Failed]
        // ============================================================================
        [Fact]
        public async Task RunSubagent_外部取消_结果含Failed标记和CancelledDigest()
        {
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var tool = new SubagentTool(factory, TimeSpan.FromSeconds(60));
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var result = await tool.RunSubagentAsync("test", "do something", cts.Token);

            Assert.Contains("[Subagent: test]", result);
            Assert.Contains("[Failed]", result);
            Assert.Contains("[Subagent cancelled", result, System.StringComparison.OrdinalIgnoreCase);
        }

        // ============================================================================
        // 测试用的辅助 fake(跟 SubagentFactoryTests 里的 ThrowingFakeChatClient 等价,
        //   放这里避免跨测试文件依赖 private 嵌套类)
        // ============================================================================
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
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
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
