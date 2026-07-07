using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Core.Security;
using ClawCode.Tests.TestHelpers;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// GrepTool 测试 —— 覆盖 outputMode / contextLines / maxResults / type / includePattern / 错误路径。
    /// 跟 ReadFileToolTests 同款 IDisposable + temp dir 模式,避免并发跑测试时互相干扰。
    /// </summary>
    public class GrepToolTests : IDisposable
    {
        private readonly string _tempDir;

        public GrepToolTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_grep_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        [Fact]
        public async Task content模式_基本匹配_返回file_line_content格式()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            var file = Path.Combine(_tempDir, "a.cs");
            await File.WriteAllTextAsync(file, "class A {}\nclass B {}\nint x;\n");

            var result = await tool.GrepAsync("class", path: _tempDir);

            Assert.Contains("a.cs:1: class A {}", result);
            Assert.Contains("a.cs:2: class B {}", result);
            Assert.DoesNotContain("a.cs:3", result);  // 第 3 行不匹配
            Assert.Contains("Found 2 matches", result);
        }

        [Fact]
        public async Task content模式_contextLines2_匹配行前后各2行()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            var file = Path.Combine(_tempDir, "a.cs");
            await File.WriteAllTextAsync(file, "L1\nL2\nL3\nMATCH\nL5\nL6\nL7\n");

            var result = await tool.GrepAsync("MATCH", path: _tempDir, contextLines: 2);

            // 期望输出: L2, L3, MATCH(4), L5, L6
            Assert.Contains("a.cs:2: L2", result);
            Assert.Contains("a.cs:3: L3", result);
            Assert.Contains("a.cs:4: MATCH", result);
            Assert.Contains("a.cs:5: L5", result);
            Assert.Contains("a.cs:6: L6", result);
            Assert.DoesNotContain("a.cs:1", result);   // 第 1 行不在 context 范围
            Assert.DoesNotContain("a.cs:7", result);   // 第 7 行不在 context 范围
        }

        [Fact]
        public async Task content模式_两个不相邻match_中间有分隔符()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            var file = Path.Combine(_tempDir, "a.cs");
            await File.WriteAllTextAsync(file, "MATCH1\nL2\nL3\nL4\nL5\nL6\nL7\nMATCH2\n");

            var result = await tool.GrepAsync("MATCH", path: _tempDir, contextLines: 1);

            // 两个 group 之间应该有 "--" 分隔
            Assert.Contains("a.cs:1: MATCH1", result);
            Assert.Contains("a.cs:2: L2", result);
            Assert.Contains("--", result);
            Assert.Contains("a.cs:7: L7", result);  // MATCH2 的 before
            Assert.Contains("a.cs:8: MATCH2", result);
        }

        [Fact]
        public async Task files_with_matches模式_只返回文件路径()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "a.cs"), "foo\n");
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "b.cs"), "foo\n");
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "c.txt"), "bar\n");  // 不匹配

            var result = await tool.GrepAsync("foo", path: _tempDir, outputMode: "files_with_matches");

            Assert.Contains("a.cs", result);
            Assert.Contains("b.cs", result);
            Assert.DoesNotContain("c.txt", result);
            Assert.DoesNotContain(": 1:", result);  // 不应该有 line number
            Assert.Contains("Found 2 files", result);
        }

        [Fact]
        public async Task count模式_每文件一行count()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "a.cs"), "foo\nfoo\nfoo\n");
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "b.cs"), "foo\nbar\n");

            var result = await tool.GrepAsync("foo", path: _tempDir, outputMode: "count");

            Assert.Contains("a.cs: 3", result);
            Assert.Contains("b.cs: 1", result);
            Assert.Contains("Found 4 matches in 2 files", result);
        }

        [Fact]
        public async Task type_cs_等同于includePattern_cs()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "a.cs"), "TODO: fix\n");
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "b.txt"), "TODO: not me\n");

            var result = await tool.GrepAsync("TODO", path: _tempDir, type: "cs");

            Assert.Contains("a.cs", result);
            Assert.DoesNotContain("b.txt", result);
        }

        [Fact]
        public async Task type未知_返回Error列出支持的类型()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);

            var result = await tool.GrepAsync("foo", path: _tempDir, type: "elixir");

            Assert.Contains("[Error]", result);
            Assert.Contains("unknown type 'elixir'", result);
            Assert.Contains("cs", result);  // 列出支持的
        }

        [Fact]
        public async Task outputMode无效_返回Error()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);

            var result = await tool.GrepAsync("foo", path: _tempDir, outputMode: "json");

            Assert.Contains("[Error]", result);
            Assert.Contains("outputMode", result);
        }

        [Fact]
        public async Task contextLines负数_返回Error()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);

            var result = await tool.GrepAsync("foo", path: _tempDir, contextLines: -1);

            Assert.Contains("[Error]", result);
            Assert.Contains("contextLines", result);
        }

        [Fact]
        public async Task maxResults超出上限_返回Error()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);

            var result = await tool.GrepAsync("foo", path: _tempDir, maxResults: 99999);

            Assert.Contains("[Error]", result);
            Assert.Contains("maxResults", result);
        }

        [Fact]
        public async Task maxResults小截断_加footer()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            // 5 个匹配,maxResults=2 截断
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "a.cs"), "foo\nfoo\nfoo\nfoo\nfoo\n");

            var result = await tool.GrepAsync("foo", path: _tempDir, maxResults: 2);

            Assert.Contains("Found 2 matches", result);
            Assert.Contains("truncated", result);
        }

        [Fact]
        public async Task 无效regex_返回InvalidRegexPattern()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);

            var result = await tool.GrepAsync("[unclosed", path: _tempDir);

            Assert.Contains("[Invalid regex pattern]", result);
        }

        [Fact]
        public async Task 不存在的path_返回DirectoryNotFound()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            var notExist = Path.Combine(_tempDir, "nonexistent_dir");

            var result = await tool.GrepAsync("foo", path: notExist);

            Assert.Contains("[Directory not found]", result);
        }

        [Fact]
        public async Task 空pattern_返回Error()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);

            var result = await tool.GrepAsync("", path: _tempDir);

            Assert.Contains("[Error]", result);
            Assert.Contains("non-empty", result);
        }

        [Fact]
        public async Task includePattern优先于type_同时传时用includePattern()
        {
            var tool = new GrepTool(workspaceRoot: _tempDir);
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "a.cs"), "TODO\n");
            await File.WriteAllTextAsync(Path.Combine(_tempDir, "b.go"), "TODO\n");

            // type=cs 应被忽略,实际用 includePattern=*.go
            var result = await tool.GrepAsync("TODO", path: _tempDir, includePattern: "*.go", type: "cs");

            Assert.Contains("b.go", result);
            Assert.DoesNotContain("a.cs", result);
        }

        [Fact]
        public async Task 越界path_直接放行不调approval()
        {
            // Y4:越界读不审批 —— approval 不应该被调用
            var outsideDir = Path.Combine(Path.GetTempPath(), "clawcode_grep_outside_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(outsideDir);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(outsideDir, "x.txt"), "match here\n");
                var approval = new FakeApprovalCallback
                {
                    NextWorkspaceDecision = new ToolApprovalDecision(false, "should not be called")
                };
                var tool = new GrepTool(workspaceRoot: _tempDir, approval: approval);

                var result = await tool.GrepAsync("match", path: outsideDir);

                Assert.Contains("x.txt", result);
                Assert.Empty(approval.WorkspaceCalls);
            }
            finally
            {
                try { Directory.Delete(outsideDir, true); } catch { }
            }
        }

        [Fact]
        public async Task 敏感路径_无approval_返回AccessDenied()
        {
            // 搜索根是 .ssh 目录 → 命中敏感列表,无 approval → 拒绝
            var sshDir = Path.Combine(_tempDir, ".ssh");
            Directory.CreateDirectory(sshDir);
            await File.WriteAllTextAsync(Path.Combine(sshDir, "config"), "Host github\n");

            var matcher = new SensitivePathMatcher();
            var tool = new GrepTool(workspaceRoot: _tempDir, approval: null, strictMode: false, sensitivePaths: matcher);

            var result = await tool.GrepAsync("Host", path: sshDir);

            Assert.Contains("[Access Denied]", result);
            Assert.Contains("sensitive-path", result);
        }

        [Fact]
        public async Task 敏感路径_approval批准_正常搜索()
        {
            var sshDir = Path.Combine(_tempDir, ".ssh");
            Directory.CreateDirectory(sshDir);
            await File.WriteAllTextAsync(Path.Combine(sshDir, "config"), "Host github\n");

            var matcher = new SensitivePathMatcher();
            var approval = new FakeApprovalCallback { NextWorkspaceDecision = new ToolApprovalDecision(true) };
            var tool = new GrepTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, sensitivePaths: matcher);

            var result = await tool.GrepAsync("Host", path: sshDir);

            Assert.Contains("Host github", result);
            Assert.Single(approval.WorkspaceCalls);
            Assert.Equal("grep-sensitive", approval.WorkspaceCalls[0].Operation);
        }

        [Fact]
        public async Task 敏感路径_严格模式抛UnauthorizedAccessException()
        {
            var sshDir = Path.Combine(_tempDir, ".ssh");
            Directory.CreateDirectory(sshDir);
            await File.WriteAllTextAsync(Path.Combine(sshDir, "config"), "Host github\n");

            var matcher = new SensitivePathMatcher();
            var tool = new GrepTool(workspaceRoot: _tempDir, approval: null, strictMode: true, sensitivePaths: matcher);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.GrepAsync("Host", path: sshDir));
        }
    }
}
