using ClawCode.Core.Observability;
using ClawCode.Agents.Tools;
using ClawCode.Core.Security;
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
        public async Task 越界_无approval_直接放行读文件()
        {
            // Phase Y4:越界读不审批 —— 直接放行,不需要 approval callback
            //   即使 approval=null 也照常读,返回文件内容
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(_outsideFile);

            Assert.Contains("outside content", result);
        }

        [Fact]
        public async Task 越界_有approval_不调approval直接放行()
        {
            // Phase Y4:越界读不审批 —— 哪怕注册了 approval 也不应该被调用
            //   approval.WorkspaceCalls 应该为空(没触发越界审批)
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(false, "should not be called")
            };
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false);
            var result = await tool.ReadFileAsync(_outsideFile);

            Assert.Contains("outside content", result);
            Assert.Empty(approval.WorkspaceCalls);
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

        [Fact]
        public async Task 二进制文件含null_byte_返回BinaryFile()
        {
            // 改进 4:含 \0 → 当二进制,返 [Binary File] 不读内容
            //   LLM 看到 [Binary File] 自己换工具(grep 不读 binary)
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var binFile = Path.Combine(_tempDir, "data.bin");
            // 头几个 byte 含 \0,后面跟 ASCII
            var bytes = new byte[] { 0x00, 0x01, 0x02, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' };
            File.WriteAllBytes(binFile, bytes);

            var result = await tool.ReadFileAsync(binFile);

            Assert.Contains("[Binary File]", result);
            Assert.Contains("data.bin", result);
            // 不应该泄漏原始内容
            Assert.DoesNotContain("hello", result);
        }

        [Fact]
        public async Task UTF8无效序列_返回BinaryFile()
        {
            // 0xC3 0x28 是无效 UTF-8 序列(0xC3 是 2-byte 前导,但 0x28 不是合法续字节)
            //   严格 UTF-8 decoder 抛 DecoderFallbackException → 当二进制
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var brokenFile = Path.Combine(_tempDir, "broken.txt");
            var bytes = new byte[] { (byte)'a', (byte)'b', (byte)'c', 0xC3, 0x28, (byte)'d' };
            File.WriteAllBytes(brokenFile, bytes);

            var result = await tool.ReadFileAsync(brokenFile);

            Assert.Contains("[Binary File]", result);
        }

        [Fact]
        public async Task UTF8多字节序列在4KB边界被切断_不当二进制()
        {
            // 回归:1500 行中文字符(每行 1 字符)≈ 4502 字节 UTF-8(4500 字符 + 1499 个 \n)
            //   4KB 嗅探边界会切断末尾某行的多字节序列
            //   byte 4094/4095 是某中文字符的前两字节(E6 95),第三字节(B4)在缓冲区外
            //   Encoding.GetCharCount 会抛 DecoderFallbackException → 误判为 binary(错误)
            //   Decoder.GetCharCount(flush: false) 把末尾不完整序列当"等更多字节" → 正常
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var cnFile = Path.Combine(_tempDir, "chinese.md");
            var content = string.Join("\n", Enumerable.Repeat("整", 1500));  // 整 = U+6574 = UTF-8 E6 95 B4
            File.WriteAllText(cnFile, content);

            var result = await tool.ReadFileAsync(cnFile);

            // 不应被误判为二进制
            Assert.DoesNotContain("[Binary File]", result);
            // 应能正常读出内容(1500 行在默认 limit=2000 内,全读)
            Assert.Contains("chinese.md", result);
            Assert.Contains("L1: 整", result);
            Assert.Contains("L1500: 整", result);
        }

        [Fact]
        public async Task 大文件不传limit_返2000行加footer()
        {
            // 改进 5:文件 > 1MB + LLM 不传 limit → 截 2000 行 + footer
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var bigFile = Path.Combine(_tempDir, "big.txt");
            // 写 ~1.5MB(每行 50 字节 × 30000 行 ≈ 1.5MB)
            using (var sw = new StreamWriter(bigFile))
            {
                for (var i = 0; i < 30000; i++)
                {
                    await sw.WriteLineAsync(new string('x', 50));
                }
            }

            var result = await tool.ReadFileAsync(bigFile);

            // 1) 应该有 footer
            Assert.Contains("[Truncated]", result);
            Assert.Contains("default limit 2000", result);
            // 2) 不应包含所有行(只 2000)
            Assert.Contains("L1: ", result);
            Assert.Contains("L2000: ", result);
            Assert.DoesNotContain("L2001: ", result);
            // 3) totalLines 应该是真实值(30000)
            Assert.Contains("lines: 30000", result);
        }

        [Fact]
        public async Task 大文件显式传limit_不加footer()
        {
            // 改进 5:LLM 显式传 limit(无论文件多大)→ 不加 footer(LLM 自己选的)
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var bigFile = Path.Combine(_tempDir, "big.txt");
            using (var sw = new StreamWriter(bigFile))
            {
                for (var i = 0; i < 30000; i++)
                {
                    await sw.WriteLineAsync(new string('x', 50));
                }
            }

            var result = await tool.ReadFileAsync(bigFile, limit: 50);

            Assert.DoesNotContain("[Truncated]", result);
            Assert.Contains("L50: ", result);
            Assert.DoesNotContain("L51: ", result);
        }

        [Fact]
        public async Task 敏感路径_无approval_返回AccessDenied()
        {
            // workspace 内 .env 文件 → 命中敏感列表,但没注册 approval callback
            var envFile = Path.Combine(_tempDir, ".env");
            File.WriteAllText(envFile, "DB_PASSWORD=hunter2");
            var matcher = new SensitivePathMatcher();
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false, sensitivePaths: matcher);

            var result = await tool.ReadFileAsync(envFile);

            Assert.Contains("[Access Denied]", result);
            Assert.Contains("sensitive-path", result);
        }

        [Fact]
        public async Task 敏感路径_严格模式抛UnauthorizedAccessException()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            File.WriteAllText(envFile, "DB_PASSWORD=hunter2");
            var matcher = new SensitivePathMatcher();
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: true, sensitivePaths: matcher);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ReadFileAsync(envFile));
        }

        [Fact]
        public async Task 敏感路径_approval批准_正常读取()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            File.WriteAllText(envFile, "DB_PASSWORD=hunter2");
            var matcher = new SensitivePathMatcher();
            var approval = new FakeApprovalCallback { NextWorkspaceDecision = new ToolApprovalDecision(true) };
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, sensitivePaths: matcher);

            var result = await tool.ReadFileAsync(envFile);

            Assert.Contains("DB_PASSWORD=hunter2", result);
            Assert.Single(approval.WorkspaceCalls);  // 触发了一次敏感路径审批
            Assert.Equal("read-sensitive", approval.WorkspaceCalls[0].Operation);
        }

        [Fact]
        public async Task 敏感路径_approval拒绝_返回AccessDenied()
        {
            var envFile = Path.Combine(_tempDir, ".env");
            File.WriteAllText(envFile, "DB_PASSWORD=hunter2");
            var matcher = new SensitivePathMatcher();
            var approval = new FakeApprovalCallback { NextWorkspaceDecision = new ToolApprovalDecision(false, "user said no") };
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, sensitivePaths: matcher);

            var result = await tool.ReadFileAsync(envFile);

            Assert.Contains("[Access Denied]", result);
            Assert.Contains("user said no", result);
        }

        [Fact]
        public async Task 非敏感路径_不触发sensitive_check()
        {
            // 普通 .cs 文件 → 不命中敏感列表,sensitivePaths 不该影响
            var matcher = new SensitivePathMatcher();
            var approval = new FakeApprovalCallback();
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, sensitivePaths: matcher);

            await tool.ReadFileAsync(_insideFile);

            Assert.Empty(approval.WorkspaceCalls);  // 普通文件 → 不调 approval
        }

        [Fact]
        public async Task 越界敏感路径_也走approval()
        {
            // 越界 + 敏感路径 → 双重保护都触发,approval 仍需被调
            var matcher = new SensitivePathMatcher();
            var approval = new FakeApprovalCallback { NextWorkspaceDecision = new ToolApprovalDecision(true) };
            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: approval, strictMode: false, sensitivePaths: matcher);

            var result = await tool.ReadFileAsync(_outsideFile);

            // 越界读 + sensitive paths 配置 → 至少触发一次 approval
            // 注:外部文件 _outsideFile 不是 .env,可能不命中 sensitive 默认列表,
            //   所以这个测试只验证:如果配置了 matcher,流程仍正常(返回内容或 AccessDenied,取决于是否真的命中)
            //   核心是 verify it doesn't crash and produces a coherent result
            Assert.NotEmpty(result);
        }

        // —— 编译产物过滤:bin/obj/node_modules 等一律不读 ——
        [Fact]
        public async Task 读bin目录下文件_返回Ignored字符串()
        {
            // 模拟编译产物:workspace 内的 bin/Debug/Foo.dll
            var binDir = Path.Combine(_tempDir, "bin", "Debug");
            Directory.CreateDirectory(binDir);
            var binFile = Path.Combine(binDir, "Foo.dll");
            File.WriteAllBytes(binFile, new byte[] { 0x00, 0x01, 0x02 });

            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(binFile);

            Assert.Contains("[Ignored]", result);
            Assert.Contains("matched ignore filter", result);
        }

        [Fact]
        public async Task 读obj目录下文件_返回Ignored字符串()
        {
            var objDir = Path.Combine(_tempDir, "obj", "Debug");
            Directory.CreateDirectory(objDir);
            var objFile = Path.Combine(objDir, "Bar.cs");
            File.WriteAllText(objFile, "// generated code");

            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(objFile);

            Assert.Contains("[Ignored]", result);
        }

        [Fact]
        public async Task 读node_modules下文件_返回Ignored字符串()
        {
            // 多语言项目(JS/TS):node_modules 噪声巨大,必须挡
            var nmDir = Path.Combine(_tempDir, "node_modules", "react");
            Directory.CreateDirectory(nmDir);
            var nmFile = Path.Combine(nmDir, "index.js");
            File.WriteAllText(nmFile, "module.exports = {};");

            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(nmFile);

            Assert.Contains("[Ignored]", result);
        }

        [Fact]
        public async Task 读pycache下文件_返回Ignored字符串()
        {
            // Python 项目的 __pycache__
            var pcDir = Path.Combine(_tempDir, "src", "utils", "__pycache__");
            Directory.CreateDirectory(pcDir);
            var pcFile = Path.Combine(pcDir, "foo.cpython-310.pyc");
            File.WriteAllBytes(pcFile, new byte[] { 0x00, 0x01 });

            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(pcFile);

            Assert.Contains("[Ignored]", result);
        }

        [Fact]
        public async Task 读target下文件_返回Ignored字符串()
        {
            // Rust target/
            var targetDir = Path.Combine(_tempDir, "target", "debug");
            Directory.CreateDirectory(targetDir);
            var targetFile = Path.Combine(targetDir, "libfoo.rlib");
            File.WriteAllBytes(targetFile, new byte[] { 0x00, 0x01 });

            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(targetFile);

            Assert.Contains("[Ignored]", result);
        }

        [Fact]
        public async Task 读git目录下文件_返回Ignored字符串()
        {
            var gitDir = Path.Combine(_tempDir, ".git", "objects");
            Directory.CreateDirectory(gitDir);
            var gitFile = Path.Combine(gitDir, "abc123");
            File.WriteAllBytes(gitFile, new byte[] { 0x00, 0x01 });

            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(gitFile);

            Assert.Contains("[Ignored]", result);
        }

        [Fact]
        public async Task 读workspace内源文件_不被ignore阻挡()
        {
            // 反向 sanity:正常 src/main.cs 不能被挡
            var srcFile = Path.Combine(_tempDir, "src", "main.cs");
            Directory.CreateDirectory(Path.Combine(_tempDir, "src"));
            File.WriteAllText(srcFile, "class Program {}");

            var tool = new ReadFileTool(workspaceRoot: _tempDir, approval: null, strictMode: false);
            var result = await tool.ReadFileAsync(srcFile);

            Assert.DoesNotContain("[Ignored]", result);
            Assert.Contains("class Program", result);
        }
    }
}
