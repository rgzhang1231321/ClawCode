using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Core.Subagent;

namespace ClawCode.Agents.Subagent
{
    /// <summary>
    /// Registry 内部使用的可变 task slot --
    /// <see cref="SubagentTaskRegistry"/> 的 ConcurrentDictionary 值类型,完整生命周期只在一个 entry 上。
    /// </summary>
    /// <remarks>
    /// 关键字段:
    ///   - <see cref="Lock"/>:所有 buffer 读写都必须 lock 这个对象(防跟 Task.Run continuation 竞态)。
    ///   - <see cref="Buffer"/> / <see cref="CharCount"/>:StringBuilder + 同步 char 计数(避免锁内 ToString 算长度)。
    ///     CharCount 在 lock 内 ++ / 读,跟 Buffer 严格同步。
    ///   - <see cref="Overflowed"/>:超 <c>MaxBufferChars</c> 后 true,新 append 被拒(不驱逐,LLM 看到完整截断前的部分)。
    ///   - <see cref="Cts"/>:用户调 Stop 的通道。不直接传进 SubagentHandle(factory 自己用 CreateLinkedTokenSource 包装)。
    ///   - <see cref="RunTask"/>:Task.Run 返回的 Task(== Task&lt;SubagentResult&gt;),用于 IsCompleted 查询 + DisposeAllAsync 等待。
    ///
    /// 为什么是 internal 而非 record:
    ///   字段大量 mutable(Buffer.Append, Status 切换, 时间戳填);
    ///   record 不可变不适合。只有 <see cref="SubagentTaskInfo"/> 是给 LLM 的快照,不可变 record 才对。
    /// </remarks>
    internal sealed class SubagentTaskEntry
    {
        /// <summary>1 MB cap,防止 Task digest 撑爆内存(粗略值:典型 subagent digest &lt; 10 KB,1 MB 留 100x)。</summary>
        public const int MaxBufferChars = 1_048_576;

        /// <summary>6 字符 base36 charset(0-9 a-z) -- 36^6 ≈ 21 亿组合,场景内碰撞概率几乎为 0。</summary>
        public const string Base36Alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";

        public string TaskId { get; }
        public string Description { get; }
        public string Prompt { get; }

        // 状态 + 时间戳 -- 所有 mutator 都 lock(Lock)
        public string Status { get; set; }
        public DateTimeOffset CreatedAt { get; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public int Iterations { get; set; }
        public bool Overflowed { get; set; }

        // buffer 三件套 -- 严格 lock 内访问
        public StringBuilder Buffer { get; } = new();
        public int CharCount { get; set; }
        public readonly object Lock = new();

        // 取消 + 真跑着的 Task
        public CancellationTokenSource Cts { get; }
        public Task<SubagentResult> RunTask { get; set; } = null!;

        // SubagentLaunchTool 在 Launch 时把 appendOutput callback 写进来,Launch 后改不动
        //   Task.Run continuation 调 entry.AppendUser(...) 把 status / digest 追加到 buffer
        public Action<string> AppendOutput { get; set; } = _ => { };

        public SubagentTaskEntry(string taskId, string description, string prompt, CancellationTokenSource cts)
        {
            TaskId = taskId ?? throw new ArgumentNullException(nameof(taskId));
            Description = description ?? string.Empty;
            Prompt = prompt ?? string.Empty;
            Cts = cts ?? throw new ArgumentNullException(nameof(cts));
            Status = SubagentTaskStatus.Pending;
            CreatedAt = DateTimeOffset.UtcNow;
        }

        /// <summary>
        /// lock 内 append 文本到 buffer;超 cap 标 Overflowed=true 并拒绝后续 append。
        /// 不驱逐已写入内容 -- LLM 看到"cap 之前的完整 digest"。
        /// </summary>
        public void Append(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            lock (Lock)
            {
                if (Overflowed) return;
                int projected = CharCount + text.Length;
                if (projected > MaxBufferChars)
                {
                    int allowed = MaxBufferChars - CharCount;
                    if (allowed > 0)
                    {
                        Buffer.Append(text, 0, allowed);
                        CharCount += allowed;
                    }
                    Overflowed = true;
                    // 不再 append -- 留 Overflowed=true 给 Output 工具做 "truncated" 提示
                    return;
                }
                Buffer.Append(text);
                CharCount = projected;
            }
        }
    }
}
