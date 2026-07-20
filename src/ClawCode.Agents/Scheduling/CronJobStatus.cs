namespace ClawCode.Agents.Scheduling;

/// <summary>
/// CronJob 状态常量。跟 <c>CronJob.Status</c> 字段一一对应。
/// </summary>
public static class CronJobStatus
{
    public const string Scheduled = "scheduled";
    public const string Disabled = "disabled";
    public const string Expired = "expired";  // oneShot 已触发
}