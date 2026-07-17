using System;

namespace ClawCode.Core.Subagent
{
    /// <summary>
    /// 公开的 task 快照(用于 <c>SubagentList</c> / <c>SubagentStatus</c> 等查询工具返回)。
    /// 跟 registry 内部的 <c>SubagentTaskEntry</c> 不同 -- 这是只读 record,跨 thread 安全。
    /// </summary>
    /// <remarks>
    /// 字段语义:
    ///   - <see cref="TaskId"/>:"sub-" + 6 字符 base36(LLM token 友好)。
    ///   - <see cref="Description"/>:Launch 时传进来的 description(truncate 60 字符在 ListTool 里做)。
    ///   - <see cref="Status"/>:<see cref="SubagentTaskStatus"/> 六值之一。
    ///   - <see cref="CreatedAt"/> / <see cref="StartedAt"/> / <see cref="CompletedAt"/>:DateTimeOffset? UTC。
    ///     CreatedAt != null 永远;StartedAt/CompletedAt 可能 null(还没到那一步)。
    ///   - <see cref="ElapsedMs"/>:running 中也实时算 = (now - StartedAt);completed 冻结。
    ///   - <see cref="Iterations"/>:来自 <see cref="SubagentResult.Iterations"/>;Running 状态可能为 0。
    ///   - <see cref="Overflowed"/>:true = buffer 超 1MB cap,Output 工具会用 truncated 提示 LLM。
    /// </remarks>
    public sealed record SubagentTaskInfo(
        string TaskId,
        string Description,
        string Status,
        DateTimeOffset? CreatedAt,
        DateTimeOffset? StartedAt,
        DateTimeOffset? CompletedAt,
        long? ElapsedMs,
        int Iterations,
        bool Overflowed);
}
