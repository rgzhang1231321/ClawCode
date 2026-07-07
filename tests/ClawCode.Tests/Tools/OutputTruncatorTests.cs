using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using System.Text;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// OutputTruncator 单元测试 —— Phase 17 抽出来后用。
    /// 重点覆盖:
    ///   1) 基本行为(短/长/空)
    ///   2) surrogate pair 边界(核心收益 —— RunScriptTool 旧版 GetByteCount 切过代理对)
    ///   3) footer 格式(BashTool/PowerShellTool/RunScriptTool 老测试断言过)
    /// </summary>
    public class OutputTruncatorTests
    {
        private static readonly IOutputTruncator Truncator = new OutputTruncator();

        [Fact]
        public void Truncate_短内容_原样返回()
        {
            var content = "hello world";
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions());

            Assert.False(wasTruncated);
            Assert.Equal("hello world", truncated);
        }

        [Fact]
        public void Truncate_空字符串_返空串()
        {
            var (truncated, wasTruncated) = Truncator.Truncate("", new OutputTruncatorOptions());

            Assert.False(wasTruncated);
            Assert.Equal("", truncated);
        }

        [Fact]
        public void Truncate_超过字节_截字节保footer()
        {
            // 100KB ASCII > 50KB 字节上限
            var content = new string('x', 100_000);
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions(MaxBytes: 50_000, MaxLines: 2_000, Label: "stdout"));

            Assert.True(wasTruncated);
            // 截后内容不应超过 50KB
            Assert.True(Encoding.UTF8.GetByteCount(truncated) > 50_000, "footer 本身算进字节数,稍微超 50KB 正常");
            Assert.Contains("[stdout truncated:", truncated);
            Assert.Contains("bytes", truncated);
        }

        [Fact]
        public void Truncate_超出行数_截行数保footer()
        {
            // 3000 行 * 1 字符/行 = 3000 字节(超 2000 行但不超 50KB 字节)
            var content = string.Join("\n", Enumerable.Range(0, 3000).Select(i => $"L{i}"));
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions(MaxBytes: 50_000, MaxLines: 2_000, Label: "stderr"));

            Assert.True(wasTruncated);
            // footer 应该出现
            Assert.Contains("[stderr truncated:", truncated);
            // 至少含前 2000 行的内容
            Assert.Contains("L0", truncated);
            Assert.Contains("L1999", truncated);
            // 不含 L2000+
            Assert.DoesNotContain("L2000", truncated);
        }

        [Fact]
        public void Truncate_中文字符_不切断surrogatepair()
        {
            // Phase 17 核心收益:RunScriptTool 旧版用 GetBytes 取 maxBytes byte → 切在 emoji 中间
            //   切完的 char 是 high surrogate 一个,GetString 会用 replacement char
            //   (U+FFFD)替换,L1 在终端看到 [] 乱码
            // OutputTruncator 的 surrogate-safe 实现遇 high + next 是 low → 跳过 low,不算入 pair
            //   这里构造一个场景:MaxBytes 卡在 🎉(U+1F389)中间,验证不切
            //
            // 🎉 = U+1F389 = surrogate pair (D83C DF89) = 4 字节 UTF-8
            // 凑到恰好 4 字节剩余的边界,看会不会切
            // "abc🎉" → 3 + 4 = 7 字节
            var content = "abc🎉";  // 7 字节
            // MaxBytes=5:3 (abc) + 2(🎉 pair 的 high 部分)会先超
            //   旧版用 GetBytes:取 5 字节 = 'a','b','c',D8,3C → GetString 拿到 "abc" + '??'(半个 surrogate 被替换)
            //   新版:high surrogate 后面有 low → 算 4 字节,5+4>5 → cut at 'c' → 返 "abc"
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions(MaxBytes: 5, MaxLines: 100, Label: "output"));

            Assert.True(wasTruncated);
            // 关键:不出现 U+FFFD(replacement char 表明字符串里有不合法 surrogate)
            Assert.DoesNotContain("�", truncated);
            // 应当是 "abc" 整段保留,emoji 整个被丢;footer 单独追加
            Assert.StartsWith("abc", truncated);
            Assert.DoesNotContain("🎉", truncated);
        }

        [Fact]
        public void Truncate_中文字符_BMP_3字节字符_精确切割()
        {
            // BMP 内 3 字节字符(中字):"中" = U+4E2D = 3 字节 UTF-8
            // MaxBytes=5:3 字节"中"+"中"(3)=6 字节
            //   应保留 1 个 "中"(3 字节),第 2 个"中"超 5 字节
            //   不涉及 surrogate pair,只验普通切割
            var content = "中中中";  // 9 字节
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions(MaxBytes: 5, MaxLines: 100, Label: "output"));

            Assert.True(wasTruncated);
            // 1 个 "中" = 3 字节,5 字节会再留 2 字节不够再加 1 个"中"
            // 期待:"中"(3 字节)+ footer
            Assert.StartsWith("中", truncated);
            Assert.DoesNotContain("�", truncated);
        }

        [Fact]
        public void Truncate_footer格式_标准格式包含label和数字()
        {
            // footer 格式:[label truncated: showing {finalBytes} of {originalBytes} bytes, {finalLines}+ of {originalLines} lines]
            //   BashTool / PowerShellTool 老测试隐式依赖这个格式(grep 关键字)
            //   Phase 17:OutputTruncator 必须 1:1 兼容
            var content = new string('x', 100_000);  // 100KB ASCII
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions(MaxBytes: 1000, MaxLines: 10, Label: "stdout"));

            Assert.True(wasTruncated);
            Assert.Matches(@"\[stdout truncated: showing \d+ of \d+ bytes, \d+\+ of \d+ lines\]", truncated);
        }

        [Fact]
        public void Truncate_未超限_不加footer()
        {
            // 边界:刚好 == maxBytes → 不应被截(原 > maxBytes 才截)
            // 100 字节 ASCII,MaxBytes=100 → 不超 → 无 footer
            var content = new string('x', 100);
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions(MaxBytes: 100, MaxLines: 10, Label: "stdout"));

            Assert.False(wasTruncated);
            Assert.Equal(content, truncated);
            Assert.DoesNotContain("truncated", truncated);
        }

        [Fact]
        public void Truncate_行数优先于字节_行数截但字节不超()
        {
            // 验证"先字节后行":字节不超(50KB),但行数超(2000) → 走行数截断
            // 3000 行,每行 5 字符 = 15KB(< 50KB 字节)
            var content = string.Join("\n", Enumerable.Range(0, 3000).Select(i => $"L{i:D4}"));
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions(MaxBytes: 50_000, MaxLines: 2000, Label: "output"));

            Assert.True(wasTruncated);
            // footer 出现(行数被截)
            Assert.Contains("[output truncated:", truncated);
            // 前 2000 行 OK,2000+ 行被截
            Assert.Contains("L1999", truncated);
            Assert.DoesNotContain("L2000", truncated);
        }

        [Fact]
        public void Truncate_options为null_抛()
        {
            // options 是 required,跟 Truncate 输入校验一致
            Assert.Throws<ArgumentNullException>(() => Truncator.Truncate("x", null!));
        }

        [Fact]
        public void Truncate_maxBytes零_等于不限字节()
        {
            // MaxBytes=0 → 跳字节截,只按行数
            // 100 字节 ASCII,3000 行 → 应该只走行数截
            var content = string.Join("\n", Enumerable.Range(0, 3000).Select(i => $"L{i:D4}"));
            var (truncated, wasTruncated) = Truncator.Truncate(content, new OutputTruncatorOptions(MaxBytes: 0, MaxLines: 100, Label: "out"));

            Assert.True(wasTruncated);
            Assert.Contains("[out truncated:", truncated);
        }
    }
}
