namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 一条 cron 调度任务。所有时间字段一律 UTC,展示时按 Timezone 转换。
/// </summary>
public sealed class CronJob
{
    public string Id { get; }
    public string Cron { get; }
    public string Description { get; }
    public string Prompt { get; }
    public string Timezone { get; }
    public bool OneShot { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset? LastFiredAt { get; set; }
    public DateTimeOffset NextFireAt { get; set; }
    public int FireCount { get; set; }
    public string Status { get; set; } = "scheduled";  // scheduled / disabled / expired
    public CronExpression Expression { get; }

    public CronJob(
        string id,
        CronExpression expression,
        string cron,
        string description,
        string prompt,
        string timezone,
        bool oneShot,
        DateTimeOffset createdAt,
        DateTimeOffset nextFireAt)
    {
        Id = id;
        Expression = expression;
        Cron = cron;
        Description = description;
        Prompt = prompt;
        Timezone = timezone;
        OneShot = oneShot;
        CreatedAt = createdAt;
        NextFireAt = nextFireAt;
    }
}
