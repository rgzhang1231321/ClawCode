namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 调度子系统配置。Phase 1 在 AppConfig 里作为嵌套类型,Phase 2 移到这里供 SchedulingRegistry 直接消费。
///   ClawCode.Agents 不能引用 ClawCode.Host(反向分层会成环),所以类型必须在 Agents 这层定义。
///   Host 侧 AppConfig.Scheduling 仍指向此类型(完全限定名),默认值不变。
/// </summary>
public sealed record SchedulingConfig
{
    // Enabled:false -> 整个调度子系统不挂载(连工具都不注册到 AgentFactory)
    public bool Enabled { get; init; } = true;
    // MaxJobs:cron + wakeup 合计上限,超限 CronCreate/ScheduleWakeup 拒绝
    public int MaxJobs { get; init; } = 32;
    // PersistJobs:true -> 启动期加载 cron-jobs.json,AddCron/RemoveCron 同步落盘
    public bool PersistJobs { get; init; } = true;
    // CronPersistFile:留空 -> ~/.clawcode/cron-jobs.json(由装配层 AgentHost 解析)
    public string CronPersistFile { get; init; } = "";
    // Phase 15:WakeupPersistFile:留空 -> ~/.clawcode/wakeup-jobs.json
    //   wakeup fire 后自动删(语义:已 fire 的不再持久化),所以重启用 fire-on-load 补触发
    public string WakeupPersistFile { get; init; } = "";
    // Phase 15:MonitorPersistFile:留空 -> ~/.clawcode/monitor-jobs.json
    //   只持久化元数据,Process/RunTask/Cts 重启后不恢复(详见 plan Phase 15)
    public string MonitorPersistFile { get; init; } = "";
    // DefaultTimezone:项目级默认时区(IANA id)。LLM 建 cron/wakeup 未显式指定 timezone 时,
    //   调度按此时区解释表达式(而非 UTC 或系统本地时区)。默认北京时间 Asia/Shanghai(UTC+8)。
    //   job.Timezone 留空 -> fallback 到本字段;显式指定则用 job 自己的。
    public string DefaultTimezone { get; init; } = "Asia/Shanghai";
    // DefaultMonitorTimeoutMs:LLM 未指定 durationMs 时的默认值
    public int DefaultMonitorTimeoutMs { get; init; } = 60_000;
    // MaxMonitorDurationMs:硬上限,LLM 指定再大也截断
    public int MaxMonitorDurationMs { get; init; } = 3_600_000;
    // AllowShellInMonitor:false -> Monitor 工具禁止用 shell(只允许直接可执行路径)
    //   防止 LLM 通过 shell 元字符跑危险命令;true 才允许 shell /c / cmd 之类
    public bool AllowShellInMonitor { get; init; } = false;
    // MaxWakeupLeadTimeMs:ScheduleWakeup 的 fireAt 距 now 的最大允许提前量(7 天)
    //   防止 LLM 排 10 年后的 wakeup,把表撑爆
    public int MaxWakeupLeadTimeMs { get; init; } = 7 * 24 * 3600 * 1000;
    // Allow/Deny:权限规则,格式 "ToolName(pattern)" 同 ToolsConfig.Allow/Deny
    //   ToolName 支持 CronCreate / CronDelete / CronList / ScheduleWakeup / Monitor
    //   pattern 对 CronCreate 是 cron 表达式,对 ScheduleWakeup 是 when 字符串,对 Monitor 是 command
    public List<string> Allow { get; init; } = new();
    public List<string> Deny { get; init; } = new();
}