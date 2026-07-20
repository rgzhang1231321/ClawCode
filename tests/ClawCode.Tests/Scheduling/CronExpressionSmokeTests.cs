using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

public class CronExpressionSmokeTests
{
    [Fact]
    public void TryParse_ValidExpression_ReturnsSchedule()
    {
        var ok = CronExpression.TryParse("*/5 * * * *", out var expr, out var error);
        Assert.True(ok);
        Assert.NotNull(expr);
        Assert.Null(error);
        var now = DateTimeOffset.UtcNow;
        var next = expr!.GetNextOccurrence(now);
        Assert.True(next > now);
    }

    [Fact]
    public void TryParse_InvalidExpression_ReturnsError()
    {
        var ok = CronExpression.TryParse("not-a-cron", out var expr, out var error);
        Assert.False(ok);
        Assert.Null(expr);
        Assert.NotNull(error);
    }
}
