using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 9.0:Timezone-aware cron 换算 —— 验证 CronTimezoneShifter 在 UTC / Asia/Shanghai
/// 视角下算出的下次 UTC fire time 正确,以及 SchedulingRegistry.TryAddCron 对空/显式 timezone
/// 的 fallback 存储行为。
/// </summary>
public class CronTimezoneTests
{
    private static readonly TimeZoneInfo Beijing = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    [Fact]
    public void GetNextOccurrenceInTimezone_Utc_PassesThrough()
    {
        CronExpression.TryParse("0 9 * * *", out var expr, out _);
        // fromUtc = 2026-08-15T01:00:00Z;UTC 解释下 9am 是 UTC 9:00,今天已过(1:00 < 9:00?否,1:00<9:00 → 今天 9:00)
        // 修正:1:00 < 9:00,下一个 9:00(UTC)是今天 2026-08-15T09:00:00Z
        var from = new DateTimeOffset(2026, 8, 15, 1, 0, 0, TimeSpan.Zero);
        var next = CronTimezoneShifter.GetNextOccurrenceInTimezone(expr!.Schedule, from, TimeZoneInfo.Utc);
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 9, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void GetNextOccurrenceInTimezone_Beijing_FiresAtBeijing9am()
    {
        CronExpression.TryParse("0 9 * * *", out var expr, out _);
        // fromUtc = 2026-08-15T01:00:00Z = 09:00 北京时间(正好命中);下一个北京 9:00 是明天
        var from = new DateTimeOffset(2026, 8, 15, 1, 0, 0, TimeSpan.Zero);
        var next = CronTimezoneShifter.GetNextOccurrenceInTimezone(expr!.Schedule, from, Beijing);
        // 明天北京 09:00 = 明天 UTC 01:00
        Assert.Equal(new DateTimeOffset(2026, 8, 16, 1, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void GetNextOccurrenceInTimezone_Beijing_FromBeijingMidnight()
    {
        CronExpression.TryParse("0 9 * * *", out var expr, out _);
        // fromUtc = 2026-08-14T16:00:00Z = 2026-08-15 00:00 北京时间;下一个北京 9:00 是今天(08-15)
        var from = new DateTimeOffset(2026, 8, 14, 16, 0, 0, TimeSpan.Zero);
        var next = CronTimezoneShifter.GetNextOccurrenceInTimezone(expr!.Schedule, from, Beijing);
        // 今天北京 09:00 = 今天 UTC 01:00
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 1, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public async Task TryAddCron_EmptyTimezone_StoresDefaultTimezone()
    {
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false, DefaultTimezone = "Asia/Shanghai" });
        try
        {
            Assert.True(registry.TryAddCron("0 9 * * *", "d", "p", timezone: "", oneShot: false,
                out var id, out _, out var error));
            Assert.Null(error);
            Assert.NotNull(id);

            var crons = registry.ListCrons("all");
            Assert.Single(crons);
            Assert.Equal("Asia/Shanghai", crons[0].Timezone);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task TryAddCron_ExplicitTimezone_StoresExplicit()
    {
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false, DefaultTimezone = "Asia/Shanghai" });
        try
        {
            Assert.True(registry.TryAddCron("0 9 * * *", "d", "p", timezone: "America/New_York", oneShot: false,
                out var id, out _, out var error));
            Assert.Null(error);
            Assert.NotNull(id);

            var crons = registry.ListCrons("all");
            Assert.Single(crons);
            Assert.Equal("America/New_York", crons[0].Timezone);
        }
        finally { await registry.DisposeAsync(); }
    }
}
