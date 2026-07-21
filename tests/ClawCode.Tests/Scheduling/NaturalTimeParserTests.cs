using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 8:NaturalTimeParser 综合单元测试 —— 覆盖 ISO 8601 / 相对("in N units") /
///   自然语言("tomorrow at 3pm" / "at 3am") / 边界 case 五大解析策略。
///   工具 ScheduleWakeupTool 的 when 解析全部走这里,Parser 错一个字符 LLM 排出来的时间就全错。
/// </summary>
public class NaturalTimeParserTests
{
    // ISO 8601 绝对时间 —— 全部走 DateTimeOffset.TryParse(AssumeUniversal|AdjustToUniversal)

    [Fact]
    public void TryParse_FullIso8601_ReturnsExactTime()
    {
        // 标准 ISO Z 后缀 → 解析为该 UTC 时刻
        var ok = NaturalTimeParser.TryParse(
            "2026-08-15T10:30:00Z",
            TimeZoneInfo.Utc,
            out var utc, out var err);

        Assert.True(ok);
        Assert.Null(err);
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 10, 30, 0, TimeSpan.Zero), utc);
    }

    [Fact]
    public void TryParse_FullIso8601_WithOffset_ReturnsInOffset()
    {
        // +08:00 偏移 → 解析为该偏移对应 UTC(10:30+08 = 02:30Z)
        var ok = NaturalTimeParser.TryParse(
            "2026-08-15T10:30:00+08:00",
            TimeZoneInfo.Utc,
            out var utc, out var err);

        Assert.True(ok);
        Assert.Null(err);
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 10, 30, 0, TimeSpan.FromHours(8)), utc);
        // 对应 UTC:02:30
        var asUtc = utc.ToUniversalTime();
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 2, 30, 0, TimeSpan.Zero), asUtc);
    }

    [Fact]
    public void TryParse_DateOnly_DefaultsToMidnight()
    {
        // "2026-08-15" 无时间分量 → DateTimeOffset 默认 00:00:00
        var ok = NaturalTimeParser.TryParse(
            "2026-08-15",
            TimeZoneInfo.Utc,
            out var utc, out var err);

        Assert.True(ok);
        Assert.Null(err);
        Assert.Equal(2026, utc.Year);
        Assert.Equal(8, utc.Month);
        Assert.Equal(15, utc.Day);
        Assert.Equal(0, utc.Hour);
        Assert.Equal(0, utc.Minute);
    }

    // ISO duration / "in <n> <unit>":in 5m / 2h / 30s / 1d

    [Fact]
    public void TryParse_In5Minutes_Returns5MinFromNow()
    {
        // Parser 只支持单字母单位后缀(s/m/h/d),跟工具描述里 "in 5m" 一致
        var before = DateTimeOffset.UtcNow;
        var ok = NaturalTimeParser.TryParse("in 5m", TimeZoneInfo.Utc, out var utc, out var err);
        var after = DateTimeOffset.UtcNow;

        Assert.True(ok);
        Assert.Null(err);
        // ±10s tolerance
        Assert.InRange(utc, before.AddMinutes(5).AddSeconds(-10), after.AddMinutes(5).AddSeconds(10));
    }

    [Fact]
    public void TryParse_In2Hours_Returns2HoursFromNow()
    {
        var before = DateTimeOffset.UtcNow;
        var ok = NaturalTimeParser.TryParse("in 2h", TimeZoneInfo.Utc, out var utc, out _);
        var after = DateTimeOffset.UtcNow;

        Assert.True(ok);
        Assert.InRange(utc, before.AddHours(2).AddSeconds(-10), after.AddHours(2).AddSeconds(10));
    }

    [Fact]
    public void TryParse_In30Seconds_Returns30SecFromNow()
    {
        var before = DateTimeOffset.UtcNow;
        var ok = NaturalTimeParser.TryParse("in 30s", TimeZoneInfo.Utc, out var utc, out _);
        var after = DateTimeOffset.UtcNow;

        Assert.True(ok);
        // ±5s tolerance(seconds 比 minutes 容差更小)
        Assert.InRange(utc, before.AddSeconds(30).AddSeconds(-5), after.AddSeconds(30).AddSeconds(5));
    }

    [Fact]
    public void TryParse_In1Day_Returns24HoursFromNow()
    {
        var before = DateTimeOffset.UtcNow;
        var ok = NaturalTimeParser.TryParse("in 1d", TimeZoneInfo.Utc, out var utc, out _);
        var after = DateTimeOffset.UtcNow;

        Assert.True(ok);
        Assert.InRange(utc, before.AddDays(1).AddSeconds(-10), after.AddDays(1).AddSeconds(10));
    }

    // 自然语言绝对时间:tomorrow at / today at(过去推明天)

    [Fact]
    public void TryParse_TomorrowAt_ReturnsNextDayAtThatTime()
    {
        // "tomorrow at 3pm" 在本地时区解释 → 次日 15:00 本地
        var ok = NaturalTimeParser.TryParse("tomorrow at 3pm", TimeZoneInfo.Local, out var utc, out var err);

        Assert.True(ok);
        Assert.Null(err);
        var local = utc.ToLocalTime();
        var nowLocal = DateTimeOffset.Now;
        var expectedDate = nowLocal.Date.AddDays(1);
        Assert.Equal(expectedDate, local.Date);
        Assert.Equal(15, local.Hour);
        Assert.Equal(0, local.Minute);
    }

    [Fact]
    public void TryParse_TodayAt_PastTimeReturnsTomorrow()
    {
        // 强制选一个"必然在过去"的本地时刻 —— 选 0am(本地零点),只在 00:00 整点跑才可能不严格过去,
        // 此时容差 ±1 分钟仍属合理(0am + 1min 算过期)。
        // 用 1am 更保险:00:00-00:59 才有可能未过去。
        // 真正测试逻辑:若当前本地时间已过 1am,结果应推到明天 1am。
        var localNow = DateTimeOffset.Now;
        var input = "at 1am";
        var ok = NaturalTimeParser.TryParse(input, TimeZoneInfo.Local, out var utc, out var err);

        Assert.True(ok, $"parse failed for '{input}': {err}");
        var local = utc.ToLocalTime();
        // 1am 一定 < 当前小时(除非本地当前就是 00:xx);此场景下应推明天。
        // 00:00-00:59 区间 1am 还未到 → 推到今天;其它都推到明天。
        if (localNow.Hour >= 1)
        {
            Assert.Equal(localNow.Date.AddDays(1), local.Date);
        }
        Assert.Equal(1, local.Hour);
    }

    [Fact]
    public void TryParse_NextMonday_NotSupported_ReturnsError()
    {
        // Parser 当前不支持 "next monday" 形式 —— 走 fallback 路径返回 false。
        // 此测试记录当前 Parser 的能力边界,后续若扩展 "next <weekday>" 支持,改此测试为成功断言。
        var ok = NaturalTimeParser.TryParse("next monday", TimeZoneInfo.Local, out _, out var err);

        Assert.False(ok);
        Assert.NotNull(err);
        Assert.Contains("Could not parse", err);
    }

    [Fact]
    public void TryParse_TomorrowNoAt_NotSupported_ReturnsError()
    {
        // Parser 正则要求 "tomorrow at HH(:MM)?(am|pm)?" 形式 —— 缺 "at" 走 fallback。
        var ok = NaturalTimeParser.TryParse("tomorrow 9am", TimeZoneInfo.Local, out _, out var err);

        Assert.False(ok);
        Assert.NotNull(err);
        Assert.Contains("Could not parse", err);
    }

    // 边界 case

    [Fact]
    public void TryParse_Empty_ReturnsNull()
    {
        var ok = NaturalTimeParser.TryParse("", TimeZoneInfo.Utc, out var utc, out var err);

        Assert.False(ok);
        Assert.Equal(default, utc);
        Assert.NotNull(err);
        Assert.Contains("empty", err);
    }

    [Fact]
    public void TryParse_Garbage_ReturnsNull()
    {
        var ok = NaturalTimeParser.TryParse("asdfghjkl", TimeZoneInfo.Utc, out var utc, out var err);

        Assert.False(ok);
        Assert.Equal(default, utc);
        Assert.NotNull(err);
        Assert.Contains("Could not parse", err);
    }

    [Fact]
    public void TryParse_Nowish_NotSupported_ReturnsError()
    {
        // Parser 当前不支持 "now" 别名 —— 走 fallback 返回 false。
        // 后续若扩展 "now" 支持,改此测试为成功断言。
        var ok = NaturalTimeParser.TryParse("now", TimeZoneInfo.Utc, out _, out var err);

        Assert.False(ok);
        Assert.NotNull(err);
    }
}