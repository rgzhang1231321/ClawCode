namespace ClawCode.Agents.Scheduling;

public sealed record MonitorInfo(
    string Id,
    string Command,
    string? Pattern,
    int DurationMs,
    string WorkingDirectory,
    bool Background,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string Status,
    int? ExitCode,
    bool MatchFound,
    int CharCount,
    bool Overflowed
);