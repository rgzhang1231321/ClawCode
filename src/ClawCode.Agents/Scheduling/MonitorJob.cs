using System.Text;
using System.Text.RegularExpressions;

namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 一个后台监控任务。运行命令,匹配 pattern,buffer 输出。
/// 复用 SubagentTaskEntry 的 buffer/lock/overflow 模式。
/// </summary>
/// <remarks>
/// <see cref="Cts"/> 在构造器内创建,由本类型负责释放:
/// <see cref="Dispose"/> 会调用 <see cref="Cts"/>.<see cref="CancellationTokenSource.Dispose()"/>。
/// 调用方(未来 Phase 2 的 SchedulingRegistry.DisposeAsync)应在 monitor 完成或取消后调用 <see cref="Dispose"/>,
/// 以释放可能由 <see cref="CancellationTokenSource.CancelAfter"/> 注册的内部 Timer,避免延迟泄漏。
/// </remarks>
public sealed class MonitorJob : IDisposable
{
    public string Id { get; }
    public string Command { get; }
    public string? Pattern { get; }
    public Regex? PatternRegex { get; }
    public int DurationMs { get; }
    public string WorkingDirectory { get; }
    public bool Background { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string Status { get; set; } = MonitorJobStatus.Pending;
    public int? ExitCode { get; set; }
    public bool MatchFound { get; set; }
    public int CharCount { get; private set; }
    public bool Overflowed { get; private set; }
    public CancellationTokenSource Cts { get; }
    public Task? RunTask { get; set; }

    public const int MaxBufferChars = 1_048_576;  // 1 MB,同 SubagentTaskEntry

    private readonly StringBuilder _buffer = new();
    private readonly object _lock = new();

    /// <summary>
    /// 暴露给外部(Registry / Tool)用于同步访问 mutable 字段(Status / ExitCode / CompletedAt 等)。
    /// 内部 Append/GetSnapshot 已经在用 _lock。
    /// </summary>
    public object Lock => _lock;

    public MonitorJob(
        string id,
        string command,
        string? pattern,
        Regex? patternRegex,
        int durationMs,
        string workingDirectory,
        bool background,
        DateTimeOffset createdAt)
    {
        Id = id;
        Command = command;
        Pattern = pattern;
        PatternRegex = patternRegex;
        DurationMs = durationMs;
        WorkingDirectory = workingDirectory;
        Background = background;
        CreatedAt = createdAt;
        Cts = new CancellationTokenSource();
    }

    public void Append(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_lock)
        {
            if (Overflowed) return;
            _buffer.Append(text);
            CharCount += text.Length;
            if (CharCount > MaxBufferChars)
            {
                var excess = CharCount - MaxBufferChars;
                _buffer.Length -= excess;
                CharCount = MaxBufferChars;
                Overflowed = true;
            }
        }
    }

    public string GetSnapshot()
    {
        lock (_lock)
        {
            return _buffer.ToString();
        }
    }

    public int GetCharCount()
    {
        lock (_lock)
        {
            return CharCount;
        }
    }

    public void Dispose()
    {
        Cts.Dispose();
    }
}
