using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Host.Checkpoints
{
    /// <summary>
    /// 决策日志存储 -- 把一次 /checkpoint 的全部 DecisionRecorded 快照成 markdown 文件。
    /// 落盘到 <c>~/.clawcode/checkpoints/{sessionId}-{utc-timestamp}.md</c>。
    /// </summary>
    /// <remarks>
    /// 为什么**不复用 IMemoryStore**(明明 Phase C 设计说"复用 Phase B 模式"):
    ///   - IMemoryStore 的 WriteAsync 是**幂等合并**:同 (category, topic) 多次写会追加,不是覆盖
    ///   - /checkpoint 每次都是"新的一次快照",语义是"增"不是"并"
    ///   - 强塞进 IMemoryStore 得 hack topic(带毫秒时间戳)才能避免合并,反而把模式搅浑
    ///   - checkpoint 是纯决策日志(不参与 system prompt 索引,LLM 不会去读它),不需要 IMemoryStore
    ///     的 ReadAsync/ListIndex 能力
    /// 独立存储 = 简单 + 边界清晰:
    ///   - 文件名带时间戳,人类可读,grep 友好
    ///   - 不污染 ~/.clawcode/memory 索引
    ///   - Cleanup 是简单"删 N 天前的 .md 文件",不依赖 IMemoryStore 的 CleanupAsync
    ///
    /// 原子写:复用 Phase B 的 .tmp + Move 模式,防写到一半进程被强退导致 .md 损坏
    ///
    /// Phase 2:从 ClawCode.TUI.Checkpoints 迁到 ClawCode.Host.Checkpoints
    ///   BuiltHost 要暴露 CheckpointStore 给 TUI 用,Host 必须能引用此类型
    /// </remarks>
    public sealed class DecisionLogStore
    {
        private readonly string _checkpointDir;

        public DecisionLogStore(string checkpointDir)
        {
            _checkpointDir = checkpointDir;
            // 不在 ctor 强制创建目录 -- 第一次写时再创建,启动空目录不浪费 IO
        }

        /// <summary>
        /// 把决策快照写到磁盘。返回写入的文件路径(给 /checkpoint 命令打印用)。
        /// 失败不抛:包成字符串返回错误(跟 Phase B 风格一致,不挡 /checkpoint 主路径)
        /// </summary>
        /// <param name="sessionId">当前 session id,作为文件名前缀(同一会话多次 checkpoint 不互相覆盖)</param>
        /// <param name="decisions">本轮要快照的决策记录(TracePanel 缓冲里过滤出来的)</param>
        public string Write(string sessionId, IReadOnlyList<FrameworkEvent.DecisionRecorded> decisions, CancellationToken ct = default)
        {
            try
            {
                Directory.CreateDirectory(_checkpointDir);
                // 文件名:{sessionId 前 8 位}-{utc 时间戳}.md
                //   sessionId 前 8 位:足够人类区分 session,避免文件名前缀过长
                //   时间戳用 ISO basic 格式(2026-07-04T093015Z)替代冒号,Windows 文件名合法
                var safeSession = string.IsNullOrEmpty(sessionId) ? "unknown" : sessionId;
                if (safeSession.Length > 8) safeSession = safeSession[..8];
                var ts = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
                var fileName = $"{safeSession}-{ts}.md";
                var fullPath = Path.Combine(_checkpointDir, fileName);

                // 原子写:.tmp + Move -- Phase B 验证过,防强退导致 .md 损坏
                var tmpPath = fullPath + ".tmp";
                File.WriteAllText(tmpPath, RenderMarkdown(decisions), new UTF8Encoding(false));
                File.Move(tmpPath, fullPath, overwrite: true);
                return fullPath;
            }
            catch (Exception ex)
            {
                return $"[checkpoint 写盘失败: {ex.Message}]";
            }
        }

        /// <summary>
        /// 把决策列表格式化成 markdown。
        /// 每条决策一行:序号 + 时间 + 决策点 + 结果 + 耗时 + 上下文
        /// </summary>
        private static string RenderMarkdown(IReadOnlyList<FrameworkEvent.DecisionRecorded> decisions)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Decision Checkpoint");
            sb.AppendLine();
            sb.AppendLine($"- Generated: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"- Decisions: {decisions.Count}");
            sb.AppendLine();
            if (decisions.Count == 0)
            {
                sb.AppendLine("_No decision records in current session yet._");
                return sb.ToString();
            }
            sb.AppendLine("| # | Time (UTC) | Decision | Context | Outcome | Duration |");
            sb.AppendLine("|---|-----------|----------|---------|---------|----------|");
            for (var i = 0; i < decisions.Count; i++)
            {
                var d = decisions[i];
                sb.Append("| ").Append(i + 1)
                  .Append(" | ").Append(d.Timestamp.UtcDateTime.ToString("HH:mm:ss.fff"))
                  .Append(" | `").Append(EscapeMd(d.Decision)).Append('`')
                  .Append(" | ").Append(EscapeMd(d.Context))
                  .Append(" | ").Append(EscapeMd(d.Outcome))
                  .Append(" | ").Append(d.DurationMs).Append("ms")
                  .AppendLine(" |");
            }
            return sb.ToString();
        }

        // markdown 表格里 | / ` 是特殊字符,escape 掉防格式错乱
        //   长 context 截到 80 字符,表格不被撑爆
        private static string EscapeMd(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length > 80) s = s[..80] + "…";
            return s.Replace("|", "\\|").Replace("`", "\\`").Replace("\n", " ");
        }
    }
}