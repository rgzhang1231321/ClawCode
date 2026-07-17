using ClawCode.Core.PlanMode;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace ClawCode.Tests.PlanMode
{
    /// <summary>
    /// PlanFileStore 测试 -- Phase 26.5 验证清单。
    /// 覆盖 Write / frontmatter 格式 / PlanId 合法化 / 覆盖行为 / 目录创建。
    /// </summary>
    public class PlanFileStoreTests
    {
        [Fact]
        public void Write_合法PlanId_落盘成功且返回完整路径()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);

                var path = store.Write("a3f9k2", "# Plan\n\ndo A B C");

                var expected = Path.Combine(dir, "plan-a3f9k2.md");
                Assert.Equal(expected, path);
                Assert.True(File.Exists(expected));
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void Write_文件内容包含Frontmatter跟Plan原文()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);
                var planText = "# My Plan\n\nstep 1\nstep 2";

                store.Write("xyz012", planText);

                var path = Path.Combine(dir, "plan-xyz012.md");
                var content = File.ReadAllText(path);
                Assert.Contains("---", content);
                Assert.Contains("plan_id: xyz012", content);
                Assert.Contains("created_at:", content);
                Assert.Contains(planText, content);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void Write_Plan末尾无换行时自动补换行()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);

                store.Write("aaa111", "plan without trailing newline");

                var content = File.ReadAllText(Path.Combine(dir, "plan-aaa111.md"));
                Assert.EndsWith(Environment.NewLine, content);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void Write_Plan末尾有换行时不重复添加()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);

                store.Write("aaa111", "plan with trailing newline\n");

                var content = File.ReadAllText(Path.Combine(dir, "plan-aaa111.md"));
                // 不应出现连续两个换行(plan 自己带一个 + 自动补一个)
                Assert.DoesNotContain("\n\n\n", content);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void Write_同PlanId覆盖_只保留最新内容()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);

                store.Write("aaa111", "version 1");
                store.Write("aaa111", "version 2 longer content");

                var path = Path.Combine(dir, "plan-aaa111.md");
                var files = Directory.GetFiles(dir, "plan-*.md");
                Assert.Single(files);
                var content = File.ReadAllText(path);
                Assert.Contains("version 2 longer content", content);
                Assert.DoesNotContain("version 1\"", content);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void Write_非法PlanId抛ArgumentException()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);

                // 含大写 / 含特殊字符 / 路径穿越 / 空 -- PlanFileStore 只过滤字符(防路径穿越),
                //   不限制长度(长度策略由 PlanModeState 自己定)
                Assert.Throws<ArgumentException>(() => store.Write("ABC123", "plan"));
                Assert.Throws<ArgumentException>(() => store.Write("../etc", "plan"));
                Assert.Throws<ArgumentException>(() => store.Write("a/b", "plan"));
                Assert.Throws<ArgumentException>(() => store.Write("", "plan"));
                Assert.Throws<ArgumentException>(() => store.Write("   ", "plan"));
                Assert.Throws<ArgumentNullException>(() => store.Write(null!, "plan"));
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void Write_空Plan抛ArgumentException()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);

                Assert.Throws<ArgumentNullException>(() => store.Write("abc123", null!));
                Assert.Throws<ArgumentException>(() => store.Write("abc123", ""));
                Assert.Throws<ArgumentException>(() => store.Write("abc123", "   "));
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void Ctor_目录不存在自动创建()
        {
            var dir = Path.Combine(Path.GetTempPath(), "clawcode-plans-mkdir-" + Guid.NewGuid().ToString("N"));
            try
            {
                Assert.False(Directory.Exists(dir));

                var store = new PlanFileStore(dir);
                store.Write("aaa111", "plan");

                Assert.True(Directory.Exists(dir));
                Assert.True(File.Exists(Path.Combine(dir, "plan-aaa111.md")));
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void PlansDirectory_返构造时传入的路径()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);
                Assert.Equal(dir, store.PlansDirectory);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public void Write_UTF8无BOM_中文Plan不乱码()
        {
            var dir = NewTempDir();
            try
            {
                var store = new PlanFileStore(dir);
                var plan = "# 中文标题\n\n步骤一二三:执行 abc 测试";

                store.Write("cn0001", plan);

                var bytes = File.ReadAllBytes(Path.Combine(dir, "plan-cn0001.md"));
                // UTF-8 BOM = EF BB BF -- 必须不存在
                Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                    "file should not have UTF-8 BOM");
                // 读回原文不丢字符
                var content = File.ReadAllText(Path.Combine(dir, "plan-cn0001.md"));
                Assert.Contains("中文标题", content);
                Assert.Contains("步骤一二三", content);
            }
            finally { TryDeleteDir(dir); }
        }

        // 测试辅助
        private static string NewTempDir()
        {
            return Path.Combine(Path.GetTempPath(), "clawcode-plans-test-" + Guid.NewGuid().ToString("N"));
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }
}