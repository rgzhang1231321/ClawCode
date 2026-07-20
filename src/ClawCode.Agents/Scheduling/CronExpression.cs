using NCrontab;

namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 5 字段 cron 表达式包装器,基于 NCrontab。
/// 一律 UTC 存储,展示时按 Timezone 字段转换。
/// </summary>
public sealed class CronExpression
{
    public string Raw { get; }
    public CrontabSchedule Schedule { get; }

    private CronExpression(string raw, CrontabSchedule schedule)
    {
        Raw = raw;
        Schedule = schedule;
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
            var schedule = CrontabSchedule.TryParse(expression, new CrontabSchedule.ParseOptions { IncludingSeconds = false });
            if (schedule is null)
            {
                result = null;
                error = $"could not parse cron expression '{expression}'";
                return false;
            }
            result = new CronExpression(expression, schedule);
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

    public DateTimeOffset GetNextOccurrence(DateTimeOffset fromUtc)
    {
        var next = Schedule.GetNextOccurrence(fromUtc.UtcDateTime);
        return new DateTimeOffset(next, TimeSpan.Zero);
    }
}
