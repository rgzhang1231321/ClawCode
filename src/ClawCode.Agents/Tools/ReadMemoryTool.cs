using ClawCode.Core.Memory;
using System;
using System.ComponentModel;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 长期记忆读取工具 —— 让 LLM 按需从 <see cref="IMemoryStore"/> 加载完整记忆内容。
    /// 配合系统提示里的"长期记忆索引"段使用:
    ///   - 索引只列一行 hook(类 git commit subject),让 LLM 判断是否相关
    ///   - 命中 → LLM 调本工具读完整 content
    ///   - 不命中 → 不调,token 零消耗
    /// </summary>
    /// <remarks>
    /// 为什么不直接把所有 memory content 塞进系统提示:
    ///   - 50 条记忆 × 1KB = 50KB,每次请求都重复传,token 浪费
    ///   - 大部分记忆跟当前任务无关,塞进去反而干扰 LLM 注意力
    ///   - 索引 + 懒加载:索引 ~1.5KB 常驻,按需加载才付 token
    ///
    /// 安全:
    ///   - 不需要 workspace 越界检查(操作的是受控的 memory 目录,不碰文件系统)
    ///   - 不需要 approval(LLM 读 memory 是 framework 内部能力,用户已经隐式同意)
    ///   - 越界 category/topic 由 IMemoryStore.ReadAsync 校验并抛
    /// </remarks>
    public sealed class ReadMemoryTool
    {
        private readonly IMemoryStore _memory;

        public ReadMemoryTool(IMemoryStore memory)
        {
            _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        }

        [Description("Read the full content of a long-term memory entry identified by (category, topic). " +
            "Use this when the memory index in your system prompt suggests an entry is relevant to the current task. " +
            "Returns the entry's full accumulated content (multiple writes are concatenated with timestamps).")]
        public async Task<string> ReadMemoryAsync(
            [Description("Memory category, e.g. 'sessions' (auto-written session summaries), 'user-prefs' (user preferences), 'project-notes' (project knowledge).")]
            string category,
            [Description("Memory topic — the unique identifier within a category. For 'sessions' it's a session id; for 'user-prefs' / 'project-notes' it's a user-chosen name.")]
            string topic,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(category))
            {
                return "[Error] ReadMemory requires a non-empty 'category' argument. " +
                       "Check the memory index in your system prompt for available entries.";
            }
            if (string.IsNullOrWhiteSpace(topic))
            {
                return "[Error] ReadMemory requires a non-empty 'topic' argument. " +
                       "The topic is the identifier after the slash in the memory index (e.g. for 'sessions/abc123' use topic='abc123').";
            }
            try
            {
                var entry = await _memory.ReadAsync(category, topic, cancellationToken).ConfigureAwait(false);
                if (entry is null)
                {
                    return $"[Memory Not Found] No entry at {category}/{topic}. " +
                           $"The index in your system prompt may be stale; list it again to see current entries.";
                }
                // 格式:头部(category/topic + tags)+ 完整 content
                //   LLM 读到的就是结构化文本,不用再解析
                var tagsStr = entry.Tags.Count > 0 ? $" [tags: {string.Join(", ", entry.Tags)}]" : "";
                return $"Memory: {entry.Category}/{entry.Topic}{tagsStr}\n" +
                       $"Updated(UTC): {entry.CreatedAt:O}\n" +
                       $"---\n" +
                       entry.Content;
            }
            catch (ArgumentException ex)
            {
                return $"[Invalid Argument] {ex.Message}";
            }
        }
    }
}
