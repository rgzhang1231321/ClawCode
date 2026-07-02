using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// WriteFileTool 测试 —— 覆盖 5 个核心路径:
    /// 1) workspace 内正常写  2) 父目录自动创建  3) 越界无 approval 拒绝
    /// 4) 越界 approval 批准/拒绝  5) 文件被锁 → [Write Error]
    /// </summary>
    public class WriteFileToolTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _outsideFile;

        public WriteFileToolTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_write_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _outsideFile = Path.Combine(Path.GetTempPath(), "clawcode_outside_" + Guid.NewGuid().ToString("N") + ".txt");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
            try { File.Delete(_outsideFile); } catch { }
        }

        [Fact]
        public async Task 写workspace内文件_成功并覆盖()
        {
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var file = Path.Combine(_tempDir, "out.txt");

            var result = await tool.WriteFileAsync(file, "hello");

            Assert.Contains("Successfully", result);
            Assert.Equal("hello", File.ReadAllText(file));
        }

        [Fact]
        public async Task 父目录不存在_自动创建()
        {
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var file = Path.Combine(_tempDir, "a", "b", "c.txt");

            var result = await tool.WriteFileAsync(file, "nested");

            Assert.Contains("Successfully", result);
            Assert.Equal("nested", File.ReadAllText(file));
        }

        [Fact]
        public async Task 越界_无approval_返回AccessDenied()
        {
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.WriteFileAsync(_outsideFile, "x");
            Assert.Contains("[Access Denied]", result);
        }

        [Fact]
        public async Task 越界_approval批准_放行写()
        {
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(true, "ok")
            };
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false);

            var result = await tool.WriteFileAsync(_outsideFile, "outside-data");

            Assert.Contains("Successfully", result);
            Assert.Equal("outside-data", File.ReadAllText(_outsideFile));
            Assert.Equal("write", approval.WorkspaceCalls[0].Operation);
        }

        [Fact]
        public async Task 越界_approval拒绝_返回AccessDenied含Reason()
        {
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(false, "no way")
            };
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false);

            var result = await tool.WriteFileAsync(_outsideFile, "x");

            Assert.Contains("[Access Denied]", result);
            Assert.Contains("no way", result);
        }

        [Fact]
        public async Task 写入被锁文件_返回WriteError字符串()
        {
            // FileShare.None 锁住文件:其他写入手脚会抛 IOException
            // Windows-only 行为,Linux/Mac 文件锁是 advisory,这个测试在 *nix 可能不挂
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var file = Path.Combine(_tempDir, "locked.txt");
            File.WriteAllText(file, "orig");

            string result;
            // 用 block scope:lockStream 释放后才能再读文件做断言
            using (var lockStream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                result = await tool.WriteFileAsync(file, "new");
            }

            Assert.Contains("[Write Error]", result);
            // 原内容没被覆盖(写入失败)
            Assert.Equal("orig", File.ReadAllText(file));
        }
    }
}
