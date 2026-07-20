namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 一次性唤醒任务。fire 后自动删除(不持久化历史)。
/// </summary>
public sealed class WakeupJob
{
    public string Id { get; }
    public string Prompt { get; }
    public string Description { get; }
    public DateTimeOffset FireAt { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset? FiredAt { get; set; }
    public string Status { get; set; } = WakeupJobStatus.Scheduled;

    /// <summary>
    /// 线程间同步访问 mutable 字段(Status / FiredAt)用。
    /// 参照 SubagentTaskEntry.Lock 模式。
    /// </summary>
    public object Lock { get; } = new();

    public WakeupJob(string id, string prompt, string description, DateTimeOffset fireAt, DateTimeOffset createdAt)
    {
        Id = id;
        Prompt = prompt;
        Description = description;
        FireAt = fireAt;
        CreatedAt = createdAt;
    }
}
