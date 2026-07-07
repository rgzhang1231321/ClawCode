using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Core.Memory
{
    /// <summary>
    /// 长期记忆存储接口 —— ClawCode 跨 session 保留"学到的东西"用。
    /// 由 Phase B 的 <see cref="ClawCode.Agents.Memory.FileSystemMemoryStore"/>
    /// 落地到 <c>~/.clawcode/memory/</c>。
    /// </summary>
    /// <remarks>
    /// 设计边界(ARCHITECTURE_EVOLUTION_PLAN.md Phase B):
    /// - 不做向量搜索 / embedding,用关键词 + 文件 mtime 排序(够用,等真不够再升级)
    /// - Category 用 string 而非 enum:用户可加新 category 而不改代码
    /// - WriteAsync 幂等:同一 (category, topic) 多次写入会合并,不是覆盖
    /// - CleanupAsync 由用户手动调(/cleanup 命令),不主动调度
    /// - 索引 + 懒加载架构:ListIndexAsync 给系统提示用,ReadAsync 给 LLM 工具用
    ///   完整 content 不进系统提示,避免污染对话上下文
    /// </remarks>
    public interface IMemoryStore
    {
        /// <summary>
        /// 写入一条记忆。同 (category, topic) 多次写入合并到同一文件,
        /// 保留历史时间戳,新 content 追加;Content 大小不强制限制(由 caller 自行把关)。
        /// </summary>
        /// <param name="category">分类(如 "sessions" / "user-prefs" / "project-notes")</param>
        /// <param name="topic">条目标识(同一 category 下唯一,等同文件名)</param>
        /// <param name="content">本次新增的文本</param>
        /// <param name="tags">可选标签(用于将来扩展过滤)</param>
        Task WriteAsync(
            string category,
            string topic,
            string content,
            IReadOnlyList<string>? tags = null,
            CancellationToken ct = default);

        /// <summary>
        /// 按关键词在指定 category 下查询最近 maxResults 条。
        /// 匹配维度:topic 文件名包含关键词,或 content 包含关键词(任一即可)。
        /// 排序:按 mtime 倒序(新的优先)。
        /// </summary>
        /// <param name="category">分类;空串/null = 全局搜(实现可选择支持)</param>
        /// <param name="query">关键词;空 = 返回该 category 下所有最近条目</param>
        /// <param name="maxResults">上限,默认 5,防止 context 撑爆</param>
        Task<IReadOnlyList<MemoryEntry>> QueryAsync(
            string category,
            string query,
            int maxResults = 5,
            CancellationToken ct = default);

        /// <summary>
        /// 精确读一个 (category, topic) 的完整内容(给 LLM 的 ReadMemory 工具用)。
        /// 不存在返回 null;存在返回完整 content(同 topic 多次 write 的 entries 已按时间戳拼接)。
        /// </summary>
        Task<MemoryEntry?> ReadAsync(
            string category,
            string topic,
            CancellationToken ct = default);

        /// <summary>
        /// 列出所有记忆条目的轻量索引(给系统提示构造用)。
        /// 不返回完整 content,只返回一行 hook(从 content 第一行截前 N 字)。
        /// 排序:按 UpdatedAt 倒序,最多 maxEntries 条。
        /// </summary>
        Task<IReadOnlyList<MemoryIndexEntry>> ListIndexAsync(
            int maxEntries = 50,
            CancellationToken ct = default);

        /// <summary>
        /// 清理早于 olderThanDays 的条目(基于 mtime)。
        /// 不主动调用 —— 由 /cleanup 命令或外部 cron 触发。
        /// </summary>
        Task CleanupAsync(int olderThanDays, CancellationToken ct = default);
    }

    /// <summary>
    /// 一条记忆的内容载体。读出的最小单元,也是 query 排序的单位。
    /// </summary>
    /// <param name="Category">分类</param>
    /// <param name="Topic">条目标识</param>
    /// <param name="Content">累积内容(同 topic 多次 write 会拼起来,带时间戳分隔)</param>
    /// <param name="CreatedAt">最近一次写入时间(用于排序和 cleanup)</param>
    /// <param name="Tags">标签(从多次 write 合并去重)</param>
    public sealed record MemoryEntry(
        string Category,
        string Topic,
        string Content,
        DateTime CreatedAt,
        IReadOnlyList<string> Tags);

    /// <summary>
    /// 索引条目 —— 给系统提示注入用,不含完整 content。
    /// </summary>
    /// <param name="Category">分类</param>
    /// <param name="Topic">条目标识</param>
    /// <param name="Hook">一行描述(从 content 第一行截前 N 字),给 LLM 判断是否需要 ReadMemory</param>
    /// <param name="UpdatedAt">最近更新时间(用于排序)</param>
    public sealed record MemoryIndexEntry(
        string Category,
        string Topic,
        string Hook,
        DateTime UpdatedAt);
}

