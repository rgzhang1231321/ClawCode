using ClawCode.Core.Observability;
using ClawCode.Agents.Tools;
using ClawCode.Tests.TestHelpers;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// ReadFileTool 测试 —— 覆盖 5 个核心路径:
    /// 1) workspace 内正常读  2) 越界严格模式抛  3) 越界无 approval 拒绝
    /// 4) 越界 approval 批准/拒绝  5) 分页  6) 文件不存在
    /// 用 IDisposable 每个测试后清理 temp 文件,避免污染。
    /// </summary>
    public class ReadFileToolTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _outsideFile;
        private readonly string _insideFile;
        private readonly string _multiLineFile;

        public ReadFileToolTests()
        {
            // 每个测试用独立 temp 目录,避免并发跑测试时互相干扰
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            // 越界文件:放在 tempDir 外面(用 Path.GetTempPath() 作为父目录)
            _outsideFile = Path.Combine(Path.GetTempPath(), "clawcode_outside_" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(_outsideFile, "outside content");

            _insideFile = Path.Combine(_tempDir, "inside.txt");
            File.WriteAllText(_insideFile, "inside content");

            _multiLineFile = Path.Combine(_tempDir, "multiline.txt");
            File.WriteAllLines(_multiLineFile, new[] { "L1", "L2", "L3", "L4", "L5" });
        }

        public void Dispose()
        {
            // best-effort 清理:文件被锁不抛(测试已结束,残留 temp 文件不影响后续测试)
            try { Directory.Delete(_tempDir, true); } catch { }
            try { File.Delete(_outsideFile); } catch { }
        }

        [Fact]
        public async Task 读workspace内文件_正常返回内容()
        {
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(_insideFile);

            Assert.Contains("inside content", result);
            // 返回格式带文件名和行数(参考 ReadFileTool 实现)
            Assert.Contains("inside.txt", result);
        }

        [Fact]
        public async Task 越界_严格模式抛UnauthorizedAccessException()
        {
            // strictMode=true:越界直接抛,不问 approval(Gateway 安全场景)
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: true);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(
                () => tool.ReadFileAsync(_outsideFile));
        }

        [Fact]
        public async Task 越界_无approval_返回拒绝消息()
        {
            // strictMode=false + approval=null:无法问用户,直接拒绝
            //   Gateway 场景没 UI,这是安全默认
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(_outsideFile);

            Assert.Contains("Access Denied", result);
            Assert.Contains(_outsideFile, result);
        }

        [Fact]
        public async Task 越界_approval批准_放行读文件()
        {
            // approval 返回 Approved=true:工具应该真去读文件
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(true, "fake-ok")
            };
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false);
            var result = await tool.ReadFileAsync(_outsideFile);

            Assert.Contains("outside content", result);
            // 验证 approval 被调了一次,参数对
            Assert.Single(approval.WorkspaceCalls);
            Assert.Equal("read", approval.WorkspaceCalls[0].Operation);
            Assert.Equal(_outsideFile, approval.WorkspaceCalls[0].Path);
        }

        [Fact]
        public async Task 越界_approval拒绝_返回拒绝消息含Reason()
        {
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(false, "user said no")
            };
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false);
            var result = await tool.ReadFileAsync(_outsideFile);

            Assert.Contains("Access Denied", result);
            Assert.Contains("user said no", result);
            Assert.Single(approval.WorkspaceCalls);
        }

        [Fact]
        public async Task 分页_offset2_limit2_只返回L2和L3()
        {
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(_multiLineFile, offset: 2, limit: 2);

            Assert.Contains("L2:", result);
            Assert.Contains("L3:", result);
            Assert.DoesNotContain("L1:", result);
            Assert.DoesNotContain("L4:", result);
            Assert.DoesNotContain("L5:", result);
        }

        [Fact]
        public async Task 分页_offset超过总行数_返回提示()
        {
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(_multiLineFile, offset: 100);

            // ReadFileTool 实现:offset >= totalLines 时返回 "Offset X exceeds total lines"
            Assert.Contains("exceeds total lines", result);
        }

        [Fact]
        public async Task 不存在的文件_返回FileNotFound字符串()
        {
            // Step 1.1 改动:工具不再抛 FileNotFoundException,而是返回 [File Not Found] 字符串
            // LLM 看到前缀知道是"文件不存在",可以换路径重试,REPL 不会死
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var notExist = Path.Combine(_tempDir, "nonexistent.txt");

            var result = await tool.ReadFileAsync(notExist);

            Assert.Contains("[File Not Found]", result);
            Assert.Contains(notExist, result);
        }

        [Fact]
        public async Task 读被锁文件_返回ReadError字符串()
        {
            // FileShare.None 锁住文件:File.ReadLines 会抛 IOException
            // ReadFileTool 的 catch 应该捕获并返回 [Read Error],不抛给上层
            // (设计目标前缀,Step 1.1 遗留:当前实现是 [Error] + catch Exception,要改成 [Read Error] + 两条具体 catch)
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var file = Path.Combine(_tempDir, "locked.txt");
            File.WriteAllText(file, "orig");

            string result;
            using (var lockStream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                result = await tool.ReadFileAsync(file);
            }

            Assert.Contains("[Read Error]", result);
        }

        [Fact]
        public async Task 读workspace内文件_不调approval()
        {
            // 即使 approval 注册了,workspace 内文件不应该触发它(只有越界才问)
            var approval = new FakeApprovalCallback();
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false);

            await tool.ReadFileAsync(_insideFile);

            Assert.Empty(approval.WorkspaceCalls);
        }
    }
}
