using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 9.0:CronExpression 子分钟(6 字段)支持 —— 验证字段数自动识别、
/// IncludesSeconds 标志、非法字段数报错、以及 5/6 字段 GetNextOccurrence 边界。
/// </summary>
public class CronExpressionSubMinuteTests
{
    [Fact]
    public void TryParse_5Fields_DoesNotIncludeSeconds()
    {
        var ok = CronExpression.TryParse("*/5 * * * *", out var expr, out var error);
        Assert.True(ok);
        Assert.NotNull(expr);
        Assert.Null(error);
        Assert.False(expr!.IncludesSeconds);
    }

    [Fact]
    public void TryParse_6Fields_IncludesSeconds()
    {
        var ok = CronExpression.TryParse("*/15 * * * * *", out var expr, out var error);
        Assert.True(ok);
        Assert.NotNull(expr);
        Assert.Null(error);
        Assert.True(expr!.IncludesSeconds);
    }

    [Fact]
    public void TryParse_4Fields_ReturnsError()
    {
        var ok = CronExpression.TryParse("* * * *", out var expr, out var error);
        Assert.False(ok);
        Assert.Null(expr);
        Assert.NotNull(error);
        Assert.Contains("must have 5 or 6 fields", error);
    }

    [Fact]
    public void TryParse_7Fields_ReturnsError()
    {
        var ok = CronExpression.TryParse("* * * * * * *", out var expr, out var error);
        Assert.False(ok);
        Assert.Null(expr);
        Assert.NotNull(error);
        Assert.Contains("must have 5 or 6 fields", error);
    }

    [Fact]
    public void GetNextOccurrence_5Fields_ReturnsNextMinuteBoundary()
    {
        var ok = CronExpression.TryParse("*/1 * * * *", out var expr, out _);
        Assert.True(ok);

        // 固定时间:2026-08-15 10:20:37Z → 下一分钟边界 10:21:00Z
        var from = new DateTimeOffset(2026, 8, 15, 10, 20, 37, TimeSpan.Zero);
        var next = expr!.GetNextOccurrence(from);
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 10, 21, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void GetNextOccurrence_6Fields_ReturnsNext15SecondBoundary()
    {
        var ok = CronExpression.TryParse("*/15 * * * * *", out var expr, out _);
        Assert.True(ok);

        // 固定时间:2026-08-15 10:20:07Z → 下一个 15 秒边界 10:20:15Z
        var from = new DateTimeOffset(2026, 8, 15, 10, 20, 7, TimeSpan.Zero);
        var next = expr!.GetNextOccurrence(from);
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 10, 20, 15, TimeSpan.Zero), next);
    }
}
