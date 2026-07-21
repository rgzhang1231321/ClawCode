using System.ComponentModel;
using System.Text;
using ClawCode.Agents.Scheduling;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Tools;

/// <summary>
/// 列出已注册的 cron 任务。支持 filter 参数过滤。
/// </summary>
public sealed class CronListTool
{
    private readonly SchedulingRegistry _registry;

    private CronListTool(SchedulingRegistry registry)
    {
        _registry = registry;
    }

    public static AIFunction Create(SchedulingRegistry registry)
    {
        return AIFunctionFactory.Create(
            new CronListTool(registry).CronListAsync,
            name: "CronList",
            description: "List all scheduled cron jobs. " +
                "Filter 'active' (default) shows scheduled jobs with future fire time; 'all' includes disabled and expired. " +
                "Sorted by next fire time ascending.");
    }

    [Description("List scheduled cron jobs. Default filter 'active' shows only scheduled jobs.")]
    public Task<string> CronListAsync(
        [Description("Filter: 'active' (default, only scheduled) or 'all' (include disabled/expired).")]
        string filter = "active",
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult("[Error] CronList cancelled");

        var normalizedFilter = filter?.Trim().ToLowerInvariant() switch
        {
            null or "" or "active" => "active",
            "all" => "all",
            _ => filter.Trim().ToLowerInvariant()  // pass through, registry treats unknown as "all"
        };

        var jobs = _registry.ListCrons(normalizedFilter);
        var sb = new StringBuilder();
        sb.Append($"[Crons: total={jobs.Count}, filter={normalizedFilter}");

        if (normalizedFilter == "active")
        {
            var scheduled = jobs.Count(j => j.Status == CronJobStatus.Scheduled);
            var expired = jobs.Count(j => j.Status == CronJobStatus.Expired);
            if (expired > 0) sb.Append($", expired={expired}");
            if (scheduled > 0) sb.Append($", scheduled={scheduled}");
        }
        sb.Append("]\n");

        if (jobs.Count == 0)
        {
            sb.Append("(no cron jobs)");
            return Task.FromResult(sb.ToString());
        }

        foreach (var j in jobs)
        {
            var desc = j.Description.Length > 60 ? j.Description[..60] + "..." : j.Description;
            sb.Append($"\n{j.Id} [{j.Status}] {desc}");
            sb.Append($" (cron={j.Cron}, next={j.NextFireAt:O}");
            if (j.LastFiredAt.HasValue) sb.Append($", last={j.LastFiredAt:O}");
            sb.Append($", fires={j.FireCount}, oneShot={j.OneShot}");
            if (!string.IsNullOrEmpty(j.Timezone)) sb.Append($", tz={j.Timezone}");
            sb.Append(')');
        }

        return Task.FromResult(sb.ToString());
    }
}