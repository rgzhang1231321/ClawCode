namespace ClawCode.Agents.Scheduling;

/// <summary>
/// TUI 注入点:SchedulingRegistry 触发 cron/wakeup 后,本接口把 prompt 入队到主循环,
/// 主循环在下一次迭代顶部 drain + 弹 "⏰ wakeup-fired: ..." 横幅再回到 PromptUserInput。
/// IPC 实现走 IpcAgentInjector,不实现本接口(IPC 用 wakeup_event 顶层事件协议)。
/// </summary>
public interface IExternalPromptSink
{
    /// <summary>
    /// 把 prompt 入队到主循环。非阻塞(纯内存 queue)。
    /// 多次 Enqueue 同时存在 -> 下次 drain 全部按 FIFO 处理。
    /// 来源 kind 仅用于横幅区分("wakeup" vs "cron"),不需要更细分。
    /// </summary>
    void EnqueueExternalPrompt(string prompt, string kind, string sourceId);
}
