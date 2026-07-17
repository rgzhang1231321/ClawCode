using ClawCode.Agents.Subagent;
using ClawCode.Core.Subagent;
using Microsoft.Extensions.AI;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// SubagentStatus 工具 -- 按 task id 查后台 subagent 的状态(对标 Claude Code TaskGet)。
    /// </summary>
    /// <remarks>
    /// 返回格式:
    ///   [Status: id=sub-XXXXXX, status=running, elapsed=Xms, iter=N, overflowed=true|false]
    ///   Description: <description truncate 60 chars>
    ///   CreatedAt: <ISO8601>, StartedAt: <ISO8601?>, CompletedAt: <ISO8601?>
    ///
    /// 未找到 -> [Error] Unknown task id: sub-XXXXXX
    /// </remarks>
    public sealed class SubagentStatusTool
    {
        private readonly SubagentTaskRegistry _registry;

        public SubagentStatusTool(SubagentTaskRegistry registry)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        public static AIFunction Create(SubagentTaskRegistry registry)
        {
            return AIFunctionFactory.Create(
                new SubagentStatusTool(registry).RunStatusAsync,
                name: "SubagentStatus",
                description: "Get the current status of a background subagent task by id. " +
                    "Returns status (pending/running/completed/failed/cancelled/timed_out), elapsed time, iteration count, and timestamps. " +
                    "Use this to check if a task launched by SubagentLaunch has finished before polling SubagentOutput.");
        }

        [Description("Query the status of a background subagent task by id.")]
        public Task<string> RunStatusAsync(
            [Description("Task id returned by SubagentLaunch (e.g. 'sub-7a3f9k')")]
            string taskId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                return Task.FromResult("[Error] SubagentStatus requires a non-empty 'taskId' argument.");

            if (!_registry.TryGet(taskId, out var entry) || entry is null)
                return Task.FromResult($"[Error] Unknown task id: {taskId}");

            var info = _registry.Snapshot(entry);
            var desc = info.Description.Length > 60 ? info.Description[..60] + "..." : info.Description;
            return Task.FromResult(
                $"[Status: id={info.TaskId}, status={info.Status}, elapsed={info.ElapsedMs ?? 0}ms, " +
                $"iter={info.Iterations}, overflowed={info.Overflowed.ToString().ToLowerInvariant()}]\n" +
                $"Description: {desc}\n" +
                $"CreatedAt: {info.CreatedAt:O}\n" +
                $"StartedAt: {(info.StartedAt is null ? "(not started)" : ((DateTimeOffset)info.StartedAt).ToString("O"))}\n" +
                $"CompletedAt: {(info.CompletedAt is null ? "(not completed)" : ((DateTimeOffset)info.CompletedAt).ToString("O"))}");
        }
    }
}
