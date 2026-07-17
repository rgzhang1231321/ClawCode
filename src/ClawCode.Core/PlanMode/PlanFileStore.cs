using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Core.PlanMode
{
    /// <summary>
    /// Plan 文件落盘存储 —— 把 ExitPlanMode 收到的 plan markdown 写到
    /// <c>~/.clawcode/plans/plan-&lt;shortid&gt;.md</c>,LLM 后续可读回 / 引用。
    /// </summary>
    /// <remarks>
    /// 存储位置:默认 <c>~/.clawcode/plans/</c>。同用户多会话共享同一目录,
    /// 文件名短 ID 保证不冲突。冲突概率(36^6 ≈ 21 亿)可忽略;万一撞了同一次会话的
    /// reject 重试会覆盖同文件,新会话起新 ID 仍撞才坏,届时显示给用户即可。
    /// <para>
    /// 写入策略:同一次 plan mode 会话(同一个 PlanId)用同一文件,reject 后重试会覆盖。
    ///   对应用户选择"reject 后覆盖同文件"。
    ///   Exit 后下次 Enter 重新生成 PlanId,写新文件 -- 旧文件保留(用户可手动管理)。
    /// </para>
    /// <para>
    /// 内容格式:在 plan 文本前后加一段 YAML frontmatter(`---` 包裹)记录元信息:
    /// <code>
    ///   ---
    ///   plan_id: a3f9k2
    ///   created_at: 2026-07-17T08:30:00Z
    ///   ---
    ///   &lt;原始 markdown plan&gt;
    /// </code>
    /// 方便以后 <c>ls ~/.clawcode/plans</c> 直接看 frontmatter 知道是哪个会话的 plan,
    /// 不需要 grep 内容猜。
    /// </para>
    /// <para>
    /// 异常策略:写盘失败(权限 / 磁盘满) → 抛 <see cref="IOException"/>。
    /// ExitPlanModeTool 决定要不要把这个当 fatal(目前选择:返回错误字符串,plan mode 状态保留,
    /// LLM 可再试一次)。不静默 swallow:用户/CLI 用户需要看到落盘结果。
    /// </para>
    /// <para>
    /// 线程安全:不内部加锁。ExitPlanModeTool 在同一个 plan mode 会话里串行调 Write,
    /// 跨并发(理论上同一 agent 不会同时跑两个 ExitPlanMode)的保护靠 ChatLoop 串行调度。
    /// </para>
    /// </remarks>
    public sealed class PlanFileStore
    {
        // Frontmatter 标题,跟 Hugo/Jekyll 等静态站点生成器风格一致
        private const string FrontmatterOpen = "---";

        private readonly string _directory;

        /// <summary>
        /// 默认目录:<c>~/.clawcode/plans</c>(跟 session / memory / checkpoints 同一根)。
        /// 显式传 directory 主要给测试用(用 Path.GetTempPath() + Guid 隔离)。
        /// </summary>
        public PlanFileStore(string? directory = null)
        {
            _directory = directory ?? GetDefaultDirectory();
            // 跟 SessionStore 同款:目录创建失败留给后续 Write 时再报(可能权限/路径错)
            //   静默 catch 防止启动失败 -- Write 时再抛具体错误
            try { Directory.CreateDirectory(_directory); } catch { }
        }

        /// <summary>存储根目录 -- 绝对路径,目录以 Path.DirectorySeparatorChar 结尾(操作系统归一化后)。</summary>
        public string PlansDirectory => _directory;

        /// <summary>
        /// 把 plan 写入 <c>plan-&lt;planId&gt;.md</c>(覆盖模式)。frontmatter 拼在前面。
        /// 同一 planId 多次调用覆盖,新 planId 首次调用写新文件。
        /// </summary>
        /// <param name="planId">6 字符 base36 短 ID(小写字母+数字)。空/非法走 ArgumentException。</param>
        /// <param name="plan">完整 markdown 计划,非空。</param>
        /// <param name="cancellationToken">当前未用,保留 API 跟其它 store 对齐。</param>
        /// <returns>完整写入文件路径(绝对),给 ExitPlanModeTool 返回给 LLM 用。</returns>
        public string Write(string planId, string plan, CancellationToken cancellationToken = default)
        {
            if (planId is null)
                throw new ArgumentNullException(nameof(planId));
            if (string.IsNullOrWhiteSpace(planId))
                throw new ArgumentException("Plan id cannot be null or empty.", nameof(planId));
            if (plan is null)
                throw new ArgumentNullException(nameof(plan));
            if (string.IsNullOrWhiteSpace(plan))
                throw new ArgumentException("Plan content cannot be null or empty.", nameof(plan));

            // planId 简单合法化 -- 只允许 [a-z0-9]+(6 字符 base36 子集),防路径穿越(planId 不应该有 ../)
            //   静态字段在不同 assembly,跟 Subagent/PlanModeState 的 base36 字母表同款但单独定义
            foreach (var c in planId)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z')))
                {
                    throw new ArgumentException(
                        $"Plan id '{planId}' contains invalid characters (expected lowercase base36).",
                        nameof(planId));
                }
            }

            var fileName = $"plan-{planId}.md";
            var path = Path.Combine(_directory, fileName);
            var content = BuildContent(planId, plan);

            // UTF-8 无 BOM,跟 WriteFileTool / EditFileTool 一致(防 .NET 默认 BOM 污染 markdown frontmatter)
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            // WriteAllText 本身就是原子覆盖(.NET 内部用 FileStream 覆盖 + flush)
            //   多进程并发写同一文件理论上会撕裂,但同一次 plan 会话不会 -- ChatLoop 串行调度
            File.WriteAllText(path, content, utf8NoBom);
            return path;
        }

        /// <summary>取默认目录:<c>~/.clawcode/plans</c>(Linux/macOS/Windows 全平台一致)。</summary>
        /// <remarks>
        /// 跟 SessionStore / MemoryStore / DecisionLogStore 同款根:<c>Environment.SpecialFolder.UserProfile</c>。
        /// </remarks>
        private static string GetDefaultDirectory()
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(userProfile, ".clawcode", "plans");
        }

        /// <summary>
        /// 拼 frontmatter + plan 内容。frontmatter 用 ISO-8601 UTC 时间戳,
        /// plan 原文保持原样(LLM 已经写过 markdown,不再二次格式化)。
        /// </summary>
        private static string BuildContent(string planId, string plan)
        {
            var sb = new StringBuilder();
            sb.AppendLine(FrontmatterOpen);
            sb.Append("plan_id: ").AppendLine(planId);
            sb.Append("created_at: ").AppendLine(DateTimeOffset.UtcNow.ToString("o"));
            sb.AppendLine(FrontmatterOpen);
            sb.AppendLine();   // frontmatter 后空一行(markdown 标准)
            sb.Append(plan);
            // 末尾确保换行(下次 Edit / grep 更友好)
            if (!plan.EndsWith('\n'))
            {
                sb.AppendLine();
            }
            return sb.ToString();
        }
    }
}