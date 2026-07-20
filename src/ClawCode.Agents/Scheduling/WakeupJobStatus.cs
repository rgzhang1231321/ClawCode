namespace ClawCode.Agents.Scheduling;

/// <summary>
/// WakeupJob 状态常量。跟 <c>WakeupJob.Status</c> 字段一一对应。
/// </summary>
public static class WakeupJobStatus
{
    public const string Scheduled = "scheduled";
    public const string Fired = "fired";
    public const string Cancelled = "cancelled";
}