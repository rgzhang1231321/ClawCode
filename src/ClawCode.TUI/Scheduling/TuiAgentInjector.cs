using ClawCode.Agents.Scheduling;

namespace ClawCode.TUI.Scheduling;

/// <summary>
/// Phase 6:SchedulingRegistry fire -> ChatLoop 输入队列的桥接。
/// SchedulingRegistry.TickAsync 调 <see cref="IAgentInjector.InjectAsync"/> ->
/// 本类调 <see cref="IExternalPromptSink.EnqueueExternalPrompt"/> 把 prompt 入队。
/// fire-and-forget,不抛:tick loop 异常 catch 在 SchedulingRegistry 里。
/// </summary>
/// <remarks>
/// 不直接持有 <c>ChatLoop</c> 引用 -- 通过 <see cref="IExternalPromptSink"/> 接口注入,
/// 让 SchedulingRegistry / 本注入器都不依赖 TUI 具体类型,方便将来替换实现(单测 / mock)。
/// </remarks>
public sealed class TuiAgentInjector : IAgentInjector
{
    private readonly IExternalPromptSink _sink;

    public TuiAgentInjector(IExternalPromptSink sink)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
    }

    /// <summary>
    /// 把 prompt 入队到 ChatLoop -- 非阻塞,Task.CompletedTask 立即返回。
    /// 实际横幅渲染在 RunAsync 下一次迭代顶部的 DrainExternalPromptsAsync 里。
    /// </summary>
    public Task InjectAsync(string prompt, string kind, string sourceId, CancellationToken cancellationToken = default)
    {
        _sink.EnqueueExternalPrompt(prompt, kind, sourceId);
        return Task.CompletedTask;
    }
}
