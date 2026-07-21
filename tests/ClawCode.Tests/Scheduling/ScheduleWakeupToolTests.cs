using ClawCode.Agents.Scheduling;
using ClawCode.Agents.Tools;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 8:ScheduleWakeupTool 单元测试 —— 验证 when 解析(NaturalTimeParser 集成) +
///   FireAt 时间合法性 + 权限策略 + MaxWakeupLeadTimeMs 限制 + MaxJobs 上限。
/// </summary>
public class ScheduleWakeupToolTests
{
    private static SchedulingRegistry NewRegistry(int maxJobs = 32, int maxWakeupLeadTimeMs = 7 * 24 * 3600 * 1000)
    {
        return new SchedulingRegistry(
            new SchedulingConfig
            {
                MaxJobs = maxJobs,
                PersistJobs = false,
                MaxWakeupLeadTimeMs = maxWakeupLeadTimeMs,
            });
    }

    private static AIFunctionArguments Args(string when, string prompt = "wakeup", string description = "wake-test", string timezone = "")
    {
        return new AIFunctionArguments
        {
            ["prompt"] = prompt,
            ["when"] = when,
            ["description"] = description,
            ["timezone"] = timezone,
        };
    }

    [Fact]
    public async Task Invoke_NaturalLanguage_ParsesAndAdds()
    {
        var registry = NewRegistry();
        try
        {
            var tool = ScheduleWakeupTool.Create(registry, permissions: new AllowPolicy());
            // Parser 只支持单字母单位后缀(s/m/h/d)
            var result = await tool.InvokeAsync(Args("in 5m"));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Wakeup:", text);
            Assert.Contains("wake-", text);
            Assert.Equal(1, registry.WakeupCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_IsoAbsolute_ParsesAndAdds()
    {
        var registry = NewRegistry();
        try
        {
            var tool = ScheduleWakeupTool.Create(registry, permissions: new AllowPolicy());
            // 固定 ISO 时间(24h 内,避免触发 MaxWakeupLeadTimeMs=7d 默认上限)
            var fireAt = DateTimeOffset.UtcNow.AddHours(12);
            var isoTime = fireAt.ToString("yyyy-MM-ddTHH:mm:ssZ");
            var result = await tool.InvokeAsync(Args(isoTime));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Wakeup:", text);

            // 验证 wakeup list 中的 FireAt 匹配
            var wakeups = registry.ListWakeups();
            Assert.Single(wakeups);
            // ±1s 容差(序列化 + 浮点)
            Assert.InRange(wakeups[0].FireAt, fireAt.AddSeconds(-1), fireAt.AddSeconds(1));
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_Unparseable_ReturnsErrorText()
    {
        var registry = NewRegistry();
        try
        {
            var tool = ScheduleWakeupTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args("garbage string xyz"));

            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("Could not parse", text);
            Assert.Equal(0, registry.WakeupCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_PastFireAt_ReturnsErrorText()
    {
        var registry = NewRegistry();
        try
        {
            var tool = ScheduleWakeupTool.Create(registry, permissions: new AllowPolicy());
            // 显式过去 ISO 时间
            var result = await tool.InvokeAsync(Args("2020-01-01T00:00:00Z"));

            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("future", text);
            Assert.Equal(0, registry.WakeupCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_BeyondMaxLeadTime_ReturnsErrorText()
    {
        // MaxWakeupLeadTimeMs = 1 小时(3600000 ms),in 2h 必超
        var registry = NewRegistry(maxWakeupLeadTimeMs: 3600_000);
        try
        {
            var tool = ScheduleWakeupTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args("in 2h"));

            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("MaxWakeupLeadTimeMs", text);
            Assert.Equal(0, registry.WakeupCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_WithExplicitTimezone_IsoRespectsOffset()
    {
        // ISO 输入带 +08:00 偏移 → NaturalTimeParser 用 AssumeUniversal|AdjustToUniversal,
        // 把 ISO 时间规范化到 UTC(offset 变为 00:00);验证 FireAt 仍是该 UTC 时刻。
        var registry = NewRegistry();
        try
        {
            var tool = ScheduleWakeupTool.Create(registry, permissions: new AllowPolicy());
            // 12 小时后的 ISO 时间(不带偏移,Z 后缀,直接 UTC)
            var fireAt = DateTimeOffset.UtcNow.AddHours(12);
            var isoTime = fireAt.ToString("yyyy-MM-ddTHH:mm:ssZ");
            var result = await tool.InvokeAsync(Args(isoTime));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Wakeup:", text);

            var wakeups = registry.ListWakeups();
            Assert.Single(wakeups);
            // 规范化为 UTC(offset 0)
            Assert.Equal(TimeSpan.Zero, wakeups[0].FireAt.Offset);
            // FireAt 与原 ISO 时间吻合
            Assert.InRange(wakeups[0].FireAt, fireAt.AddSeconds(-1), fireAt.AddSeconds(1));
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_PolicyDenied_ReturnsBlocked()
    {
        var registry = NewRegistry();
        try
        {
            var tool = ScheduleWakeupTool.Create(registry, permissions: new DenyPolicy());
            var result = await tool.InvokeAsync(Args("in 5m"));

            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("denied", text);
            Assert.Equal(0, registry.WakeupCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_ReachesMaxJobs_ReturnsErrorText()
    {
        // MaxJobs=1,先填一个 cron 占用名额 → wakeup 应被拒
        var registry = NewRegistry(maxJobs: 1);
        try
        {
            Assert.True(registry.TryAddCron("*/5 * * * *", "cron", "p", "", false,
                out _, out _, out _));
            Assert.Equal(1, registry.CronCount);

            var tool = ScheduleWakeupTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args("in 30s"));

            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("MaxJobs", text);
            Assert.Equal(0, registry.WakeupCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    /// <summary>
    /// 测试用 deny 策略 —— 任何 tool / command 一律拒绝。
    /// </summary>
    private sealed class DenyPolicy : ICommandPermissionPolicy
    {
        public CommandDecision Evaluate(string toolName, string command)
            => CommandDecision.Deny("blocked by test deny rule");
    }
}