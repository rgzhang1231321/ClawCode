using System.Globalization;
using System.Text.RegularExpressions;

namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 把人类友好的"when"字符串解析为 UTC DateTimeOffset。
/// 用于 ScheduleWakeup 工具。
/// 一律返回 UTC(本地时区 → UTC 的转换在 tz 参数指定的时区内进行)。
/// </summary>
public static class NaturalTimeParser
{
    private static readonly Regex s_inPattern = new(@"^in\s+(\d+)\s*([smhd])$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex s_atPattern = new(@"^at\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex s_tomorrowPattern = new(@"^tomorrow\s+at\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 尝试解析"when"字符串。
    /// </summary>
    /// <param name="input">用户输入(ISO/相对/自然)</param>
    /// <param name="tz">用于解释自然语言的时区(默认 UTC)</param>
    /// <param name="utcResult">解析成功时为 UTC DateTimeOffset</param>
    /// <param name="error">失败时为人类可读错误</param>
    /// <returns>是否成功</returns>
    public static bool TryParse(string input, TimeZoneInfo tz, out DateTimeOffset utcResult, out string? error)
    {
        utcResult = default;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "when is empty";
            return false;
        }

        var trimmed = input.Trim();

        // 1) ISO 8601
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var iso))
        {
            utcResult = iso.ToUniversalTime();
            return true;
        }

        // 2) "in <duration>":in 30s/m/h/d
        var inMatch = s_inPattern.Match(trimmed);
        if (inMatch.Success)
        {
            if (!long.TryParse(inMatch.Groups[1].Value, out var amount) || amount <= 0)
            {
                error = $"Invalid duration in '{input}'";
                return false;
            }
            var unit = inMatch.Groups[2].Value.ToLowerInvariant();
            var ts = unit switch
            {
                "s" => TimeSpan.FromSeconds(amount),
                "m" => TimeSpan.FromMinutes(amount),
                "h" => TimeSpan.FromHours(amount),
                "d" => TimeSpan.FromDays(amount),
                _ => TimeSpan.Zero
            };
            if (ts == TimeSpan.Zero)
            {
                error = $"Unknown duration unit '{unit}' in '{input}'";
                return false;
            }
            utcResult = DateTimeOffset.UtcNow.Add(ts);
            return true;
        }

        // 3) "tomorrow at <time>"
        var tmwMatch = s_tomorrowPattern.Match(trimmed);
        if (tmwMatch.Success)
        {
            if (TryParseClockTime(tmwMatch, out var hour, out var minute, out var parseErr))
            {
                var nowInTz = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);
                var targetLocal = new DateTime(nowInTz.Year, nowInTz.Month, nowInTz.Day, hour, minute, 0).AddDays(1);
                var offset = tz.GetUtcOffset(targetLocal);
                utcResult = new DateTimeOffset(targetLocal, offset).ToUniversalTime();
                return true;
            }
            error = parseErr;
            return false;
        }

        // 4) "at <time>"(今天,过了推到明天)
        var atMatch = s_atPattern.Match(trimmed);
        if (atMatch.Success)
        {
            if (TryParseClockTime(atMatch, out var hour, out var minute, out var parseErr))
            {
                var nowInTz = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);
                var targetLocal = new DateTime(nowInTz.Year, nowInTz.Month, nowInTz.Day, hour, minute, 0);
                if (targetLocal < nowInTz)
                    targetLocal = targetLocal.AddDays(1);
                var offset = tz.GetUtcOffset(targetLocal);
                utcResult = new DateTimeOffset(targetLocal, offset).ToUniversalTime();
                return true;
            }
            error = parseErr;
            return false;
        }

        error = $"Could not parse time: '{input}'. Supported formats: " +
                "ISO 8601 UTC ('2026-07-20T15:30:00Z' or '2026-07-20T15:30:00+08:00'), " +
                "relative ('in 30s', 'in 5m', 'in 2h', 'in 1d'), " +
                "natural ('at 9am', 'at 14:30', 'at 9:30pm'), " +
                "or 'tomorrow at 8am'.";
        return false;
    }

    private static bool TryParseClockTime(Match match, out int hour, out int minute, out string? error)
    {
        hour = 0;
        minute = 0;
        error = null;
        if (!int.TryParse(match.Groups[1].Value, out hour) || hour < 0 || hour > 23)
        {
            error = $"Invalid hour in '{match.Value}'";
            return false;
        }
        if (match.Groups[2].Success)
        {
            if (!int.TryParse(match.Groups[2].Value, out minute) || minute < 0 || minute > 59)
            {
                error = $"Invalid minute in '{match.Value}'";
                return false;
            }
        }
        var ampm = match.Groups[3].Value.ToLowerInvariant();
        if (ampm == "pm" && hour < 12) hour += 12;
        if (ampm == "am" && hour == 12) hour = 0;
        if (hour > 23)
        {
            error = $"Invalid hour '{match.Groups[1].Value}' with am/pm in '{match.Value}'";
            return false;
        }
        return true;
    }
}