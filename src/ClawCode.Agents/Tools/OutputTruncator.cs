using ClawCode.Core.Interfaces;
using System;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 截断器默认实现 —— 跟 Phase 6 BashTool 的 TruncateStream 行为等价,surrogate-safe。
    /// 抽出来的动机:
    ///   1) BashTool / PowerShellTool / RunScriptTool 各自抄一份,代码漂移风险
    ///   2) RunScriptTool 的旧版 GetByteCount + GetBytes 切 surrogate pair 不稳,共享这份后自动修
    ///   3) 未来如果要改上限(从 50KB 提到 100KB)、加策略(按 mime 截、按结构截)改一处就行
    ///
    /// 设计:
    ///   - 纯字符处理,无 stream / async(调用方都是内部同步)
    ///   - 64K 项 Utf8ByteCount 查表,O(1) 无分配
    ///   - surrogate pair 4 字节特殊处理(查表算 3+3=6,真值 4)
    ///   - 行截断用 \n 定位 + Substring,避免 Split 分配
    ///   - footer 格式跟 BashTool 一致,LLM 兼容
    /// </summary>
    public sealed class OutputTruncator : IOutputTruncator
    {
        // BMP 字符的 UTF-8 字节数查表:char 0-65535 → 1/2/3 字节
        //   surrogate pair(0xD800-0xDFFF)按 3 字节占位,真 astral char 走下面的 pair 分支修正成 4
        //   静态 ctor 一次性算 64K 项,后续 O(1) 查表无分配
        //   替代每字符 Encoding.UTF8.GetByteCount(ch.ToString()) 的 50K 次 string 分配
        private static readonly int[] Utf8ByteCount = BuildUtf8ByteCount();

        private static int[] BuildUtf8ByteCount()
        {
            var table = new int[65536];
            for (var i = 0; i < 65536; i++)
            {
                // 0-0x7F:1 字节 ASCII
                // 0x80-0x7FF:2 字节
                // 0x800-0xFFFF:3 字节(surrogate 也按 3 算,真 astral char 走下面的 pair 分支)
                table[i] = i < 0x80 ? 1 : i < 0x800 ? 2 : 3;
            }
            return table;
        }

        public (string Truncated, bool WasTruncated) Truncate(string content, OutputTruncatorOptions options)
        {
            if (string.IsNullOrEmpty(content))
            {
                return (content, false);
            }
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            var maxBytes = Math.Max(0, options.MaxBytes);
            var maxLines = Math.Max(0, options.MaxLines);
            var label = string.IsNullOrEmpty(options.Label) ? "output" : options.Label;

            // 原始字节数 + 原始行数一次遍历算完,避免 Split + GetByteCount 两次 O(n) 分配
            //   顺便:行数 = 1 + 出现的 \n 个数(空串也是 1 行,但上面已经 return,这里至少 1 字符)
            var originalBytes = 0;
            var originalLines = 1;
            foreach (var ch in content)
            {
                originalBytes += Utf8ByteCount[ch];
                if (ch == '\n') originalLines++;
            }

            // (a) 字节截断 —— 累加到 maxBytes 停,记录截断位置的 char index
            //    截字节时不能切断 surrogate pair:遇 high surrogate 且下一字符会超 maxBytes → 提前停
            var truncated = content;
            if (maxBytes > 0 && originalBytes > maxBytes)
            {
                var currentBytes = 0;
                var cutCharIndex = content.Length;
                for (var i = 0; i < content.Length; i++)
                {
                    var ch = content[i];
                    var chBytes = Utf8ByteCount[ch];
                    // high surrogate (0xD800-0xDBFF) 配对 low surrogate (0xDC00-0xDFFF) 共 4 字节
                    //   查表算 3+3=6 是错的,真值是 4 → 单独算
                    if (char.IsHighSurrogate(ch) && i + 1 < content.Length && char.IsLowSurrogate(content[i + 1]))
                    {
                        chBytes = 4;
                    }
                    if (currentBytes + chBytes > maxBytes)
                    {
                        cutCharIndex = i;
                        break;
                    }
                    currentBytes += chBytes;
                    if (chBytes == 4) i++;  // 跳过 low surrogate
                }
                truncated = content[..cutCharIndex];
            }

            // (b) 行数截断 —— 找到第 maxLines 个 \n 的位置,Substring 一次
            //    不用 Split 分配 string[] + Join:直接定位行边界 Substring
            if (maxLines > 0 && originalLines > maxLines)
            {
                var linesSeen = 1;  // 已遇到的 \n 数 + 1 = 当前行号
                for (var i = 0; i < truncated.Length; i++)
                {
                    if (truncated[i] == '\n')
                    {
                        linesSeen++;
                        if (linesSeen == maxLines + 1)
                        {
                            // 第 maxLines 行的末尾(\n 位置)就是要截断的点
                            //   保留 [0, i) 不含第 maxLines+1 行的内容
                            truncated = truncated[..i];
                            break;
                        }
                    }
                }
            }

            // (c) 算最终是否被截 —— 直接用长度比较,不重新算字节数/行数
            var wasTruncated = truncated.Length < content.Length;
            if (wasTruncated)
            {
                // 重新算 finalBytes/finalLines 只在要打印 footer 时做(已经截断的串通常较短)
                var finalBytes = 0;
                var finalLines = 1;
                foreach (var ch in truncated)
                {
                    finalBytes += Utf8ByteCount[ch];
                    if (ch == '\n') finalLines++;
                }
                var sb = new StringBuilder();
                sb.Append('\n');
                sb.Append('[').Append(label).Append(" truncated: showing ");
                sb.Append(finalBytes).Append(" of ").Append(originalBytes).Append(" bytes, ");
                sb.Append(finalLines).Append("+ of ").Append(originalLines).Append(" lines]");
                truncated += sb.ToString();
            }
            return (truncated, wasTruncated);
        }
    }
}
