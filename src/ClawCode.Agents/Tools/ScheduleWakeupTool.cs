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
    private readonly ICommandPermissionPolicy? _permissions;

    private ScheduleWakeupTool(SchedulingRegistry registry, ICommandPermissionPolicy? permissions)
    {
        _registry = registry;
        _permissions = permissions;
    }

    public static AIFunction Create(SchedulingRegistry registry, ICommandPermissionPolicy? permissions = null)
    {
        return AIFunctionFactory.Create(
            new ScheduleWakeupTool(registry, permissions).ScheduleWakeupAsync,
            name: "ScheduleWakeup",
            description: "Schedule a one-shot wakeup: at the specified time, the prompt is injected into the agent. " +
                "After firing the wakeup is automatically removed (not persisted). " +
                "Accepts ISO 8601 UTC, relative durations ('in 30m', 'in 2h', 'in 1d'), or natural language ('at 9am', 'tomorrow at 8am'). " +
                "Maximum lead time is configurable via SchedulingConfig.MaxWakeupLeadTimeMs (default 7 days).");
    }

    [Description("Schedule a one-shot wakeup. Returns job id and fire time (UTC).")]
    public Task<string> ScheduleWakeupAsync(
        [Description("Full prompt to inject into the agent when the timer fires. The agent has its full toolset available at that time.")]
        string prompt,
        [Description("When to fire. Accepts: ISO 8601 ('2026-07-20T15:30:00Z' or '+08:00'), relative ('in 30s', 'in 5m', 'in 2h', 'in 1d'), natural ('at 9am', 'at 14:30'), or 'tomorrow at 8am'.")]
        string when,
        [Description("Short description for logging. Max 80 chars recommended.")]
        string description = "",
        [Description("IANA timezone for parsing natural language in 'when'. Empty = UTC for ISO, local for natural language.")]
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

        // 3) 解析 timezone
        //   契约(见 description):timezone 为空时 -> ISO 走 UTC(NaturalTimeParser 对 ISO 用 AssumeUniversal,忽略 tz),
        //   自然语言走 local。所以空 tz 传 TimeZoneInfo.Local 即可满足两者:ISO 不受 tz 影响仍是 UTC,
        //   自然语言按本地时区解释。显式 timezone 仍走 FindSystemTimeZoneById。
        TimeZoneInfo tz;
        try
        {
            tz = string.IsNullOrWhiteSpace(timezone)
                ? TimeZoneInfo.Local
                : TimeZoneInfo.FindSystemTimeZoneById(timezone);
        }
        catch (Exception ex)
        {
            return Task.FromResult($"[Error] Invalid timezone '{timezone}': {ex.Message}");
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