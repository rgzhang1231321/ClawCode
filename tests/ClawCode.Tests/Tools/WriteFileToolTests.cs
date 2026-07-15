using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Core.Security;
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
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
            var file = Path.Combine(_tempDir, "out.txt");

            var result = await tool.WriteFileAsync(file, "hello");

            Assert.Contains("Successfully", result);
            Assert.Equal("hello", File.ReadAllText(file));
        }

        [Fact]
        public async Task 父目录不存在_自动创建()
        {
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
            var file = Path.Combine(_tempDir, "a", "b", "c.txt");

            var result = await tool.WriteFileAsync(file, "nested");

            Assert.Contains("Successfully", result);
            Assert.Equal("nested", File.ReadAllText(file));
        }

        [Fact]
        public async Task 越界_无approval_返回AccessDenied()
        {
            // 越界走 IFrameworkApprovalCallback 拒绝:policy Allow → 走越界审批 → 没 approval = Denied
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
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
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: new AllowPolicy());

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
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: new AllowPolicy());

            var result = await tool.WriteFileAsync(_outsideFile, "x");

            Assert.Contains("[Access Denied]", result);
            Assert.Contains("no way", result);
        }

        [Fact]
        public async Task 写入被锁文件_返回WriteError字符串()
        {
            // FileShare.None 锁住文件:其他写入手脚会抛 IOException
            // Windows-only 行为,Linux/Mac 文件锁是 advisory,这个测试在 *nix 可能不挂
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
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

        // =====================================================================
        // Phase X:policy hook 测试 —— 跟 BashTool 同款 Deny/Allow/Ask 三态
        //   独立 5 个测试,覆盖 policy 与 approval 的协同
        // =====================================================================
        [Fact]
        public async Task Policy_Allow_直通不问approval()
        {
            // Allow → 不调 approval,文件直接写
            var approval = new FakeApprovalCallback();
            var policy = new StubPolicy(CommandDecision.Allow("explicitly allowed"));
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: policy);
            var file = Path.Combine(_tempDir, "allowed.txt");

            var result = await tool.WriteFileAsync(file, "data");

            Assert.Contains("Successfully", result);
            Assert.Equal("data", File.ReadAllText(file));
            // Allow 路径不应触发 approval 调用(both ApprovalCalls 和 WorkspaceCalls 都应为空)
            Assert.Empty(approval.ApprovalCalls);
            Assert.Empty(approval.WorkspaceCalls);
        }
        // =====================================================================
        // Phase Y 改进 1:SensitivePathMatcher —— 写敏感路径(content-based)审批
        // =====================================================================

        [Fact]
        public async Task 敏感路径_无approval_返回AccessDenied()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            var matcher = new SensitivePathMatcher();
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false,
                permissions: new AllowPolicy(), sensitivePaths: matcher);

            var result = await tool.WriteFileAsync(envFile, "DB=x");

            Assert.Contains("[Access Denied]", result);
            Assert.False(File.Exists(envFile), "敏感路径拒绝后不应写入");
        }

        [Fact]
        public async Task 敏感路径_approval批准_成功写入()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            var matcher = new SensitivePathMatcher();
            var approval = new FakeApprovalCallback { NextWorkspaceDecision = new ToolApprovalDecision(true) };
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false,
                permissions: new AllowPolicy(), sensitivePaths: matcher);

            var result = await tool.WriteFileAsync(envFile, "DB=x");

            Assert.Contains("Successfully", result);
            Assert.Equal("DB=x", File.ReadAllText(envFile));
            // 应当触发敏感路径审批(operation="write-sensitive"),区别于普通越界审批(operation="write")
            Assert.Single(approval.WorkspaceCalls);
            Assert.Equal("write-sensitive", approval.WorkspaceCalls[0].Operation);
        }

        [Fact]
        public async Task 敏感路径_严格模式抛UnauthorizedAccessException()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            var matcher = new SensitivePathMatcher();
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: true,
                permissions: new AllowPolicy(), sensitivePaths: matcher);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.WriteFileAsync(envFile, "x"));
        }

        // =====================================================================
        // Phase 16:ignore filter 接入测试 —— 跟 ReadFileTool/GrepTool/GlobTool 同款
        //   写 bin/obj/node_modules/.git 等路径应直接 [Ignored],不写盘、不审批
        // =====================================================================

        [Fact]
        public async Task Ignore_写bin下文件_返回Ignored不写盘()
        {
            // bin/ 命中 IgnoreFilter 内置模式 → 写之前早返 [Ignored]
            var binDir = Path.Combine(_tempDir, "bin");
            Directory.CreateDirectory(binDir);
            var file = Path.Combine(binDir, "foo.txt");
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());

            var result = await tool.WriteFileAsync(file, "x");

            Assert.Contains("[Ignored]", result);
            Assert.Contains("ignore filter", result, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(file), "Ignore 命中时不应触发实际写入");
        }

        [Fact]
        public async Task Ignore_写node_modules下文件_返回Ignored不写盘()
        {
            // node_modules/ 命中 → 跟 bin/ 同款
            var nmDir = Path.Combine(_tempDir, "node_modules", "react");
            Directory.CreateDirectory(nmDir);
            var file = Path.Combine(nmDir, "index.js");
            var tool = new WriteFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());

            var result = await tool.WriteFileAsync(file, "module.exports={}");

            Assert.Contains("[Ignored]", result);
            Assert.False(File.Exists(file));
        }
    }
}
