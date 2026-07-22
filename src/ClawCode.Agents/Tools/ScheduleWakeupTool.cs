using System.ComponentModel;
using ClawCode.Agents.Scheduling;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Tools;

/// <summary>
/// 创建一个一次性唤醒任务,在 fireAt 时间把 prompt 注入 agent。
/// fire 后自动删除。
/// </summary>
public sealed class ScheduleWakeupTool
{
    private readonly SchedulingRegistry _registry;
    private readonly SchedulingConfig? _config;
    private readonly ICommandPermissionPolicy? _permissions;

    private ScheduleWakeupTool(SchedulingRegistry registry, SchedulingConfig? config, ICommandPermissionPolicy? permissions)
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
            new ScheduleWakeupTool(registry, config, permissions).ScheduleWakeupAsync,
            name: "ScheduleWakeup",
            description: "Schedule a one-shot wakeup: at the specified time, the prompt is injected into the agent. " +
                "After firing the wakeup is automatically removed (not persisted). " +
                "Accepts ISO 8601 UTC, relative durations ('in 30m', 'in 2h', 'in 1d'), or natural language ('at 9am', 'tomorrow at 8am'). " +
                "Empty timezone uses SchedulingConfig.DefaultTimezone (default 'Asia/Shanghai', Beijing time) for natural-language parsing. " +
                "Maximum lead time is configurable via SchedulingConfig.MaxWakeupLeadTimeMs (default 7 days). " +
                "Skill invocation: write the prompt as 'Load skill <name> then <what to do>' (e.g. 'in 5m, Load skill daily-standup then summarize my git activity'); " +
                "the agent will call LoadSkill itself and proceed with the skill's instructions.");
    }

    [Description("Schedule a one-shot wakeup. Returns job id and fire time (UTC).")]
    public Task<string> ScheduleWakeupAsync(
        [Description("Full prompt to inject into the agent when the timer fires. The agent has its full toolset available at that time.")]
        string prompt,
        [Description("When to fire. Accepts: ISO 8601 ('2026-07-20T15:30:00Z' or '+08:00'), relative ('in 30s', 'in 5m', 'in 2h', 'in 1d'), natural ('at 9am', 'at 14:30'), or 'tomorrow at 8am'.")]
        string when,
        [Description("Short description for logging. Max 80 chars recommended.")]
        string description = "",
        [Description("IANA timezone for parsing natural language in 'when'. Empty = SchedulingConfig.DefaultTimezone (default 'Asia/Shanghai', Beijing time). ISO 8601 inputs are unaffected (parsed as UTC/offset).")]
        string timezone = "",
        CancellationToken cancellationToken = default)
    {
        // 0) 已取消则短路
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult("[Error] ScheduleWakeup cancelled");

        // 1) 权限检查
        if (_permissions is not null)
        {
            var decision = _permissions.Evaluate("ScheduleWakeup", when);
            if (decision.Verdict == CommandVerdict.Deny)
            {
                return Task.FromResult($"[Error] ScheduleWakeup denied: {decision.Reason ?? "matches deny rule"}");
            }
        }

        // 2) 校验 prompt
        if (string.IsNullOrWhiteSpace(prompt))
            return Task.FromResult("[Error] prompt is required");

        // 3) 解析 effective timezone
        //   Phase 9:空 timezone -> 用 config.DefaultTimezone(默认北京时间 Asia/Shanghai)。
        //   ISO 输入不受 tz 影响(NaturalTimeParser 对 ISO 用 AssumeUniversal,仍规范为 UTC);
        //   自然语言按 effectiveTimezone 解释。显式 timezone 优先。
        string effectiveTimezone = string.IsNullOrWhiteSpace(timezone) && _config is not null
            ? _config.DefaultTimezone
            : timezone;
        TimeZoneInfo tz;
        try
        {
            tz = string.IsNullOrWhiteSpace(effectiveTimezone)
                ? TimeZoneInfo.Local
                : TimeZoneInfo.FindSystemTimeZoneById(effectiveTimezone);
        }
        catch (Exception ex)
        {
            return Task.FromResult($"[Error] Invalid timezone '{effectiveTimezone}': {ex.Message}");
        }

        // 4) 解析 when
        if (!NaturalTimeParser.TryParse(when, tz, out var fireAtUtc, out var parseErr))
            return Task.FromResult($"[Error] {parseErr}");

        // 5) 加到 registry
        if (!_registry.TryAddWakeup(fireAtUtc, prompt, description, out var id, out var error))
            return Task.FromResult($"[Error] {error}");

        return Task.FromResult(
            $"[Wakeup: id={id}, fireAt={fireAtUtc:O}, description={description}]");
    }
}