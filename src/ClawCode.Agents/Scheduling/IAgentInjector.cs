namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 把定时触发的 prompt 注入回 agent 的接口。
/// TUI 实现:enqueue 进 ChatLoop 输入队列。
/// IPC 实现:通过 IpcProtocolWriter 发 wakeup_event chunk。
/// </summary>
public interface IAgentInjector
{
    Task InjectAsync(string prompt, string kind, string sourceId, CancellationToken cancellationToken = default);
    // kind: "cron" | "wakeup"
}
