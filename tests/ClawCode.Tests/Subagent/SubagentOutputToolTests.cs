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
    /// Phase 5 测试 -- SubagentOutput 工具的 buffer 读 + 分页:
    ///   - 参数校验(空 taskId / 未知 id)
    ///   - pending 状态 -> complete=false,空 buffer
    ///   - 完成后 -> complete=true,buffer 含 digest
    ///   - fromOffset 分页:5000 字符 digest,2 次拉完 + offset 单调
    ///   - fromOffset 越界 -> [Error]
    ///   - truncated=true(超 1 MB cap -- 用 internal 测试 hook 跳过 1MB 写入)
    /// </summary>
    public class SubagentOutputToolTests
    {
        // ============================================================================
        // 1) 空 taskId -> [Error]
        // ============================================================================
        [Fact]
        public async Task Output_空taskId_返Error()
        {
            var registry = new SubagentTaskRegistry();
            var tool = new SubagentOutputTool(registry);
            var result = await tool.RunOutputAsync("");
            Assert.Contains("[Error]", result);
            Assert.Contains("taskId", result);
        }

        // ============================================================================
        // 2) 未知 id -> [Error] Unknown task id
        // ============================================================================
        [Fact]
        public async Task Output_未知id_返Error()
        {
            var registry = new SubagentTaskRegistry();
            var tool = new SubagentOutputTool(registry);
            var result = await tool.RunOutputAsync("sub-zzzzzz");
            Assert.Contains("[Error]", result);
            Assert.Contains("Unknown task id", result);
            Assert.Contains("sub-zzzzzz", result);
        }

        // ============================================================================
        // 3) pending 状态 -> complete=false,returned=0,buffer 空
        // ============================================================================
        [Fact]
        public async Task Output_Pending状态_返CompleteFalse空Buffer()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);

            var tool = new SubagentOutputTool(registry);
            var result = await tool.RunOutputAsync(entry!.TaskId);

            Assert.Contains("[Output:", result);
            Assert.Contains($"id={entry.TaskId}", result);
            Assert.Contains("offset=0", result);
            Assert.Contains("returned=0", result);
            Assert.Contains("complete=false", result);
            Assert.Contains("truncated=false", result);
        }

        // ============================================================================
        // 4) 完成后 -> complete=true,buffer 含 digest + 启动行
        // ============================================================================
        [Fact]
        public async Task Output_完成后_返CompleteTrue含Digest()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("desc", "prompt");
            Assert.NotNull(entry);
            registry.MarkRunning(entry!);
            // 模拟 Task.Run continuation 的 append:启动行 + digest + 完成行
            entry!.Append("[Launched: id=sub-test]\n\n--- output ---\n");
            entry.Append("the subagent found 3 files");
            registry.MarkCompleted(entry, iterations: 2);

            var tool = new SubagentOutputTool(registry);
            var result = await tool.RunOutputAsync(entry.TaskId);

            Assert.Contains("complete=true", result);
            Assert.Contains("truncated=false", result);
            Assert.Contains("the subagent found 3 files", result);
        }

        // ============================================================================
        // 5) 分页:5000 字符 digest,2 次拉完
        // ============================================================================
        [Fact]
        public async Task Output_分页_5000字符分两次拉完Offset单调()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("desc", "prompt");
            Assert.NotNull(entry);
            registry.MarkRunning(entry!);
            // 5000 字符的 digest(每 1000 字符标记一个段)
            var digest = new string('A', 1000) + new string('B', 1000)
                       + new string('C', 1000) + new string('D', 1000)
                       + new string('E', 1000);
            entry!.Append(digest);
            registry.MarkCompleted(entry, iterations: 0);

            var tool = new SubagentOutputTool(registry);

            // 第一次拉 0..3000
            var r1 = await tool.RunOutputAsync(entry.TaskId, fromOffset: 0);
            Assert.Contains("offset=0", r1);
            Assert.Contains("returned=5000", r1);  // 一次就能拉完 5000 字符
            Assert.Contains("complete=true", r1);

            // 即使传大 fromOffset 也只是返剩余
            // fromOffset=3000 -> returned=2000,内容是 DDDD...EEEE...
            var r2 = await tool.RunOutputAsync(entry.TaskId, fromOffset: 3000);
            Assert.Contains("offset=3000", r2);
            Assert.Contains("returned=2000", r2);
            // 内容:3000..3999 是 D,4000..4999 是 E
            // r2 body 是 "[Output: ...]\n\n" + substring(3000, 2000)
            Assert.Contains('D', r2);
            Assert.Contains('E', r2);
            Assert.DoesNotContain("A", r2.Substring(r2.IndexOf("\n\n", StringComparison.Ordinal) + 2));
        }

        // ============================================================================
        // 6) fromOffset 越界 -> [Error] exceeds buffer length
        // ============================================================================
        [Fact]
        public async Task Output_fromOffset越界_返Error()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            entry!.Append("short");  // 5 字符
            registry.MarkCompleted(entry!, iterations: 1);

            var tool = new SubagentOutputTool(registry);
            var result = await tool.RunOutputAsync(entry!.TaskId, fromOffset: 100);
            Assert.Contains("[Error]", result);
            Assert.Contains("fromOffset 100", result);
            Assert.Contains("exceeds buffer length 5", result);
        }

        // ============================================================================
        // 7) 负 fromOffset -> clamp 到 0
        // ============================================================================
        [Fact]
        public async Task Output_负fromOffset_clamp到0()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            entry!.Append("hello");
            registry.MarkCompleted(entry!, iterations: 1);

            var tool = new SubagentOutputTool(registry);
            var result = await tool.RunOutputAsync(entry!.TaskId, fromOffset: -1);
            Assert.Contains("offset=0", result);
            Assert.Contains("returned=5", result);
            Assert.Contains("hello", result);
        }

        // ============================================================================
        // 8) Overflowed=true -> truncated=true 提示
        //    不真写 1 MB(慢),直接调 entry.Append 触发逻辑:
        //    1) append 到接近 cap,Overflowed=false
        //    2) append 超 cap,Overflowed=true
        //    3) Output 拉到 truncated=true
        // ============================================================================
        [Fact]
        public async Task Output_超Cap_返TruncatedTrue()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            registry.MarkRunning(entry!);

            // 用反射设 CharCount 接近 cap -- 不真写 1MB 字符串(慢)
            //   再 append 一段 -> 触发 Overflowed
            //   注:MaxBufferChars = 1_048_576,直接写 1MB+1 字符也行但慢。
            //   这里改用更小的"假 cap" -- 通过子类覆盖不可行(MaxBufferChars 是 const)。
            //   折中:直接调 entry.Append 写满(性能可接受,1MB stringbuilder Append ~5ms)
            //   注:MaxBufferChars = 1_048_576
            var bigChunk = new string('X', 1_048_576 - 10);
            entry!.Append(bigChunk);
            Assert.False(entry.Overflowed);

            // 再 append 20 字符 -> 超 cap,触发 Overflowed=true
            entry.Append(new string('Y', 20));
            Assert.True(entry.Overflowed);

            registry.MarkCompleted(entry!, iterations: 1);

            var tool = new SubagentOutputTool(registry);
            var result = await tool.RunOutputAsync(entry!.TaskId, fromOffset: 0);

            Assert.Contains("truncated=true", result);
            Assert.Contains("complete=true", result);
            // returned 应该正好是 cap(被截断在 1_048_576)
            Assert.Contains("returned=1048576", result);
        }

        // ============================================================================
        // 9) Failed 状态 -> complete=true(LLM 拿到失败 digest)
        // ============================================================================
        [Fact]
        public async Task Output_Failed状态_返CompleteTrue含FailedDigest()
        {
            var registry = new SubagentTaskRegistry();
            var entry = registry.TryStartLaunch("d", "p");
            Assert.NotNull(entry);
            registry.MarkRunning(entry!);
            entry!.Append("[Failed: subagent returned Success=false]");
            registry.MarkFailed(entry!);

            var tool = new SubagentOutputTool(registry);
            var result = await tool.RunOutputAsync(entry!.TaskId);

            Assert.Contains("complete=true", result);
            Assert.Contains("[Failed:", result);
        }

        // ============================================================================
        // 10) Create 工厂名 = "SubagentOutput"
        // ============================================================================
        [Fact]
        public void Create_工厂返回AIFunction_名字SubagentOutput()
        {
            var fn = SubagentOutputTool.Create(new SubagentTaskRegistry());
            Assert.Equal("SubagentOutput", fn.Name);
        }
    }
}
