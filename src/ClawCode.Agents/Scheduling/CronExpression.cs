using NCrontab;

namespace ClawCode.Agents.Scheduling;

/// <summary>
/// Cron 表达式包装器,基于 NCrontab。
/// 支持 5 字段(分/时/日/月/周)和 6 字段(秒/分/时/日/月/周)两种格式:
///   - 5 字段(传统 Unix cron):  minute hour day-of-month month day-of-week
///     例: */5 * * * *  → 每 5 分钟
///   - 6 字段(Quartz 风格):   second minute hour day-of-month month day-of-week
///     例: */15 * * * * * → 每 15 秒(子分钟粒度)
/// 自动按字段数选择解析模式(空格分隔计数)。
/// 一律 UTC 存储;展示时按 job.Timezone 字段转换。Phase 9 起,tick 评估时
/// 也按 job.Timezone(或 config.DefaultTimezone)做偏移换算。
/// </summary>
public sealed class CronExpression
{
    public string Raw { get; }
    public CrontabSchedule Schedule { get; }
    public bool IncludesSeconds { get; }

    private CronExpression(string raw, CrontabSchedule schedule, bool includesSeconds)
    {
        Raw = raw;
        Schedule = schedule;
        IncludesSeconds = includesSeconds;
    }

    public static bool TryParse(string expression, out CronExpression? result, out string? error)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            result = null;
            error = "cron expression is empty";
            return false;
        }

        try
        {
            // 字段数 = 空格分隔后的非空 token 数
            var trimmed = expression.Trim();
            var fieldCount = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (fieldCount != 5 && fieldCount != 6)
            {
                result = null;
                error = $"cron expression must have 5 or 6 fields, got {fieldCount}: '{expression}'";
                return false;
            }

            var options = new CrontabSchedule.ParseOptions { IncludingSeconds = fieldCount == 6 };
            var schedule = CrontabSchedule.TryParse(expression, options);
            if (schedule is null)
            {
                result = null;
                error = $"could not parse cron expression '{expression}'";
                return false;
            }
            result = new CronExpression(expression, schedule, fieldCount == 6);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            result = null;
            error = $"invalid cron expression '{expression}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// UTC 视角的下一个触发时间。NCrontab 本身不感知时区,字段解释为 UTC。
    /// 调用方(SchedulingRegistry.TickAsync)负责把 timezone 偏移从外部应用。
    /// </summary>
    public DateTimeOffset GetNextOccurrence(DateTimeOffset fromUtc)
    {
        var next = Schedule.GetNextOccurrence(fromUtc.UtcDateTime);
        return new DateTimeOffset(next, TimeSpan.Zero);
    }
}

/// <summary>
/// Phase 9:Timezone-aware cron 偏移换算 helper。
/// NCrontab 字段按 UTC 解释;当 cron job 配置了非 UTC 时区(如 Asia/Shanghai),
/// 我们需要把"现在"和"下次"两个时刻在 tz 视角下对齐。
/// 算法:把 fromUtc 减去 tz 的当前偏移,得到 "tz-time-as-UTC",传给 NCrontab
/// 拿到 next-in-tz-as-UTC,再加上 tz 偏移得到真正的 UTC fire time。
///   例:tz=Asia/Shanghai(+8h),cron=`0 9 * * *`(每天 9:00)
///     fromUtc = 2026-08-15 01:00 UTC(= 09:00 Beijing)
///     shifted = 2026-08-15 09:00 UTC-as-if-tz-local
///     next-in-tz = 2026-08-16 09:00
///     nextUtc = 2026-08-16 01:00 UTC
/// 仅适用于固定偏移时区(Asia/Shanghai 等);DST 时区在切换日会有 ±1h 误差。
/// </summary>
public static class CronTimezoneShifter
{
    /// <summary>
    /// 把 fromUtc 当作 tz 时间,问 NCrontab 下次触发,再把结果转回 UTC。
    /// </summary>
    public static DateTimeOffset GetNextOccurrenceInTimezone(
        CrontabSchedule schedule,
        DateTimeOffset fromUtc,
        TimeZoneInfo tz)
    {
        if (tz.Equals(TimeZoneInfo.Utc))
        {
            // UTC 路径,直接走 NCrontab 不偏移
            return new DateTimeOffset(schedule.GetNextOccurrence(fromUtc.UtcDateTime), TimeSpan.Zero);
        }

        // tz 偏移:取 fromUtc 在 tz 视角下的偏移(Asia/Shanghai 恒为 +8h,DST 时区按规则)
        var offset = tz.GetUtcOffset(fromUtc);
        // 把 fromUtc 加上 offset,得到"tz 视角下的挂钟时间(naive)"
        var fromInTz = fromUtc.UtcDateTime + offset;
        // NCrontab 内部字段秒/分/时/日/月/周都按这个 tz 挂钟时间解释
        var nextInTz = schedule.GetNextOccurrence(fromInTz);
        // nextInTz 是 tz-视角下的挂钟时间,减去 offset 转回真 UTC
        return new DateTimeOffset(nextInTz - offset, TimeSpan.Zero);
    }
}
