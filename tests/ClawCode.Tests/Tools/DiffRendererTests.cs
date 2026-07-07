using ClawCode.Agents.Tools;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// DiffRenderer 测试 —— 覆盖基本 diff 输出、空 diff、大文件保护、contextLines 控制。
    /// </summary>
    public class DiffRendererTests
    {
        [Fact]
        public void 相同内容_只显示header无变化行()
        {
            var diff = DiffRenderer.MakeUnified("hello\nworld\n", "hello\nworld\n");
            Assert.Contains("--- a/", diff);
            Assert.Contains("+++ b/", diff);
            // 内容完全相同时 LCS 全 equal,没有 change → 不保留 context,只输出 header
            Assert.DoesNotContain("-hello", diff);
            Assert.DoesNotContain("+hello", diff);
            Assert.DoesNotContain("-world", diff);
            Assert.DoesNotContain("+world", diff);
        }

        [Fact]
        public void 单行替换_显示删除和添加()
        {
            var diff = DiffRenderer.MakeUnified("line1\nline2\nline3\n", "line1\nLINE2\nline3\n", "test.txt");
            Assert.Contains("--- a/test.txt", diff);
            Assert.Contains("+++ b/test.txt", diff);
            Assert.Contains("-line2", diff);
            Assert.Contains("+LINE2", diff);
        }

        [Fact]
        public void 旧内容为空_全部添加()
        {
            var diff = DiffRenderer.MakeUnified("", "new line 1\nnew line 2\n", "new.txt");
            Assert.Contains("+++ b/new.txt", diff);
            Assert.Contains("+new line 1", diff);
            Assert.Contains("+new line 2", diff);
        }

        [Fact]
        public void 新内容为空_全部删除()
        {
            var diff = DiffRenderer.MakeUnified("old line\n", "", "del.txt");
            Assert.Contains("--- a/del.txt", diff);
            Assert.Contains("-old line", diff);
        }

        [Fact]
        public void 大文件_走truncatedPreview()
        {
            // 600 行内容 → 触发 MaxInputLines=500 阈值
            var oldContent = string.Join("\n", Enumerable.Range(0, 600).Select(i => $"old {i}"));
            var newContent = string.Join("\n", Enumerable.Range(0, 600).Select(i => $"new {i}"));
            var diff = DiffRenderer.MakeUnified(oldContent, newContent, "big.txt");

            // 大文件走截断路径
            Assert.Contains("[truncated]", diff);
            // 不应该展开完整 LCS
            Assert.DoesNotContain("-old 599", diff);
        }

        [Fact]
        public void contextLines0_不带context_只显示变更()
        {
            var diff = DiffRenderer.MakeUnified(
                "same1\nsame2\nCHANGED\nsame4\nsame5\n",
                "same1\nsame2\nNEW\nsame4\nsame5\n",
                path: null, contextLines: 0);
            // contextLines=0 → 不显示 equal 行,只显示 +/- 行
            Assert.Contains("-CHANGED", diff);
            Assert.Contains("+NEW", diff);
            Assert.DoesNotContain(" same1", diff);
            Assert.DoesNotContain(" same4", diff);
        }

        [Fact]
        public void Windows换行符_被正确处理()
        {
            // \r\n 行结尾 → SplitLines 应该剥掉 \r(让 diff 干净)
            var diff = DiffRenderer.MakeUnified("a\r\nb\r\n", "a\r\nB\r\n", "crlf.txt");
            Assert.Contains("-b", diff);
            Assert.Contains("+B", diff);
            // diff 文本的换行是 Environment.NewLine(Win=\r\n, Linux=\n),用 Split 不靠谱
            //   直接看每行的"内容部分"是否含 \r
            //   FormatUnified 加的 prefix(' '/'+'/'-'/无)是 1 字符;行内容本身绝不能有 \r
            foreach (var line in diff.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                // 允许行末的换行被剥掉,但行内不能有 \r
                var contentPart = line.Length > 1 ? line[1..] : line;
                Assert.False(contentPart.Contains('\r'), $"行内容不应残留 \\r: '{line}'");
            }
        }

        [Fact]
        public void 末尾无换行_最后一行也计入()
        {
            var diff = DiffRenderer.MakeUnified("a\nb", "a\nB", "notrail.txt");
            Assert.Contains("-b", diff);
            Assert.Contains("+B", diff);
        }
    }
}