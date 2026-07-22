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
    // Phase 15:从持久化加载时,若记录的 status 非终态(被中断在 pending/running),
    //   改标为 Abandoned 告诉用户"重启前未完成"。只用于历史展示,不参与 TickAsync 行为。
    public const string Abandoned = "abandoned";
}