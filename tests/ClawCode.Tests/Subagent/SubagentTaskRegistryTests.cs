using ClawCode.Agents.Subagent;
using ClawCode.Core.Subagent;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace ClawCode.Tests.Subagent
{
    /// <summary>
    /// Phase 2 测试 -- 验证 <see cref="SubagentTaskRegistry"/> 的核心 lifecycle:
    ///   - 并发上限:第 N+1 个 Launch 被拒(null)
    ///   - 状态机:MarkRunning/MarkCompleted/MarkFailed 切换
    ///   - List / Snapshot 返回只读 <see cref="SubagentTaskInfo"/>
    ///   - 完成后驻留(eviction 强制 LLM 手动 Stop)
    /// </summary>
    public class SubagentTaskRegistryTests
    {
        // ============================================================================
        // 1) MaxConcurrent 上限 -- 10 个成功后,第 11 个返 null
        // ============================================================================
        [Fact]
        public void TryStartLaunch_超额_返null且不注册entry()
        {
            var registry = new SubagentTaskRegistry();
            for (int i = 0; i < SubagentTaskRegistry.MaxConcurrent; i++)
            {
                Assert.NotNull(registry.TryStartLaunch($"desc-{i}", "prompt"));
            }
            // 第 11 个 -- reject
            var overflow = registry.TryStartLaunch("overflow", "prompt");
            Assert.Null(overflow);
        }

        // ============================================================================
        // 2) MarkRunning 翻状态到 running + 填 StartedAt
        // ============================================================================
        [Fact]
        public void MarkRunning_翻状态到Running()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            Assert.Equal(SubagentTaskStatus.Pending, entry!.Status);

            registry.MarkRunning(entry);
            Assert.Equal(SubagentTaskStatus.Running, entry.Status);
            Assert.NotNull(entry.StartedAt);
        }

        // ============================================================================
        // 3) MarkCompleted 翻 Completed + 计 -1(并发槽可用)
        // ============================================================================
        [Fact]
        public void MarkCompleted_翻Completed下次Launch有槽()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            registry.MarkRunning(entry);
            registry.MarkCompleted(entry, iterations: 3);

            Assert.Equal(SubagentTaskStatus.Completed, entry!.Status);
            Assert.NotNull(entry.CompletedAt);
            Assert.Equal(3, entry.Iterations);

            // 下一次 Launch 应该成功(槽释放)
            var next = registry.TryStartLaunch("next", "p");
            Assert.NotNull(next);
        }

        // ============================================================================
        // 4) MarkFailed 翻 Failed
        // ============================================================================
        [Fact]
        public void MarkFailed_翻Failed()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            registry.MarkRunning(entry);
            registry.MarkFailed(entry);
            Assert.Equal(SubagentTaskStatus.Failed, entry!.Status);
        }

        // ============================================================================
        // 5) MarkTimedOut 翻 TimedOut
        // ============================================================================
        [Fact]
        public void MarkTimedOut_翻TimedOut()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            registry.MarkRunning(entry);
            registry.MarkTimedOut(entry);
            Assert.Equal(SubagentTaskStatus.TimedOut, entry!.Status);
        }

        // ============================================================================
        // 6) List -- running 优先,Completed 后置,CreatedAt asc
        // ============================================================================
        [Fact]
        public async Task List_Running优先Completed后置CreatedAt升序()
        {
            var registry = new SubagentTaskRegistry();
            var e1 = registry.TryStartLaunch("a", "p");
            await Task.Delay(1);
            var e2 = registry.TryStartLaunch("b", "p");
            await Task.Delay(1);
            var e3 = registry.TryStartLaunch("c", "p");

            registry.MarkRunning(e2!);
            registry.MarkRunning(e2);
            registry.MarkCompleted(e2, iterations: 1);

            registry.MarkRunning(e3!);
            registry.MarkCompleted(e3, iterations: 2);

            // e1: pending; e2: completed; e3: completed
            var list = registry.List();
            Assert.Equal(3, list.Count);
            // e1 是 pending,running/pending 优先
            Assert.Equal("a", list[0].Description);
            // e2, e3 都是 completed,按 CreatedAt asc
            Assert.Equal("b", list[1].Description);
            Assert.Equal("c", list[2].Description);
        }

        // ============================================================================
        // 7) Snapshot 锁内拍 -- Status 已是终态时再 MarkXxx 不覆盖
        // ============================================================================
        [Fact]
        public void MarkCompleted_终态后Mark其他_不覆盖()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            registry.MarkRunning(entry);
            registry.MarkCompleted(entry, iterations: 3);

            // 试图再次 MarkFailed -- 应该不覆盖 Completed
            registry.MarkFailed(entry!);
            Assert.Equal(SubagentTaskStatus.Completed, entry!.Status);
        }

        // ============================================================================
        // 8) TaskId 生成格式 -- "sub-" + 6 字符 base36
        // ============================================================================
        [Fact]
        public void TryStartLaunch_TaskId格式为sub前缀6字符base36()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            Assert.Equal(10, entry!.TaskId.Length);  // "sub-" (4) + 6 chars
            Assert.StartsWith("sub-", entry.TaskId);
            // base36 charset check
            foreach (var c in entry.TaskId[4..])
            {
                Assert.True(char.IsLetterOrDigit(c), $"unexpected char '{c}' in task id '{entry.TaskId}'");
            }
        }

        // ============================================================================
        // 9) DisposeAllAsync 取消所有 running + 清空 entries
        // ============================================================================
        [Fact]
        public async Task DisposeAllAsync_清空Entries()
        {
            var registry = new SubagentTaskRegistry();
            registry.TryStartLaunch("a", "p");
            registry.TryStartLaunch("b", "p");

            await registry.DisposeAllAsync();

            Assert.Empty(registry.List());
        }
    }
}
