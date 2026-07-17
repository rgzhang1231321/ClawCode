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
    /// Phase 4 测试 -- SubagentLaunch + SubagentStatus 工具的基础 lifecycle:
    ///   - Launch 立即返 task id + 不会因 subagent 跑得慢而阻塞
    ///   - 参数校验(description/prompt 空 / 超 MaxConcurrent)
    ///   - Status 工具按 id 查 + 未找到返 [Error]
    ///   - timeout clamp
    /// 用真实 SubagentFactory + FakeChatClient / BlockingFakeChatClient,不连真 LLM。
    /// </summary>
    public class SubagentLaunchToolTests
    {
        // ============================================================================
        // 1) Launch 空 description -> [Error],不进 registry
        // ============================================================================
        [Fact]
        public async Task Launch_空description_返Error不进Registry()
        {
            var registry = NewRegistry();
            var factory = new SubagentFactory(new FakeChatClient());
            var tool = new SubagentLaunchTool(factory, registry);
            var result = await tool.RunLaunchAsync("", "prompt");
            Assert.Contains("[Error]", result);
            Assert.Contains("description", result);
            Assert.Empty(registry.List());
        }

        // ============================================================================
        // 2) Launch 空 prompt -> [Error]
        // ============================================================================
        [Fact]
        public async Task Launch_空prompt_返Error()
        {
            var registry = NewRegistry();
            var factory = new SubagentFactory(new FakeChatClient());
            var tool = new SubagentLaunchTool(factory, registry);
            var result = await tool.RunLaunchAsync("desc", "");
            Assert.Contains("[Error]", result);
            Assert.Contains("prompt", result);
            Assert.Empty(registry.List());
        }

        // ============================================================================
        // 3) Launch 立即返回 + 完成后 Status=completed(不阻塞等 subagent)
        // ============================================================================
        [Fact]
        public async Task Launch_正常调用_立即返回并注册Running()
        {
            var registry = NewRegistry();
            // FakeChatClient 立即返 digest 文本,无工具调用 -> Iterations=0
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "hello world"))
            };
            var factory = new SubagentFactory(chat);
            var tool = new SubagentLaunchTool(factory, registry);

            var launched = await tool.RunLaunchAsync("desc", "prompt");

            // 立即返 task id 字符串
            Assert.Contains("[Launched: id=sub-", launched);
            Assert.Contains("status=running", launched);

            // registry 已注册 -- taskId 从 launched 字符串里抽
            var taskId = ExtractTaskId(launched);
            Assert.True(registry.TryGet(taskId, out _));

            // 给 Task.Run + 子 agent 一点时间完成(FakeChatClient 是即返,200ms 远超实际耗时)
            await Task.Delay(500);
            Assert.True(registry.TryGet(taskId, out var entry2));
            Assert.Equal(SubagentTaskStatus.Completed, entry2!.Status);
        }

        // ============================================================================
        // 4) 超 MaxConcurrent -> [Error]
        //    用 BlockingFakeChatClient 让前 10 个子 agent 永远不返回,占住槽
        // ============================================================================
        [Fact]
        public async Task Launch_超额_返Error()
        {
            var registry = NewRegistry();
            // BlockUntilCancelled=true -> RunAsync 永远卡住(直到 cts 取消,5min 默认 timeout 内不会触发)
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true };
            var factory = new SubagentFactory(chat);
            var tool = new SubagentLaunchTool(factory, registry);

            // 灌满 10 个槽 -- 每个 TryStartLaunch 同步 ++_activeCount,不等 Task.Run
            for (int i = 0; i < SubagentTaskRegistry.MaxConcurrent; i++)
            {
                await tool.RunLaunchAsync($"d{i}", "p");
            }
            // 第 11 个 -- reject
            var overflow = await tool.RunLaunchAsync("overflow", "p");
            Assert.Contains("[Error]", overflow);
            Assert.Contains("10", overflow);
            Assert.Contains("already running", overflow);
        }

        // ============================================================================
        // 5) timeout clamp -- 0 被钳到 10,3600+ 被钳到 3600
        // ============================================================================
        [Fact]
        public async Task Launch_timeoutClamp_低于10钳到10高于3600钳到3600()
        {
            var registry = NewRegistry();
            // 用 BlockingFakeChatClient 防止子 agent 真完成影响后续断言
            var factory = new SubagentFactory(new BlockingFakeChatClient { BlockUntilCancelled = true });
            var tool = new SubagentLaunchTool(factory, registry);

            // 小于 10 -> 10
            var l1 = await tool.RunLaunchAsync("d", "p", timeoutSeconds: 0);
            Assert.Contains("timeout=10s", l1);

            // 大于 3600 -> 3600
            var l2 = await tool.RunLaunchAsync("d", "p", timeoutSeconds: 99999);
            Assert.Contains("timeout=3600s", l2);
        }

        // ============================================================================
        // 6) Create 工厂名 = "SubagentLaunch"
        // ============================================================================
        [Fact]
        public void Create_工厂返回AIFunction_名字SubagentLaunch()
        {
            var fn = SubagentLaunchTool.Create(new SubagentFactory(new FakeChatClient()), NewRegistry());
            Assert.Equal("SubagentLaunch", fn.Name);
        }

        // ============================================================================
        // 7) SubagentStatus 空 taskId -> [Error]
        // ============================================================================
        [Fact]
        public async Task Status_空taskId_返Error()
        {
            var tool = new SubagentStatusTool(NewRegistry());
            var result = await tool.RunStatusAsync("");
            Assert.Contains("[Error]", result);
            Assert.Contains("taskId", result);
        }

        // ============================================================================
        // 8) SubagentStatus 未知 id -> [Error] Unknown task id
        // ============================================================================
        [Fact]
        public async Task Status_未知id_返Error()
        {
            var tool = new SubagentStatusTool(NewRegistry());
            var result = await tool.RunStatusAsync("sub-zzzzzz");
            Assert.Contains("[Error]", result);
            Assert.Contains("Unknown task id", result);
            Assert.Contains("sub-zzzzzz", result);
        }

        // ============================================================================
        // 9) SubagentStatus 已知 id -> 返回 status 字符串
        // ============================================================================
        [Fact]
        public async Task Status_已知id_返回Status行()
        {
            var registry = NewRegistry();
            var entry = registry.TryStartLaunch("desc", "prompt");
            Assert.NotNull(entry);
            registry.MarkRunning(entry!);

            var tool = new SubagentStatusTool(registry);
            var result = await tool.RunStatusAsync(entry!.TaskId);

            Assert.Contains("[Status:", result);
            Assert.Contains($"id={entry.TaskId}", result);
            Assert.Contains("status=running", result);
            Assert.Contains("Description: desc", result);
        }

        // ============================================================================
        // helpers
        // ============================================================================
        private static SubagentTaskRegistry NewRegistry() => new();

        private static string ExtractTaskId(string launchMsg)
        {
            // "[Launched: id=sub-XXXXXX, status=running, ...]"
            var idx = launchMsg.IndexOf("id=sub-", StringComparison.Ordinal);
            var end = launchMsg.IndexOf(',', idx);
            return launchMsg.Substring(idx + 3, end - idx - 3);  // skip "id=" prefix
        }

        /// <summary>
        /// 永远阻塞的 IChatClient -- BlockUntilCancelled=true 时 GetResponseAsync / GetStreamingResponseAsync
        /// 都等 cancellationToken 取消才返回。用来模拟"长跑子 agent"占住并发槽。
        /// 跟 SubagentToolTests 里的同名类等价,放这里避免跨文件依赖 private 嵌套。
        /// </summary>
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
