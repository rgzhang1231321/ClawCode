namespace ClawCode.Agents.Scheduling;

/// <summary>
/// CronJob 的不可变快照。List 时构造,跨线程安全。
/// </summary>
public sealed record CronInfo(
    string Id,
    string Cron,
    string Description,
    string Prompt,
    string Timezone,
    bool OneShot,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastFiredAt,
    DateTimeOffset NextFireAt,
    int FireCount,
    string Status
);