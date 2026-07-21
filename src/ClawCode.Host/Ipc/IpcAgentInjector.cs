using ClawCode.Agents.Scheduling;

namespace ClawCode.Host.Ipc;

/// <summary>
/// Phase 6:SchedulingRegistry fire -> IpcProtocolWriter 发 <see cref="WakeupEventMessage"/> 顶层事件。
/// fire-and-forget,不抛:tick loop 异常 catch 在 SchedulingRegistry 里,writer flush 失败会被 NDJSON 流自然切。
/// 不自动 enqueue 对应 send -- 协议层只负责通知,插件收到 wakeup_event 后弹窗让用户决定
/// 是否 send(对齐 Phase 6 决策 #3:不自动注入,用户主动选择)。
/// </summary>
/// <remarks>
/// 用 <see cref="IpcProtocolWriter.Write"/> 同步重载而非 WriteAsync:
/// tick loop 的同步路径上不需要异步 IO 完成调度,且 Write 内部已加锁 + flush,
/// 在 fire-and-forget 语义下同步更快地把事件推到 stdout。
/// </remarks>
public sealed class IpcAgentInjector : IAgentInjector
{
    private readonly IpcProtocolWriter _writer;

    public IpcAgentInjector(IpcProtocolWriter writer)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    /// <summary>
    /// 把 (prompt, sourceId, kind) 包成 <see cref="WakeupEventMessage"/> 推到 stdout。
    /// try/catch 兜底:写失败(管道断 / 进程退出中)不抛,tick loop 不该被 IO 异常打断。
    /// 诊断走 stderr -- stdout 严禁人类日志(会破坏 NDJSON 协议)。
    /// </summary>
    public Task InjectAsync(string prompt, string kind, string sourceId, CancellationToken cancellationToken = default)
    {
        try
        {
            _writer.Write(new WakeupEventMessage(
                Prompt: prompt,
                SourceId: sourceId,
                Kind: kind));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[IpcAgentInjector] write failed: {ex.Message}");
        }
        return Task.CompletedTask;
    }
}
