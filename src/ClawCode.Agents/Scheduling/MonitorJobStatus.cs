namespace ClawCode.Agents.Scheduling;

/// <summary>
/// MonitorJob 状态常量。跟 <c>MonitorJob.Status</c> 字段一一对应。
/// </summary>
public static class MonitorJobStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Matched = "matched";      // pattern 命中
    public const string Timeout = "timeout";      // durationMs 到
    public const string Exited = "exited";        // process 主动退出
    public const string Cancelled = "cancelled";
    public const string Failed = "failed";
}