using ClawCode.Agents.Tools;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// BashPathExtractor 测试 —— 覆盖 ExtractAbsolutePaths + BuildGrantKey。
    /// 重点验证骨架指纹:`rm /etc/x` 与 `rm /etc/y` 应该有相同 grant key = `rm <PATH>`。
    /// </summary>
    public class BashPathExtractorTests
    {
        [Fact]
        public void ExtractAbsolutePaths_提取Unix路径()
        {
            var paths = BashPathExtractor.ExtractAbsolutePaths("cat /etc/passwd && echo done");
            Assert.Contains("/etc/passwd", paths);
        }

        [Fact]
        public void ExtractAbsolutePaths_提取Windows路径()
        {
            var paths = BashPathExtractor.ExtractAbsolutePaths(@"type C:\Windows\System32\drivers\etc\hosts");
            Assert.Contains(@"C:\Windows\System32\drivers\etc\hosts", paths);
        }

        [Fact]
        public void ExtractAbsolutePaths_排除URL()
        {
            var paths = BashPathExtractor.ExtractAbsolutePaths("curl https://example.com/api/foo").ToList();
            // 不应把 https://example.com/api/foo 当路径
            Assert.DoesNotContain("https://example.com/api/foo", paths);
            Assert.DoesNotContain("https://example.com", paths);
        }

        [Fact]
        public void ExtractAbsolutePaths_不含路径_返空()
        {
            var paths = BashPathExtractor.ExtractAbsolutePaths("ls -la").ToList();
            Assert.Empty(paths);
        }

        [Fact]
        public void BuildGrantKey_含路径_替换为PATH占位符()
        {
            var skeleton = BashPathExtractor.BuildGrantKey("rm /etc/passwd");
            Assert.Equal("rm <PATH>", skeleton);
        }

        [Fact]
        public void BuildGrantKey_同骨架不同路径_相同grantKey()
        {
            // 这是核心特性:批一次后第二条同骨架免问
            var k1 = BashPathExtractor.BuildGrantKey("rm /etc/x");
            var k2 = BashPathExtractor.BuildGrantKey("rm /etc/y");
            Assert.Equal(k1, k2);
            Assert.Equal("rm <PATH>", k1);
        }

        [Fact]
        public void BuildGrantKey_不同命令骨架_不同grantKey()
        {
            // rm 和 cat 是不同工具,grant key 必须区分
            var k1 = BashPathExtractor.BuildGrantKey("rm /etc/x");
            var k2 = BashPathExtractor.BuildGrantKey("cat /etc/x");
            Assert.NotEqual(k1, k2);
        }

        [Fact]
        public void BuildGrantKey_不含路径_原样返回()
        {
            Assert.Equal("ls -la", BashPathExtractor.BuildGrantKey("ls -la"));
            Assert.Equal("pwd", BashPathExtractor.BuildGrantKey("pwd"));
        }

        [Fact]
        public void BuildGrantKey_多个路径_全替换()
        {
            var skeleton = BashPathExtractor.BuildGrantKey("cp /etc/foo /tmp/bar");
            Assert.Equal("cp <PATH> <PATH>", skeleton);
        }

        [Fact]
        public void BuildGrantKey_长路径优先_避免短路径切断长路径()
        {
            // 命令含 /etc/foo 和 /etc/foo/bar
            //   长路径先替 → /etc/foo/bar 替成 <PATH> → 剩 /etc/foo 替成 <PATH>
            //   反之先替 /etc/foo 会破坏 /etc/foo/bar 的匹配
            var skeleton = BashPathExtractor.BuildGrantKey("cp /etc/foo /etc/foo/bar");
            Assert.Equal("cp <PATH> <PATH>", skeleton);
        }

        [Fact]
        public void BuildGrantKey_空命令_返空()
        {
            Assert.Equal("", BashPathExtractor.BuildGrantKey(""));
            Assert.Null(BashPathExtractor.BuildGrantKey(null!));
        }

        [Fact]
        public void BuildGrantKey_URL不替换()
        {
            // URL 不当路径替换(否则 curl http://x/y 会变成 curl <PATH>)
            var skeleton = BashPathExtractor.BuildGrantKey("curl https://example.com/api/foo");
            // URL 被排除 → skeleton 不含 <PATH>
            Assert.DoesNotContain("<PATH>", skeleton);
            Assert.Contains("https://example.com/api/foo", skeleton);
        }
    }
}