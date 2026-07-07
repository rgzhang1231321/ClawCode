using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Core.Security;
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
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
            var file = Path.Combine(_tempDir, "edit.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "world", "C#");

            Assert.Contains("Successfully", result);
            Assert.Equal("hello C#", File.ReadAllText(file));
        }

        [Fact]
        public async Task 文件不存在_返回FileNotFound字符串()
        {
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
            var notExist = Path.Combine(_tempDir, "nope.txt");

            var result = await tool.EditFileAsync(notExist, "old", "new");

            Assert.Contains("[File Not Found]", result);
            Assert.Contains(notExist, result);
        }

        [Fact]
        public async Task oldContent不存在_返回EditError字符串()
        {
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
            var file = Path.Combine(_tempDir, "edit.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "nonexistent", "x");

            Assert.Contains("[Edit Error]", result);
            Assert.Contains("not found", result);
        }

        [Fact]
        public async Task oldContent多次出现_返回EditError字符串()
        {
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
            var file = Path.Combine(_tempDir, "edit.txt");
            File.WriteAllText(file, "foo bar foo bar");

            var result = await tool.EditFileAsync(file, "foo", "qux");

            Assert.Contains("[Edit Error]", result);
            Assert.Contains("multiple times", result);
        }

        [Fact]
        public async Task 越界_无approval_返回AccessDenied()
        {
            // 越界走 IFrameworkApprovalCallback 拒绝:policy Allow → 越界审批 → 没 approval = Denied
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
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
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: new AllowPolicy());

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
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());
            var file = Path.Combine(_tempDir, "locked.txt");
            File.WriteAllText(file, "hello world");

            using var lockStream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var result = await tool.EditFileAsync(file, "hello", "hi");

            Assert.Contains("[Edit Error]", result);
        }

        // =====================================================================
        // Phase X:policy hook 测试 —— 跟 WriteFileTool 同款 Deny/Allow/Ask 三态
        // =====================================================================

        [Fact]
        public async Task Policy_Deny_直接Blocked_不读不写()
        {
            // Deny → 文件根本不读,直接 [Blocked]
            var policy = new StubPolicy(CommandDecision.Deny("blocked by test rule"));
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: policy);
            var file = Path.Combine(_tempDir, "edit-denied.txt");
            File.WriteAllText(file, "original");

            var result = await tool.EditFileAsync(file, "original", "new");

            Assert.Contains("[Blocked]", result);
            Assert.Contains("edit", result);
            Assert.Contains("blocked by test rule", result);
            // 文件未被改动
            Assert.Equal("original", File.ReadAllText(file));
        }

        [Fact]
        public async Task Policy_Allow_直通不问approval()
        {
            var approval = new FakeApprovalCallback();
            var policy = new StubPolicy(CommandDecision.Allow("explicitly allowed"));
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: policy);
            var file = Path.Combine(_tempDir, "edit-allowed.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "world", "C#");

            Assert.Contains("Successfully", result);
            Assert.Equal("hello C#", File.ReadAllText(file));
            Assert.Empty(approval.ApprovalCalls);
            Assert.Empty(approval.WorkspaceCalls);
        }

        [Fact]
        public async Task Policy_Ask_approval批准_继续编辑()
        {
            var approval = new FakeApprovalCallback { NextApprovalResult = true };
            var policy = new StubPolicy(CommandDecision.Ask("needs approval"));
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: policy);
            var file = Path.Combine(_tempDir, "edit-asked.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "world", "C#");

            Assert.Contains("Successfully", result);
            Assert.Equal("hello C#", File.ReadAllText(file));
            Assert.Single(approval.ApprovalCalls);
            Assert.Equal("edit", approval.ApprovalCalls[0].ToolName);
        }

        [Fact]
        public async Task Policy_Ask_approval拒绝_返回Blocked()
        {
            var approval = new FakeApprovalCallback { NextApprovalResult = false };
            var policy = new StubPolicy(CommandDecision.Ask("needs approval"));
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: policy);
            var file = Path.Combine(_tempDir, "edit-asked-denied.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "world", "C#");

            Assert.Contains("[Blocked]", result);
            Assert.Contains("user denied approval", result);
            // 文件未改
            Assert.Equal("hello world", File.ReadAllText(file));
        }

        [Fact]
        public async Task Policy_Ask_无approvalCallback_返回Blocked()
        {
            // Ask + approval=null → [Blocked](安全默认,跟 WriteFileTool 一致)
            var policy = new StubPolicy(CommandDecision.Ask("needs approval"));
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: policy);
            var file = Path.Combine(_tempDir, "edit-no-callback.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "world", "C#");

            Assert.Contains("[Blocked]", result);
            Assert.Contains("no callback registered", result);
            Assert.Equal("hello world", File.ReadAllText(file));
        }

        [Fact]
        public async Task Policy_null_默认AllowAllPolicy_Ask_无approval_Blocked()
        {
            // permissions=null → 内部 new AllowAllPolicy() → 所有命令 Ask → 没 approval = [Blocked]
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: null);
            var file = Path.Combine(_tempDir, "edit-default-policy.txt");
            File.WriteAllText(file, "hello world");

            var result = await tool.EditFileAsync(file, "world", "C#");

            Assert.Contains("[Blocked]", result);
            Assert.Equal("hello world", File.ReadAllText(file));
        }

        // =====================================================================
        // Phase Y 改进 1:SensitivePathMatcher —— 编辑敏感路径(content-based)审批
        // =====================================================================

        [Fact]
        public async Task 敏感路径_无approval_返回AccessDenied()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            File.WriteAllText(envFile, "DB=old");
            var matcher = new SensitivePathMatcher();
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false,
                permissions: new AllowPolicy(), sensitivePaths: matcher);

            var result = await tool.EditFileAsync(envFile, "DB=old", "DB=new");

            Assert.Contains("[Access Denied]", result);
            Assert.Equal("DB=old", File.ReadAllText(envFile));
        }

        [Fact]
        public async Task 敏感路径_approval批准_成功编辑()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            File.WriteAllText(envFile, "DB=old");
            var matcher = new SensitivePathMatcher();
            var approval = new FakeApprovalCallback { NextWorkspaceDecision = new ToolApprovalDecision(true) };
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false,
                permissions: new AllowPolicy(), sensitivePaths: matcher);

            var result = await tool.EditFileAsync(envFile, "DB=old", "DB=new");

            Assert.Contains("Successfully", result);
            Assert.Equal("DB=new", File.ReadAllText(envFile));
            Assert.Single(approval.WorkspaceCalls);
            Assert.Equal("edit-sensitive", approval.WorkspaceCalls[0].Operation);
        }

        [Fact]
        public async Task 敏感路径_严格模式抛UnauthorizedAccessException()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            File.WriteAllText(envFile, "DB=old");
            var matcher = new SensitivePathMatcher();
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: true,
                permissions: new AllowPolicy(), sensitivePaths: matcher);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                tool.EditFileAsync(envFile, "DB=old", "DB=new"));
        }

        // =====================================================================
        // Phase Y 改进 6:Edit 越界 / 敏感路径 diff preview
        //   审批调用时应该把 diff preview 一并传给 FakeApprovalCallback
        // =====================================================================

        [Fact]
        public async Task 越界_approval收到diffPreview()
        {
            // 越界 + approval 通过 → 调 approval 时 diffPreview 应包含 +/- 行
            File.WriteAllText(_outsideFile, "outside original");
            var approval = new FakeApprovalCallback { NextWorkspaceDecision = new ToolApprovalDecision(true) };
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: new AllowPolicy());

            var result = await tool.EditFileAsync(_outsideFile, "outside original", "outside updated");

            Assert.Contains("Successfully", result);
            Assert.Single(approval.WorkspaceCalls);
            // diffPreview 不为 null 且包含 diff 标记
            Assert.NotNull(approval.WorkspaceCalls[0].DiffPreview);
            Assert.Contains("-outside original", approval.WorkspaceCalls[0].DiffPreview!);
            Assert.Contains("+outside updated", approval.WorkspaceCalls[0].DiffPreview!);
        }

        [Fact]
        public async Task 敏感路径_approval收到diffPreview()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            File.WriteAllText(envFile, "DB=old");
            var matcher = new SensitivePathMatcher();
            var approval = new FakeApprovalCallback { NextWorkspaceDecision = new ToolApprovalDecision(true) };
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false,
                permissions: new AllowPolicy(), sensitivePaths: matcher);

            var result = await tool.EditFileAsync(envFile, "DB=old", "DB=new");

            Assert.Contains("Successfully", result);
            Assert.Single(approval.WorkspaceCalls);
            Assert.NotNull(approval.WorkspaceCalls[0].DiffPreview);
            Assert.Contains("-DB=old", approval.WorkspaceCalls[0].DiffPreview!);
            Assert.Contains("+DB=new", approval.WorkspaceCalls[0].DiffPreview!);
        }

        [Fact]
        public async Task workspace内文件_不传diffPreview()
        {
            // workspace 内 + 非敏感 → 不调 approval,diffPreview 不该算
            //   验证:approval.WorkspaceCalls 为空
            var file = Path.Combine(_tempDir, "normal.txt");
            File.WriteAllText(file, "hello");
            var approval = new FakeApprovalCallback();
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, permissions: new AllowPolicy());

            var result = await tool.EditFileAsync(file, "hello", "world");

            Assert.Contains("Successfully", result);
            Assert.Empty(approval.WorkspaceCalls);
        }

        // =====================================================================
        // Phase 16:ignore filter 接入测试 —— 跟 ReadFileTool/GrepTool/GlobTool/WriteFileTool 同款
        //   编辑 bin/obj/node_modules/.git 等路径应直接 [Ignored],不读不写
        // =====================================================================

        [Fact]
        public async Task Ignore_编辑obj下文件_返回Ignored不读不写()
        {
            // obj/ 命中 IgnoreFilter → 编辑之前早返 [Ignored],文件不应被读、也不应被改
            var objDir = Path.Combine(_tempDir, "obj");
            Directory.CreateDirectory(objDir);
            var file = Path.Combine(objDir, "foo.txt");
            File.WriteAllText(file, "original");
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());

            var result = await tool.EditFileAsync(file, "original", "modified");

            Assert.Contains("[Ignored]", result);
            Assert.Equal("original", File.ReadAllText(file));
        }

        [Fact]
        public async Task Ignore_编辑node_modules下文件_返回Ignored()
        {
            // node_modules/ 命中 → 跟 obj/ 同款
            var nmDir = Path.Combine(_tempDir, "node_modules", "react");
            Directory.CreateDirectory(nmDir);
            var file = Path.Combine(nmDir, "index.js");
            File.WriteAllText(file, "module.exports = {};");
            var tool = new EditFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, permissions: new AllowPolicy());

            var result = await tool.EditFileAsync(file, "module.exports = {};", "module.exports = 1;");

            Assert.Contains("[Ignored]", result);
            Assert.Equal("module.exports = {};", File.ReadAllText(file));
        }
    }
}
