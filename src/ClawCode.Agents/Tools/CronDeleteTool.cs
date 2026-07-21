using System.ComponentModel;
using ClawCode.Agents.Scheduling;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Tools;

/// <summary>
/// 删除已注册的 cron 任务。同步触发持久化更新。
/// </summary>
public sealed class CronDeleteTool
{
    private readonly SchedulingRegistry _registry;

    private CronDeleteTool(SchedulingRegistry registry)
    {
        _registry = registry;
    }

    public static AIFunction Create(SchedulingRegistry registry)
    {
        return AIFunctionFactory.Create(
            new CronDeleteTool(registry).CronDeleteAsync,
            name: "CronDelete",
            description: "Remove a scheduled cron job by id. " +
                "Returns the deletion status. The job is immediately removed from the registry and (if PersistJobs is true) from the persistence file.");
    }

    [Description("Delete a scheduled cron job by its id. Returns status.")]
    public Task<string> CronDeleteAsync(
        [Description("Cron job id returned by CronCreate (e.g. 'cron-7a3f9k').")]
        string id,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult("[Error] CronDelete cancelled");

        if (string.IsNullOrWhiteSpace(id))
            return Task.FromResult("[Error] id is required");

        if (!_registry.TryRemoveCron(id, out var error))
            return Task.FromResult($"[Error] {error}");

        return Task.FromResult($"[Deleted: id={id}, status=removed]");
    }
}