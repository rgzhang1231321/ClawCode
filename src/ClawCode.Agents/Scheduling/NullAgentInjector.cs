namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 默认空实现,不实际注入。用于单测或调度子系统禁用场景。
/// </summary>
public sealed class NullAgentInjector : IAgentInjector
{
    public static NullAgentInjector Instance { get; } = new();

    private NullAgentInjector() { }

    public Task InjectAsync(string prompt, string kind, string sourceId, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}
