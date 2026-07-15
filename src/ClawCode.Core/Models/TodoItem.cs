using System.Collections.Generic;

namespace ClawCode.Core.Models
{
    /// <summary>
    /// 单个 todo 项 —— 任务清单的一个条目,不可变值对象(覆盖式更新时整体替换)。
    /// </summary>
    /// <remarks>
    /// 字段语义:
    ///   - <see cref="Content"/>:祈使句形式描述任务(如 "Fix auth bug"),让 LLM 在每轮 reminder 里看到清晰的"目标"。
    ///   - <see cref="ActiveForm"/>:进行时形式(如 "Fixing auth bug"),用于 in_progress 状态的"正在做"展示。
    ///   - <see cref="Status"/>:必须是三选一字符串(<see cref="TodoStatuses.Pending"/> / <see cref="TodoStatuses.InProgress"/> /
    ///     <see cref="TodoStatuses.Completed"/>),不能是 enum —— LLM 通过 JSON 直接喂入,System.Text.Json 不能把字符串
    ///     "in_progress"(snake_case)自动映射成 C# 枚举 InProgress(PascalCase),用 string 透传最稳。
    ///     同一时间最多 1 个 in_progress(由 <c>TodoWriteTool</c> 校验)。
    /// <para>
    /// 不带 Id 字段(对标 Claude Code TodoWrite):LLM 每次传完整数组,工具做"覆盖式替换",不是按 id 局部更新。
    /// 这样设计简化了并发(整体替换,原子切换)+ LLM 决策(不用维护 id 映射)。
    /// </para>
    /// </remarks>
    /// <param name="Content">祈使句形式描述任务(如 "Fix auth bug")。</param>
    /// <param name="ActiveForm">进行时形式,执行期间显示(如 "Fixing auth bug")。</param>
    /// <param name="Status">三选一字符串:<c>"pending"</c> / <c>"in_progress"</c> / <c>"completed"</c>(详见 <see cref="TodoStatuses"/>)。</param>
    public sealed record TodoItem(
        string Content,
        string ActiveForm,
        string Status);

    /// <summary>
    /// todo 项的三种合法 status 字符串(对标 Claude Code TodoWrite 的 snake_case 约定)。
    /// </summary>
    /// <remarks>
    /// 为什么不用 C# enum:
    ///   - LLM 通过 JSON 把 status 喂进来(<c>"status": "in_progress"</c>),System.Text.Json 反序列化时
    ///     不能把 snake_case 字符串自动映射到 PascalCase 枚举值 —— 必须写自定义 JsonStringEnumConverter,或
    ///     把 LLM 训练成"写 PascalCase" —— 二者都不可靠。
    ///   - 直接用 string 字段透传最稳:<see cref="TodoItem.Status"/> 是 <c>string</c>,LLM 传啥收啥。
    ///
    /// 转换语义(由 LLM 维护,工具只校验不强制):
    ///   - <see cref="Pending"/>:还没开始
    ///   - <see cref="InProgress"/>:正在做 —— 同一时间**最多 1 个**(Claude Code 行为)<see cref="TodoWriteTool"/> 会拒绝多个 in_progress
    ///   - <see cref="Completed"/>:已完成 —— 一旦完成立刻标记,避免任务列表"挂着 in_progress 不动"
    /// </remarks>
    public static class TodoStatuses
    {
        /// <summary>未开始。</summary>
        public const string Pending = "pending";

        /// <summary>进行中 —— 同一时间只能有 1 个 todo 处于本状态。</summary>
        public const string InProgress = "in_progress";

        /// <summary>已完成。</summary>
        public const string Completed = "completed";

        private static readonly HashSet<string> _valid = new(StringComparer.Ordinal)
        {
            Pending,
            InProgress,
            Completed,
        };

        /// <summary>
        /// 校验字符串 status 是否是三个合法值之一 —— <see cref="TodoWriteTool"/> 拒绝一切其他值。
        /// 大小写敏感(Ordinal):LLM 故意写 "Pending"(PascalCase)会被拒绝,要求 snake_case。
        /// </summary>
        public static bool IsValid(string status) => _valid.Contains(status);
    }
}
