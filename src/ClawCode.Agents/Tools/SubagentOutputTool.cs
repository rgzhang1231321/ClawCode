using ClawCode.Agents.Subagent;
using ClawCode.Core.Subagent;
using Microsoft.Extensions.AI;
using System;
using System.ComponentModel;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// SubagentOutput 工具 -- 按 task id + fromOffset 拉后台 subagent 的 buffer 输出(对标 Claude Code TaskOutput)。
    /// </summary>
    /// <remarks>
    /// 返回格式:
    ///   [Output: id=sub-XXXXXX, offset=N, returned=M, complete=true|false, truncated=true|false]
    ///
    ///   &lt;buffer 子串 from fromOffset&gt;
    ///
    /// 字段语义:
    ///   - offset: 调用方传的 fromOffset(原样回显,LLM 用来对账)
    ///   - returned: 本次实际返回的字符数(0 = 已读完或还没数据)
    ///   - complete: subagent 是否已终态(completed/failed/cancelled/timed_out)
    ///     - true = 不会再有新数据,LLM 可放心使用当前 buffer 内容
    ///     - false = 仍在跑,LLM 应继续轮询(下次传 fromOffset = offset + returned)
    ///   - truncated: buffer 超 1 MB cap,Overflowed=true 时返 true(告知 LLM "你看到的是部分输出,完整版被截断")
    ///
    /// 边界:
    ///   - 空 taskId -> [Error] SubagentOutput requires a non-empty 'taskId'
    ///   - 未知 id -> [Error] Unknown task id: sub-XXXXXX
    ///   - fromOffset &gt; CharCount -> [Error] fromOffset N exceeds buffer length M
    ///   - fromOffset &lt; 0 -> clamp 到 0(LLM 偶尔会传 -1 表示"从头",宽容点)
    ///
    /// 竞态保护(Phase 5 最高风险):
    ///   - 读 buffer 在 lock(entry.Lock) 内做,跟 Task.Run continuation 的 Append 互斥
    ///   - ToString() 在 lock 内调(StringBuilder.ToString 是 O(n) 复制,不会撕裂)
    ///   - 子串切在 lock 外做(已经拿了 immutable string),不影响锁占用时间
    /// </remarks>
    public sealed class SubagentOutputTool
    {
        private readonly SubagentTaskRegistry _registry;

        public SubagentOutputTool(SubagentTaskRegistry registry)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        public static AIFunction Create(SubagentTaskRegistry registry)
        {
            return AIFunctionFactory.Create(
                new SubagentOutputTool(registry).RunOutputAsync,
                name: "SubagentOutput",
                description: "Poll the output buffer of a background subagent task launched by SubagentLaunch. " +
                    "Returns output starting at fromOffset, plus complete=true when the task has finished. " +
                    "Poll with incremented fromOffset until complete=true. " +
                    "If truncated=true, the buffer exceeded 1 MB and was capped (partial output only).");
        }

        [Description("Read the output buffer of a background subagent task. " +
            "Returns a chunk of output starting at fromOffset; poll with offset += returned until complete=true.")]
        public Task<string> RunOutputAsync(
            [Description("Task id returned by SubagentLaunch (e.g. 'sub-7a3f9k')")]
            string taskId,
            [Description("Character offset to read from (default 0). Pass offset += returned from previous call to paginate. " +
                "Negative values are clamped to 0.")]
            int fromOffset = 0,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                return Task.FromResult("[Error] SubagentOutput requires a non-empty 'taskId' argument.");

            if (!_registry.TryGet(taskId, out var entry) || entry is null)
                return Task.FromResult($"[Error] Unknown task id: {taskId}");

            // Clamp fromOffset -- LLM 偶尔传 -1,宽容处理
            if (fromOffset < 0) fromOffset = 0;

            // 在 lock 内拿 buffer snapshot + 状态 -- 防 Task.Run continuation 同时 Append 撕裂
            string bufferText;
            int charCount;
            bool overflowed;
            bool isComplete;
            lock (entry.Lock)
            {
                // StringBuilder.ToString 是 O(n) 拷贝,在 lock 内调保证拿到的是一致的 buffer
                //   注:超 1 MB 时 ToString 也只算几 ms,锁占用时间可接受
                bufferText = entry.Buffer.ToString();
                charCount = entry.CharCount;
                overflowed = entry.Overflowed;
                isComplete = IsTerminalStatus(entry.Status);
            }

            // fromOffset 越界检查(在 lock 外做,用拿到的 snapshot)
            if (fromOffset > charCount)
            {
                return Task.FromResult(
                    $"[Error] fromOffset {fromOffset} exceeds buffer length {charCount}. " +
                    $"Use fromOffset={charCount} to read any new output, or fromOffset=0 to restart.");
            }

            // 子串 + returned 字数
            int available = charCount - fromOffset;
            // returned 不能超 available(防 substring 越界)
            string chunk = available > 0 ? bufferText.Substring(fromOffset, available) : string.Empty;

            return Task.FromResult(
                $"[Output: id={taskId}, offset={fromOffset}, returned={available}, " +
                $"complete={isComplete.ToString().ToLowerInvariant()}, truncated={overflowed.ToString().ToLowerInvariant()}]\n\n" +
                chunk);
        }

        /// <summary>判断 status 是否终态(pending / running 不是,其他都是)。</summary>
        private static bool IsTerminalStatus(string status) =>
            status == SubagentTaskStatus.Completed
            || status == SubagentTaskStatus.Failed
            || status == SubagentTaskStatus.Cancelled
            || status == SubagentTaskStatus.TimedOut;
    }
}
