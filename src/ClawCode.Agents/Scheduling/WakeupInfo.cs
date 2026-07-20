namespace ClawCode.Agents.Scheduling;

public sealed record WakeupInfo(
    string Id,
    string Prompt,
    string Description,
    DateTimeOffset FireAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FiredAt,
    string Status
);