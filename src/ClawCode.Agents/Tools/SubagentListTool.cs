using ClawCode.Agents.Subagent;
using ClawCode.Core.Subagent;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// SubagentList 工具 -- 列出所有后台 subagent 任务(对标 Claude Code TaskList)。
    /// </summary>
    /// <remarks>
    /// 返回格式:
    ///   [Tasks: total=N, running=R, completed=C, failed=F, cancelled=X, timed_out=T]
    ///
    ///   sub-XXXXXX [status] desc-truncated-60-chars (elapsed=Xms, iter=N)
    ///   sub-YYYYYY [status] ...
    ///   ...
    ///
    /// 排序:running/pending 优先,然后按 CreatedAt 升序(跟 registry.List() 一致)。
    /// description 截断到 60 字符(防超长描述撑爆 LLM context)。
    /// </remarks>
    public sealed class SubagentListTool
    {
        private readonly SubagentTaskRegistry _registry;

        public SubagentListTool(SubagentTaskRegistry registry)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        public static AIFunction Create(SubagentTaskRegistry registry)
        {
            return AIFunctionFactory.Create(
                new SubagentListTool(registry).RunListAsync,
                name: "SubagentList",
                description: "List all background subagent tasks. " +
                    "Use this to see what's running or has finished, before polling SubagentOutput or calling SubagentStop. " +
                    "Returns running/pending tasks first, then completed/failed/etc by creation time.");
        }

        [Description("List all background subagent tasks with status and metadata.")]
        public Task<string> RunListAsync(CancellationToken cancellationToken = default)
        {
            var tasks = _registry.List();
            if (tasks.Count == 0)
            {
                return Task.FromResult("[Tasks: total=0]\nNo background subagent tasks. Use SubagentLaunch to start one.");
            }

            var counts = new Dictionary<string, int>();
            foreach (var t in tasks)
            {
                counts[t.Status] = counts.TryGetValue(t.Status, out var c) ? c + 1 : 1;
            }

            var sb = new StringBuilder();
            sb.Append("[Tasks: total=").Append(tasks.Count);
            AppendCount(sb, counts, SubagentTaskStatus.Running, "running");
            AppendCount(sb, counts, SubagentTaskStatus.Pending, "pending");
            AppendCount(sb, counts, SubagentTaskStatus.Completed, "completed");
            AppendCount(sb, counts, SubagentTaskStatus.Failed, "failed");
            AppendCount(sb, counts, SubagentTaskStatus.Cancelled, "cancelled");
            AppendCount(sb, counts, SubagentTaskStatus.TimedOut, "timed_out");
            sb.Append("]\n");

            foreach (var t in tasks)
            {
                var desc = t.Description.Length > 60 ? t.Description[..60] + "..." : t.Description;
                sb.Append($"\n{t.TaskId} [{t.Status}] {desc} (elapsed={t.ElapsedMs ?? 0}ms, iter={t.Iterations}");
                if (t.Overflowed) sb.Append(", truncated");
                sb.Append(')');
            }

            return Task.FromResult(sb.ToString());
        }

        private static void AppendCount(StringBuilder sb, Dictionary<string, int> counts, string key, string label)
        {
            if (counts.TryGetValue(key, out var c) && c > 0)
            {
                sb.Append($", {label}={c}");
            }
        }
    }
}
