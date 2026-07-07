using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 简单行级 diff 渲染器 —— 给 Edit/Write 越界审批前的预览用。
    /// 输出 unified-diff 风格(简化版,不带行号 hunk header 的 @@ 计算):
    ///   --- a/path
    ///   +++ b/path
    ///   -old line
    ///   +new line
    ///    unchanged line
    /// </summary>
    /// <remarks>
    /// 设计要点:
    ///   - 行级 LCS,O(N*M) DP —— 文件大小 ≤500 行可接受,更大就截断
    ///   - 不做 token/字符级 diff(够 LLM/用户判断"改对了没"就行)
    ///   - 大文件保护:>500 行 → 只显示头 50 行 + [truncated] 提示,避免审批面板撑爆
    ///   - 路径 a/b 用相对路径(避免泄露绝对路径里的用户名等)
    /// </remarks>
    public static class DiffRenderer
    {
        // 大文件保护:超过 500 行的输入 → 截断
        private const int MaxInputLines = 500;
        // 截断时显示头多少行
        private const int TruncatedPreviewLines = 50;

        /// <summary>
        /// 生成 unified-diff 风格的字符串。oldContent/newContent 都按 \n 拆行。
        /// </summary>
        public static string MakeUnified(string? oldContent, string? newContent, string? path = null, int contextLines = 3)
        {
            var oldLines = SplitLines(oldContent);
            var newLines = SplitLines(newContent);

            // 大文件保护:输入超过阈值 → 截断 + 提示
            if (oldLines.Count > MaxInputLines || newLines.Count > MaxInputLines)
            {
                return BuildTruncatedPreview(oldLines, newLines, path);
            }

            var hunks = ComputeLcsDiff(oldLines, newLines, contextLines);
            return FormatUnified(hunks, path);
        }

        // =====================================================================
        // 拆行:空内容 → 0 行;末尾不带 \n 的最后一行也计入
        // =====================================================================
        private static List<string> SplitLines(string? content)
        {
            if (string.IsNullOrEmpty(content)) return new List<string>();
            // 跟 File.ReadAllLines 一致:不保留 trailing \n,空字符串→0 行
            var lines = new List<string>();
            var start = 0;
            for (var i = 0; i < content.Length; i++)
            {
                if (content[i] == '\n')
                {
                    // Windows \r\n:剥掉 \r
                    var end = i > 0 && content[i - 1] == '\r' ? i - 1 : i;
                    lines.Add(content.Substring(start, end - start));
                    start = i + 1;
                }
            }
            // 末尾不带 \n 的剩余
            if (start < content.Length)
            {
                var end = content.Length;
                if (end > 0 && content[end - 1] == '\r') end--;
                lines.Add(content.Substring(start, end - start));
            }
            return lines;
        }

        // =====================================================================
        // 行级 LCS DP —— O(N*M) 空间,够小文件用
        //   dp[i,j] = oldLines[0..i) 和 newLines[0..j) 的 LCS 长度
        //   回溯:dp[i-1,j-1]==dp[i,j] 且 oldLines[i-1]==newLines[j-1] → 相等
        //         否则 dp[i-1,j] > dp[i,j-1] → 删除 oldLines[i-1]
        //         否则 → 添加 newLines[j-1]
        // =====================================================================
        private static List<DiffLine> ComputeLcsDiff(List<string> oldLines, List<string> newLines, int contextLines)
        {
            var n = oldLines.Count;
            var m = newLines.Count;
            var dp = new int[n + 1, m + 1];
            for (var i = 1; i <= n; i++)
            {
                for (var j = 1; j <= m; j++)
                {
                    if (oldLines[i - 1] == newLines[j - 1])
                    {
                        dp[i, j] = dp[i - 1, j - 1] + 1;
                    }
                    else
                    {
                        dp[i, j] = Math.Max(dp[i - 1, j], dp[i, j - 1]);
                    }
                }
            }

            // 回溯 —— 从 (n, m) 往前,产生 (kind, line) 序列(逆序)
            var rawDiff = new List<DiffLine>();
            int ii = n, jj = m;
            while (ii > 0 || jj > 0)
            {
                if (ii > 0 && jj > 0 && oldLines[ii - 1] == newLines[jj - 1])
                {
                    rawDiff.Add(new DiffLine(DiffKind.Equal, oldLines[ii - 1]));
                    ii--; jj--;
                }
                else if (jj > 0 && (ii == 0 || dp[ii, jj - 1] >= dp[ii - 1, jj]))
                {
                    rawDiff.Add(new DiffLine(DiffKind.Added, newLines[jj - 1]));
                    jj--;
                }
                else
                {
                    rawDiff.Add(new DiffLine(DiffKind.Removed, oldLines[ii - 1]));
                    ii--;
                }
            }
            rawDiff.Reverse();

            // 加 context:每个 change 行前后各保留 contextLines 行 equal
            // 简化版:遍历 rawDiff,标记 change ± contextLines 的 equal 行
            if (contextLines <= 0)
            {
                // 不带 context:只保留 change 行
                var noContext = new List<DiffLine>(rawDiff.Count);
                foreach (var d in rawDiff)
                {
                    if (d.Kind != DiffKind.Equal) noContext.Add(d);
                }
                return noContext;
            }

            var keep = new bool[rawDiff.Count];
            // 正向扫:change 后的 contextLines 个 equal 标 keep
            var ctxLeft = 0;
            for (var i = 0; i < rawDiff.Count; i++)
            {
                if (rawDiff[i].Kind != DiffKind.Equal)
                {
                    keep[i] = true;
                    ctxLeft = contextLines;
                }
                else if (ctxLeft > 0)
                {
                    keep[i] = true;
                    ctxLeft--;
                }
            }
            // 反向扫:change 前的 contextLines 个 equal 标 keep
            ctxLeft = 0;
            for (var i = rawDiff.Count - 1; i >= 0; i--)
            {
                if (rawDiff[i].Kind != DiffKind.Equal)
                {
                    keep[i] = true;  // 已经标过,重复无影响
                    ctxLeft = contextLines;
                }
                else if (ctxLeft > 0)
                {
                    keep[i] = true;
                    ctxLeft--;
                }
            }
            var result = new List<DiffLine>(rawDiff.Count);
            for (var i = 0; i < rawDiff.Count; i++)
            {
                if (keep[i]) result.Add(rawDiff[i]);
            }
            return result;
        }

        // =====================================================================
        // 格式化:行首加 ' '/'-'/'+' + 文件头 ---/+++
        // =====================================================================
        private static string FormatUnified(List<DiffLine> hunks, string? path)
        {
            var sb = new StringBuilder();
            var label = string.IsNullOrEmpty(path) ? "file" : path;
            sb.AppendLine($"--- a/{label}");
            sb.AppendLine($"+++ b/{label}");
            foreach (var d in hunks)
            {
                var prefix = d.Kind switch
                {
                    DiffKind.Equal => " ",
                    DiffKind.Added => "+",
                    DiffKind.Removed => "-",
                    _ => " "
                };
                sb.AppendLine(prefix + d.Line);
            }
            return sb.ToString().TrimEnd();
        }

        // 大文件保护:展示头 N 行的 +/-,不展开完整 LCS
        private static string BuildTruncatedPreview(List<string> oldLines, List<string> newLines, string? path)
        {
            var sb = new StringBuilder();
            var label = string.IsNullOrEmpty(path) ? "file" : path;
            sb.AppendLine($"--- a/{label}");
            sb.AppendLine($"+++ b/{label}");
            // 头 N 行的简单对照(前 N 行的 old/new)
            var previewCount = Math.Min(TruncatedPreviewLines, Math.Max(oldLines.Count, newLines.Count));
            for (var i = 0; i < previewCount; i++)
            {
                var oldLine = i < oldLines.Count ? oldLines[i] : null;
                var newLine = i < newLines.Count ? newLines[i] : null;
                if (oldLine == newLine)
                {
                    sb.AppendLine(" " + (oldLine ?? ""));
                }
                else
                {
                    if (oldLine != null) sb.AppendLine("-" + oldLine);
                    if (newLine != null) sb.AppendLine("+" + newLine);
                }
            }
            sb.AppendLine("[truncated] file too large for inline diff");
            return sb.ToString().TrimEnd();
        }

        private enum DiffKind { Equal, Added, Removed }
        private sealed record DiffLine(DiffKind Kind, string Line);
    }
}
