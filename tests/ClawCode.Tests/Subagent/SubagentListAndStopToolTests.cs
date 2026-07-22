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
    /// Phase 6 测试 -- SubagentList + SubagentStop 工具:
    ///   - List 空 -> "No background subagent tasks"
    ///   - List 多个 -> 排序 + description 截断 + 计数
    ///   - List 工厂名
    ///   - Stop 空 taskId -> [Error]
    ///   - Stop 未知 id -> [Error] Unknown task id
    ///   - Stop 已完成 -> [Already done]
    ///   - Stop 运行中(用 BlockingFakeChatClient 模拟卡死)-> 200ms 后返 cancelling
    ///   - Stop 工厂名
    /// </summary>
    public class SubagentListAndStopToolTests
    {
        // ============================================================================
        // 1) List 空 registry
        // ============================================================================
        [Fact]
        public async Task List_空registry_返NoTasks()
        {
            var tool = new SubagentListTool(new SubagentTaskRegistry());
            var result = await tool.RunListAsync();
            Assert.Contains("[Tasks: total=0]", result);
            Assert.Contains("No background subagent tasks", result);
        }

        // ============================================================================
        // 2) List 多个 -> running 优先 + 计数
        // ============================================================================
        [Fact]
        public async Task List_多个_返Running优先计数正确()
        {
            var registry = new SubagentTaskRegistry();
            var e1 = registry.TryStartLaunch("task A", "p");
            var e2 = registry.TryStartLaunch("task B long description that should be truncated at sixty chars", "p");
            var e3 = registry.TryStartLaunch("task C", "p");
            Assert.NotNull(e1);
            Assert.NotNull(e2);
            Assert.NotNull(e3);

            registry.MarkRunning(e2!);
            registry.MarkCompleted(e3!, iterations: 5);

            var tool = new SubagentListTool(registry);
            var result = await tool.RunListAsync();

            Assert.Contains("total=3", result);
            Assert.Contains("running=1", result);     // e2
            Assert.Contains("pending=1", result);     // e1
            Assert.Contains("completed=1", result);   // e3

            // 排序:running/pending 同优先级按 CreatedAt asc,e1(pending,T1) 在 e2(running,T2) 前
            //   completed 后置 -- e3 排最后
            var idxE1 = result.IndexOf(e1!.TaskId, StringComparison.Ordinal);
            var idxE2 = result.IndexOf(e2!.TaskId, StringComparison.Ordinal);
            var idxE3 = result.IndexOf(e3!.TaskId, StringComparison.Ordinal);
            Assert.True(idxE1 < idxE2, "pending(T1) 应该按 CreatedAt 排在 running(T2) 前");
            Assert.True(idxE2 < idxE3, "running 应该排在 completed 前");

            // 长描述被截断
            Assert.Contains("...", result);
            Assert.DoesNotContain("truncated at sixty chars", result);
        }

        // ============================================================================
        // 3) List 工厂名
        // ============================================================================
        [Fact]
        public void Create_List工厂返回AIFunction_名字SubagentList()
        {
            var fn = SubagentListTool.Create(new SubagentTaskRegistry());
            Assert.Equal("SubagentList", fn.Name);
        }

        // ============================================================================
        // 4) Stop 空 taskId -> [Error]
        // ============================================================================
        [Fact]
        public async Task Stop_空taskId_返Error()
        {
            var tool = new SubagentStopTool(new SubagentTaskRegistry());
            var result = await tool.RunStopAsync("");
            Assert.Contains("[Error]", result);
            Assert.Contains("taskId", result);
        }

        // ============================================================================
        // 5) Stop 未知 id -> [Error] Unknown task id
        // ============================================================================
        [Fact]
        public async Task Stop_未知id_返Error()
        {
            var tool = new SubagentStopTool(new SubagentTaskRegistry());
            var result = await tool.RunStopAsync("sub-zzzzzz");
            Assert.Contains("[Error]", result);
            Assert.Contains("Unknown task id", result);
            Assert.Contains("sub-zzzzzz", result);
        }

        // ============================================================================
        // 6) Stop 已完成 -> [Already done]
        // ============================================================================
        [Fact]
        public async Task Stop_已完成_返AlreadyDone()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            registry.MarkRunning(entry!);
            registry.MarkCompleted(entry!, iterations: 2);

            var tool = new SubagentStopTool(registry);
            var result = await tool.RunStopAsync(entry!.TaskId);
            Assert.Contains("[Already done:", result);
            Assert.Contains("status=completed", result);
        }

        // ============================================================================
        // 7) Stop 运行中 + 用 BlockingFakeChatClient 让 task 卡死 -> 200ms 后返 cancelling
        //    先 Launch 一个真 subagent(FakeChatClient blocking),再 Stop 它
        //
        // Phase 13:BlockingFakeChatClient 改为"cancel 后仍 hold 住 stream"(模拟 task 真卡死),
        //   不再立即抛 OCE 让 MarkCancelled 跑完。这样 200ms grace 内 status 仍是 Running,
        //   Stop 工具返 cancelling,测试 deterministic 通过。
        //   原 50ms grace override 是另一层 flake 来源(慢 CI 上 cancel 没传到 -> 仍 Running
        //   但 50ms 太短 Cancelled 可能还没翻),改用默认 200ms + deterministic 卡死语义。
        // ============================================================================
        [Fact]
        public async Task Stop_卡死的子Agent_返Cancelling()
        {
            var registry = new SubagentTaskRegistry();
            var chat = new BlockingFakeChatClient { BlockUntilCancelled = true, HoldAfterCancel = true };
            var factory = new SubagentFactory(chat);
            var launchTool = new SubagentLaunchTool(factory, registry);

            // 派一个永远 blocking 的子 agent
            var launched = await launchTool.RunLaunchAsync("stuck task", "p");
            Assert.Contains("[Launched: id=sub-", launched);
            var taskId = ExtractTaskId(launched);
            Assert.True(registry.TryGet(taskId, out _));

            // 用默认 grace(200ms) -- 50ms override 是 flake 根因,Phase 13 已移除
            var stopTool = new SubagentStopTool(registry);
            var result = await stopTool.RunStopAsync(taskId);

            // task 卡死:cancel 触发后 stream 仍 hold(模拟真实卡死),200ms grace 内
            //   status 仍 Running,Stop 返 cancelling
            Assert.Contains("[Stop requested:", result);
            Assert.Contains("status=cancelling", result);
        }

        // ============================================================================
        // 8) Stop 工厂名
        // ============================================================================
        [Fact]
        public void Create_Stop工厂返回AIFunction_名字SubagentStop()
        {
            var fn = SubagentStopTool.Create(new SubagentTaskRegistry());
            Assert.Equal("SubagentStop", fn.Name);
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

        /// <summary>
        /// 永远阻塞的 IChatClient -- 跟 SubagentLaunchToolTests 里同名类等价,放这里避免跨文件依赖。
        /// </summary>
        private sealed class BlockingFakeChatClient : IChatClient
        {
            public bool BlockUntilCancelled { get; set; }
            /// <summary>
            /// Phase 13:测试稳定化钩子。true 时 cancel 触发后 stream 仍 hold 不抛 OCE,
            ///   模拟"task 真卡死"场景 -- SubagentHandle 不会 MarkCancelled,200ms grace
            ///   内 status 仍 Running,Stop 工具 deterministic 返 cancelling。
            ///   旧 50ms grace override 在并行 collector 下时序不可控,改用 HoldAfterCancel
            ///   + 默认 200ms grace 让测试稳定。
            /// </summary>
            public bool HoldAfterCancel { get; set; }
            public ChatClientMetadata Metadata => new(typeof(BlockingFakeChatClient).FullName!, null, null);
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                if (BlockUntilCancelled)
                {
                    if (HoldAfterCancel)
                    {
                        // 模拟真卡死:GetResponseAsync 故意不接 cancellationToken,
                        //   entry.Cts.Cancel 触发后此 task 仍 hold 不返。
                        //   SubagentHandle.RunAsync 走 _agent.RunAsync(非流式),
                        //   MAF 内部调 GetResponseAsync,所以这条路径是 MarkCancelled 真正的触发源 --
                        //   这里 hold 死了才能让 200ms grace 内 status 仍 Running,
                        //   SubagentStopTool deterministic 返 cancelling。
                        return Task.Delay(Timeout.Infinite).ContinueWith(_ =>
                            (ChatResponse)new ChatResponse(new ChatMessage(ChatRole.Assistant, "")), TaskScheduler.Default);
                    }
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
                    if (HoldAfterCancel)
                    {
                        // 模拟真卡死:stream 阻塞直到 test 进程退出,故意不响应 cancel
                        await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
                        yield break;
                    }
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
