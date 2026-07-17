using ClawCode.Core.Observability;
using ClawCode.Host.Checkpoints;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Checkpoints
{
    /// <summary>
    /// DecisionLogStore 测试 —— 覆盖 5 个核心路径:
    /// 1) 正常写盘 + 文件名格式  2) markdown 格式正确(表头/转义/截断)
    /// 3) 空决策列表写盘  4) 自动创建目录  5) 失败兜底返回错误串
    /// </summary>
    public class DecisionLogStoreTests : IDisposable
    {
        private readonly string _tempDir;

        public DecisionLogStoreTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_decisions_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        [Fact]
        public void 写盘_返回文件路径_文件存在()
        {
            var store = new DecisionLogStore(_tempDir);
            var decisions = new List<FrameworkEvent.DecisionRecorded>
            {
                new("tool.invoke", "Bash(ls)", "called", 0),
                new("tool.completed", "Bash", "success", 50),
            };

            var path = store.Write("sess-abc123", decisions);

            Assert.DoesNotContain("[checkpoint 写盘失败", path);
            Assert.True(File.Exists(path));
            // 文件名格式:{sessionId 前 8 位}-{utc 时间戳}.md
            Assert.StartsWith("sess-abc", Path.GetFileName(path));
            Assert.EndsWith(".md", path);
        }

        [Fact]
        public void markdown_包含表头和决策行()
        {
            var store = new DecisionLogStore(_tempDir);
            var decisions = new List<FrameworkEvent.DecisionRecorded>
            {
                new("tool.invoke", "Bash(ls -la)", "called", 0),
                new("approval.ask", "Bash: rm -rf x", "approved", 0),
                new("tool.completed", "Bash", "error", 1200),
            };

            var path = store.Write("test-session", decisions);
            var content = File.ReadAllText(path);

            // 表头
            Assert.Contains("# Decision Checkpoint", content);
            Assert.Contains("| # | Time (UTC) | Decision | Context | Outcome | Duration |", content);
            // 决策点
            Assert.Contains("tool.invoke", content);
            Assert.Contains("approval.ask", content);
            Assert.Contains("tool.completed", content);
            // 结果
            Assert.Contains("called", content);
            Assert.Contains("approved", content);
            Assert.Contains("error", content);
            // 耗时
            Assert.Contains("1200ms", content);
            // 上下文
            Assert.Contains("Bash(ls -la)", content);
            Assert.Contains("Bash: rm -rf x", content);
            // 元信息
            Assert.Contains("Decisions: 3", content);
        }

        [Fact]
        public void 空决策列表_写暂无提示()
        {
            var store = new DecisionLogStore(_tempDir);
            var decisions = new List<FrameworkEvent.DecisionRecorded>();

            var path = store.Write("empty-session", decisions);
            var content = File.ReadAllText(path);

            Assert.Contains("Decisions: 0", content);
            Assert.Contains("No decision records", content);
        }

        [Fact]
        public void 目录不存在_自动创建()
        {
            // 嵌套不存在的目录 —— Write 内部 Directory.CreateDirectory 应自动建
            var nestedDir = Path.Combine(_tempDir, "nested", "checkpoints");
            var store = new DecisionLogStore(nestedDir);

            var path = store.Write("sess-x", new List<FrameworkEvent.DecisionRecorded>
            {
                new("tool.invoke", "ls", "called", 0),
            });

            Assert.True(File.Exists(path));
            Assert.True(Directory.Exists(nestedDir));
        }

        [Fact]
        public void markdown_特殊字符转义_管道符不破坏表格()
        {
            // 上下文含 | 字符 → 应该转义成 \|
            //   不转义会破坏 markdown 表格列数,导致 /checkpoint 文件用 md 渲染器看错位
            var store = new DecisionLogStore(_tempDir);
            var decisions = new List<FrameworkEvent.DecisionRecorded>
            {
                new("tool.invoke", "Bash(echo a | wc -l)", "called", 0),
            };

            var path = store.Write("test", decisions);
            var content = File.ReadAllText(path);

            // 转义后的形式:Bash(echo a \| wc -l)
            Assert.Contains("\\|", content);
            Assert.DoesNotContain("a | wc", content);   // 原始未转义的不该出现
        }

        [Fact]
        public void markdown_长上下文截断到80字符()
        {
            // 长 context 截断到 80 字符 + 省略号
            //   防 200KB 的 build log 把 markdown 表格撑爆
            var store = new DecisionLogStore(_tempDir);
            var longContext = new string('x', 200);
            var decisions = new List<FrameworkEvent.DecisionRecorded>
            {
                new("tool.invoke", longContext, "called", 0),
            };

            var path = store.Write("test", decisions);
            var content = File.ReadAllText(path);

            // 截断后应该出现省略号
            Assert.Contains("…", content);
            // 原始 200 字符的 context 不该完整出现在文件里
            Assert.DoesNotContain(new string('x', 200), content);
        }

        [Fact]
        public void 同一session多次写_文件不互相覆盖()
        {
            // 文件名带时间戳(秒级),同一 session 多次 /checkpoint 应该产生多个文件
            //   时间戳相同(同秒)时才可能覆盖 —— 极少见,不专门处理
            var store = new DecisionLogStore(_tempDir);
            var decisions = new List<FrameworkEvent.DecisionRecorded>
            {
                new("tool.invoke", "first", "called", 0),
            };

            var path1 = store.Write("sess-x", decisions);
            Thread.Sleep(1100);   // 跨秒,确保时间戳不同
            var path2 = store.Write("sess-x", decisions);

            Assert.NotEqual(path1, path2);
            Assert.True(File.Exists(path1));
            Assert.True(File.Exists(path2));
        }

        [Fact]
        public void sessionId为空_文件名前缀unknown()
        {
            // _currentSessionId 在 ChatLoop 启动时一定有值,但防御性测一下空字符串
            var store = new DecisionLogStore(_tempDir);

            var path = store.Write("", new List<FrameworkEvent.DecisionRecorded>
            {
                new("tool.invoke", "x", "called", 0),
            });

            Assert.StartsWith("unknown-", Path.GetFileName(path));
        }

        [Fact]
        public void sessionId超长_只取前8位()
        {
            // 长 sessionId(比如 GUID 不带连字符的 32 位)截到 8 位
            //   防文件名前缀过长 + 跟时间戳拼起来超过 Windows 文件名上限
            var store = new DecisionLogStore(_tempDir);
            var longSessionId = "abcdef1234567890abcdef1234567890";

            var path = store.Write(longSessionId, new List<FrameworkEvent.DecisionRecorded>
            {
                new("tool.invoke", "x", "called", 0),
            });

            Assert.StartsWith("abcdef12-", Path.GetFileName(path));
        }
    }
}
