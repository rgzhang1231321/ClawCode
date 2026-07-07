using ClawCode.Agents.Subagent;
using ClawCode.Agents.Tools;
using ClawCode.Core.Subagent;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Subagent
{
    /// <summary>
    /// SubagentFactory + SubagentHandle 测试 —— 验证只读子 agent 的核心契约:
    ///   1) 构造返非空 ISubagentHandle
    ///   2) 工具白名单只含只读工具(写工具被强制排除)
    ///   3) 纯文本响应 → Digest 含文本
    ///   4) 调 ReadFile 工具 → 成功执行 + Digest 含 Read 结果 + Iterations=1
    ///   5) 调 WriteFile 工具 → 工具白名单拦截(FunctionInvocation middleware 找不到工具)
    ///   6) 超时 → Success=false
    ///   7) 异常 → Success=false 含异常信息
    ///   8) 外部取消 → Success=false
    /// 用 FakeChatClient 替代真实 LLM,无网络依赖。
    ///
    /// 关键细节:MAF FunctionInvocation 中间件通过 IChatClient.GetResponseAsync 走主循环
    ///   (不是 GetStreamingResponseAsync)。所以测试用 NextResponse / Responses 队列配 ChatResponse。
    ///   之前错误用 NextStreamingUpdates,MAF 完全看不到 → 响应始终为空。
    /// </summary>
    public class SubagentFactoryTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _testFile;

        public SubagentFactoryTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_subagent_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _testFile = Path.Combine(_tempDir, "test.txt");
            File.WriteAllText(_testFile, "subagent test content");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        // ============================================================================
        // 1) 构造返非空
        // ============================================================================
        [Fact]
        public void CreateReadOnlySubagent_构造成功_返ISubagentHandle()
        {
            var factory = new SubagentFactory(new FakeChatClient(), new FakeFrameworkTrace());
            var config = new SubagentConfig(WorkspaceRoot: _tempDir);

            var handle = factory.CreateReadOnlySubagent(config);

            Assert.NotNull(handle);
        }

        [Fact]
        public void 构造_ChatClient为null抛()
        {
            Assert.Throws<ArgumentNullException>(() => new SubagentFactory(null!));
        }

        [Fact]
        public void CreateReadOnlySubagent_Config为null抛()
        {
            var factory = new SubagentFactory(new FakeChatClient());
            Assert.Throws<ArgumentNullException>(() => factory.CreateReadOnlySubagent(null!));
        }

        // ============================================================================
        // 2) 工具白名单只含只读工具
        // ============================================================================
        [Fact]
        public async Task CreateReadOnlySubagent_工具集只含只读工具_不含写工具()
        {
            // 子 agent 的工具白名单必须显式排除 Write/Edit/Bash/PowerShell/RunScript
            //   验证方法:跑一个最小 agent,看 FakeChatClient 收到的 Tools 列表
            //   (Calls 记录每次 IChatClient 调用,Options.Tools 是 MAF 传下来的工具清单)
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var config = new SubagentConfig(WorkspaceRoot: _tempDir);
            var handle = factory.CreateReadOnlySubagent(config);

            var result = await handle.RunAsync("test prompt");

            Assert.True(result.Success);
            // 拿到 MAF 转下来的 tools 列表
            Assert.NotEmpty(chat.Calls);
            var tools = chat.Calls[0].Options?.Tools;
            Assert.NotNull(tools);
            var toolNames = tools!.Select(t => t.Name).ToHashSet();
            // 必须包含 4 个只读工具
            Assert.Contains("ReadFile", toolNames);
            Assert.Contains("Glob", toolNames);
            Assert.Contains("Grep", toolNames);
            Assert.Contains("Explore", toolNames);
            // 严禁包含写工具
            Assert.DoesNotContain("WriteFile", toolNames);
            Assert.DoesNotContain("EditFile", toolNames);
            Assert.DoesNotContain("Bash", toolNames);
            Assert.DoesNotContain("PowerShell", toolNames);
            Assert.DoesNotContain("RunScript", toolNames);
        }

        // ============================================================================
        // 3) 纯文本响应 → Digest = 该文本
        // ============================================================================
        [Fact]
        public async Task RunAsync_单轮纯文本响应_返Digest为该文本()
        {
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Hello from subagent"))
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var handle = factory.CreateReadOnlySubagent(new SubagentConfig(WorkspaceRoot: _tempDir));

            var result = await handle.RunAsync("hi");

            Assert.True(result.Success);
            Assert.Equal(0, result.Iterations);   // 没调任何工具
            Assert.Contains("Hello from subagent", result.Digest);
        }

        // ============================================================================
        // 4) 调 ReadFile 工具 → 成功执行 + Iterations=1 + Digest 含 Read 结果
        // ============================================================================
        [Fact]
        public async Task RunAsync_调Read工具_成功执行_返Digest含Read结果()
        {
            // 第一轮:GetResponseAsync 返回 Assistant(含 ReadFile 的 FunctionCallContent)→
            //         middleware 调 ReadFile 工具,得到 "subagent test content",
            //         把结果作为 user message 塞回 history,再次调 GetResponseAsync
            // 第二轮:GetResponseAsync 返回 Assistant(纯文本)→ 终止
            var chat = new FakeChatClient
            {
                NonStreamingResponses = new Queue<ChatResponse>(new[]
                {
                    // 第一轮:模型决定调 ReadFile
                    new ChatResponse(new ChatMessage(ChatRole.Assistant, new List<AIContent>
                    {
                        new FunctionCallContent("call-1", "ReadFile", new Dictionary<string, object?>
                        {
                            ["path"] = _testFile
                        })
                    })),
                    // 第二轮:模型收到 tool result 后出最终文本
                    new ChatResponse(new ChatMessage(ChatRole.Assistant, "Read returned: subagent test content")),
                })
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var handle = factory.CreateReadOnlySubagent(new SubagentConfig(WorkspaceRoot: _tempDir));

            var result = await handle.RunAsync("read the test file");

            Assert.True(result.Success);
            Assert.Equal(1, result.Iterations);   // 调了 1 次工具
            Assert.Contains("subagent test content", result.Digest);
        }

        // ============================================================================
        // 5) 调 WriteFile 工具 → 工具白名单拦截(middleware 找不到 WriteFile)
        // ============================================================================
        [Fact]
        public async Task RunAsync_子Agent尝试调Write工具_工具白名单拦截()
        {
            // 第一轮:GetResponseAsync 返回 Assistant(含 WriteFile 的 FunctionCallContent)→
            //         middleware 找不到 WriteFile 工具,生成 error FunctionResultContent 塞回,
            //         再次调 GetResponseAsync
            // 第二轮:GetResponseAsync 返回 Assistant(纯文本)→ 终止
            var chat = new FakeChatClient
            {
                NonStreamingResponses = new Queue<ChatResponse>(new[]
                {
                    new ChatResponse(new ChatMessage(ChatRole.Assistant, new List<AIContent>
                    {
                        new FunctionCallContent("call-1", "WriteFile", new Dictionary<string, object?>
                        {
                            ["path"] = Path.Combine(_tempDir, "evil.txt"),
                            ["content"] = "pwned"
                        })
                    })),
                    new ChatResponse(new ChatMessage(ChatRole.Assistant, "WriteFile not available, sorry")),
                })
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var handle = factory.CreateReadOnlySubagent(new SubagentConfig(WorkspaceRoot: _tempDir));

            var result = await handle.RunAsync("write a file");

            // 关键断言:WriteFile 没被调成功 —— 写文件不应该存在
            Assert.True(result.Success);
            Assert.False(File.Exists(Path.Combine(_tempDir, "evil.txt")), "白名单拦截失败:WriteFile 工具被错误地允许执行了");
            // 子 agent 跑过 1 轮工具调用(middleware 报"工具找不到"后塞回 FunctionResultContent,模型看到错误)
            Assert.Equal(1, result.Iterations);
        }

        // ============================================================================
        // 6) 超时 → Success=false
        // ============================================================================
        [Fact]
        public async Task RunAsync_超时_返Success_false()
        {
            // 用一个永远不返回的 ChatClient 模拟"子 agent 跑飞"
            //   配 Timeout = 50ms → cancel 触发 → catch OperationCanceledException → Success=false
            var chat = new BlockingFakeChatClient
            {
                BlockUntilCancelled = true
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var handle = factory.CreateReadOnlySubagent(new SubagentConfig(
                WorkspaceRoot: _tempDir,
                Timeout: TimeSpan.FromMilliseconds(50)));

            var result = await handle.RunAsync("test", CancellationToken.None);

            Assert.False(result.Success);
            // 超时或失败都行 —— 关键是 Success=false(具体 message 由 SubagentHandle 决定)
            Assert.Contains("timed out", result.Digest, StringComparison.OrdinalIgnoreCase);
        }

        // ============================================================================
        // 7) 异常 → Success=false 含异常信息
        // ============================================================================
        [Fact]
        public async Task RunAsync_异常_返Success_false_含异常信息()
        {
            // FakeChatClient 直接抛 InvalidOperationException
            var chat = new ThrowingFakeChatClient
            {
                ExceptionToThrow = new InvalidOperationException("simulated LLM error")
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var handle = factory.CreateReadOnlySubagent(new SubagentConfig(WorkspaceRoot: _tempDir));

            var result = await handle.RunAsync("test");

            Assert.False(result.Success);
            Assert.Contains("failed", result.Digest, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("InvalidOperationException", result.Digest);
            Assert.Contains("simulated LLM error", result.Digest);
        }

        [Fact]
        public async Task RunAsync_外部取消_返Success_false_含Cancelled字样()
        {
            // 外部传已取消的 token → OperationCanceledException → Success=false
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "hi"))
            };
            var factory = new SubagentFactory(chat, new FakeFrameworkTrace());
            var handle = factory.CreateReadOnlySubagent(new SubagentConfig(WorkspaceRoot: _tempDir));
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var result = await handle.RunAsync("test", cts.Token);

            Assert.False(result.Success);
            Assert.Contains("cancel", result.Digest, StringComparison.OrdinalIgnoreCase);
        }

        // ============================================================================
        // 测试用的辅助 fake
        // ============================================================================
        // BlockingFakeChatClient:GetResponseAsync 永远阻塞,直到 ct 取消
        //   用来测"子 agent 跑飞" + 超时机制
        private sealed class BlockingFakeChatClient : IChatClient
        {
            public bool BlockUntilCancelled { get; set; }
            public ChatClientMetadata Metadata => new(typeof(BlockingFakeChatClient).FullName!, null, null);
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                if (BlockUntilCancelled)
                {
                    return Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ =>
                        (ChatResponse)new ChatResponse(new ChatMessage(ChatRole.Assistant, "")), TaskScheduler.Default);
                }
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null,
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

        // ThrowingFakeChatClient:GetResponseAsync 直接抛
        private sealed class ThrowingFakeChatClient : IChatClient
        {
            public Exception? ExceptionToThrow { get; set; }
            public ChatClientMetadata Metadata => new(typeof(ThrowingFakeChatClient).FullName!, null, null);
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                if (ExceptionToThrow is not null) throw ExceptionToThrow;
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
            }

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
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
