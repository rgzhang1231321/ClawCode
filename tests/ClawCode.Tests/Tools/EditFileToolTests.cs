using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// EditFileTool 测试 —— 覆盖 7 个核心路径:
    /// 1) 唯一匹配替换成功  2) 文件不存在 → [File Not Found]
    /// 3) oldContent 不存在 → [Edit Error]  4) oldContent 多次出现 → [Edit Error]
    /// 5) 越界无 approval 拒绝  6) 越界 approval 批准放行  7) 文件被锁 → [Edit Error]
    /// </summary>
    public class EditFileToolTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _outsideFile;

        public EditFileToolTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_edit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _outsideFile = Path.Combine(Path.GetTempPath(), "clawcode_outside_" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(_outsideFile, "outside original");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
            try { File.Delete(_outsideFile); } catch { }
        }

        [Fact]
        public async Task 唯一匹配_替换成功()
        {
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var file = Path.Combine(_tempDir, "edit.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "world", "C#");

            Assert.Contains("Successfully", result);
            Assert.Equal("hello C#", File.ReadAllText(file));
        }

        [Fact]
        public async Task 文件不存在_返回FileNotFound字符串()
        {
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var notExist = Path.Combine(_tempDir, "nope.txt");

            var result = await tool.EditFileAsync(notExist, "old", "new");

            Assert.Contains("[File Not Found]", result);
            Assert.Contains(notExist, result);
        }

        [Fact]
        public async Task oldContent不存在_返回EditError字符串()
        {
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var file = Path.Combine(_tempDir, "edit.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "nonexistent", "x");

            Assert.Contains("[Edit Error]", result);
            Assert.Contains("not found", result);
        }

        [Fact]
        public async Task oldContent多次出现_返回EditError字符串()
        {
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var file = Path.Combine(_tempDir, "edit.txt");
            File.WriteAllText(file, "foo bar foo bar");

            var result = await tool.EditFileAsync(file, "foo", "qux");

            Assert.Contains("[Edit Error]", result);
            Assert.Contains("multiple times", result);
        }

        [Fact]
        public async Task 越界_无approval_返回AccessDenied()
        {
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.EditFileAsync(_outsideFile, "original", "x");
            Assert.Contains("[Access Denied]", result);
        }

        [Fact]
        public async Task 越界_approval批准_放行编辑()
        {
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(true, "ok")
            };
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false);

            var result = await tool.EditFileAsync(_outsideFile, "original", "modified");

            Assert.Contains("Successfully", result);
            Assert.Equal("outside modified", File.ReadAllText(_outsideFile));
            Assert.Equal("edit", approval.WorkspaceCalls[0].Operation);
        }

        [Fact]
        public async Task 文件被锁_返回EditError字符串()
        {
            // FileShare.None 锁住文件:File.ReadAllText 会抛 IOException
            // EditFileTool 的 catch 应该捕获并返回 [Edit Error]
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var file = Path.Combine(_tempDir, "locked.txt");
            File.WriteAllText(file, "hello world");

            using var lockStream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var result = await tool.EditFileAsync(file, "hello", "hi");

            Assert.Contains("[Edit Error]", result);
        }
    }
}
