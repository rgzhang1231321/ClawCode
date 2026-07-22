using System.ComponentModel;
using ClawCode.Agents.Scheduling;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Tools;

/// <summary>
/// 创建一个定时 cron 任务,在每个 fire 时间把 prompt 注入 agent。
/// </summary>
public sealed class CronCreateTool
{
    private readonly SchedulingRegistry _registry;
    private readonly SchedulingConfig? _config;
    private readonly ICommandPermissionPolicy? _permissions;

    private CronCreateTool(SchedulingRegistry registry, SchedulingConfig? config, ICommandPermissionPolicy? permissions)
    {
        _registry = registry;
        _config = config;
        _permissions = permissions;
    }

    public static AIFunction Create(
        SchedulingRegistry registry,
        SchedulingConfig? config = null,
        ICommandPermissionPolicy? permissions = null)
    {
        return AIFunctionFactory.Create(
            new CronCreateTool(registry, config, permissions).CronCreateAsync,
            name: "CronCreate",
            description: "Schedule a recurring task that injects a prompt into the agent at cron-specified times. " +
                "Supports 5-field cron (minute hour day-of-month month day-of-week) and 6-field cron " +
                "(second minute hour day-of-month month day-of-week, e.g. '*/15 * * * * *' for every 15 seconds). " +
                "Returns the job id, next fire time (UTC), and the registered cron expression. " +
                "Empty timezone uses SchedulingConfig.DefaultTimezone (default 'Asia/Shanghai', Beijing time). " +
                "The job persists across restarts if SchedulingConfig.PersistJobs is true. " +
                "Use CronList to inspect and CronDelete to remove. " +
                "Skill invocation: write the prompt as 'Load skill <name> then <what to do>' (e.g. 'Load skill git-commit then review staged changes and suggest a commit message'); " +
                "the agent will call LoadSkill itself and proceed with the skill's instructions.");
    }

    [Description("Create a scheduled cron job that injects the given prompt into the agent at each fire time. Returns job id and next fire time.")]
    public Task<string> CronCreateAsync(
        [Description("Standard 5-field cron expression, or 6-field for sub-minute granularity. Examples: '*/5 * * * *' (every 5 minutes), '0 9 * * 1-5' (weekdays at 9am), '*/15 * * * * *' (every 15 seconds).")]
        string cron,
        [Description("Short human-readable description for logging/UI/listing. Max 80 chars recommended.")]
        string description,
        [Description("Full prompt to inject into the agent when the job fires. The agent has its full toolset available at that time.")]
        string prompt,
        [Description("IANA timezone name for cron evaluation, e.g. 'Asia/Shanghai'. Empty = SchedulingConfig.DefaultTimezone (default 'Asia/Shanghai', Beijing time). Affects fire time calculation only; persisted in UTC.")]
        string timezone = "",
        [Description("If true, job deletes itself after firing once. Default false (recurring).")]
        bool oneShot = false,
        CancellationToken cancellationToken = default)
    {
        // 0) 已取消则短路
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult("[Error] CronCreate cancelled");

        // 1) 权限检查
        if (_permissions is not null)
        {
            var decision = _permissions.Evaluate("CronCreate", cron);
            if (decision.Verdict == CommandVerdict.Deny)
            {
                return Task.FromResult($"[Error] CronCreate denied: {decision.Reason ?? "matches deny rule"}");
            }
        }

        // 2) 解析 effective timezone:空 timezone + 有 config -> 用 config.DefaultTimezone(默认北京时间)
        string effectiveTimezone = string.IsNullOrWhiteSpace(timezone) && _config is not null
            ? _config.DefaultTimezone
            : timezone;

        // 3) 调 registry(存 resolved timezone,而非空串)
        if (!_registry.TryAddCron(cron, description, prompt, effectiveTimezone, oneShot, out var id, out var nextFireAt, out var error))
        {
            return Task.FromResult($"[Error] {error}");
        }

        return Task.FromResult(
            $"[Created: id={id}, next={nextFireAt:O}, cron={cron}, oneShot={oneShot}, timezone={(string.IsNullOrEmpty(effectiveTimezone) ? "UTC" : effectiveTimezone)}]");
    }
}