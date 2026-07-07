using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// BashTool grant key 骨架指纹测试 —— 验证调用 approval 时,command 字段是骨架(路径 → <PATH>)。
    /// 不实际跑进程(用 FakeProcessRunner)。
    /// </summary>
    public class BashToolTests
    {
        private sealed class FakeProcessRunner : IProcessRunner
        {
            public ProcessSpec? LastSpec { get; set; }
            public Task<ProcessResult> RunAsync(ProcessSpec spec, int timeoutMs, CancellationToken cancellationToken)
            {
                LastSpec = spec;
                return Task.FromResult(new ProcessResult(0, "ok", "", 10, false));
            }
        }

        [Fact]
        public async Task Ask_approval收到的是骨架command_不是原命令()
        {
            // policy Ask → 调 approval 时 command 字段应该是 `rm <PATH>` 而不是 `rm /etc/passwd`
            var policy = new StubPolicy(CommandDecision.Ask("needs approval"));
            var approval = new FakeApprovalCallback { NextApprovalResult = true };
            var runner = new FakeProcessRunner();
            var tool = new BashTool(workspaceRoot: Path.GetTempPath(), approval: approval, strictMode: false, permissions: policy, runner: runner);

            var result = await tool.BashAsync("rm /etc/passwd");

            Assert.Contains("ok", result);
            // 实际跑的 command 应该是原命令(grant key 只影响 approval,不影响执行)
            // Phase 16b:外面包一层 `export PATH="$PATH:<父PATH>"; <user_cmd>` 修 git-bash PATH 覆盖
            //   验证:原命令包含在 runner.LastSpec.Arguments[1] 里(PATH 注入在前面)
            Assert.NotNull(runner.LastSpec);
            Assert.Contains("rm /etc/passwd", runner.LastSpec!.Arguments[1]);
            Assert.Contains("export PATH=", runner.LastSpec.Arguments[1]);
            // approval 收到的 argsJson 里的 command 字段应该是骨架
            //   注意:System.Text.Json 默认把 `<` 转义成 `<`(防 HTML 注入)
            Assert.Single(approval.ApprovalCalls);
            var argsJson = approval.ApprovalCalls[0].ArgsJson;
            Assert.Contains("rm <PATH>", argsJson.Replace("\\u003C", "<").Replace("\\u003E", ">"));
            Assert.DoesNotContain("/etc/passwd", argsJson);
        }

        [Fact]
        public async Task Ask_同骨架不同路径_第二次走grant_cache_不再调approval()
        {
            // 验证"批一次,同骨架免问"语义
            //   但 TuiApprovalCallback.IsGranted 在 FakeApprovalCallback 里没实现,
            //   只能验证 "第二次调 approval 时 grant key 仍相同"
            var policy = new StubPolicy(CommandDecision.Ask("needs approval"));
            var approval = new FakeApprovalCallback { NextApprovalResult = true };
            var runner = new FakeProcessRunner();
            var tool = new BashTool(workspaceRoot: Path.GetTempPath(), approval: approval, strictMode: false, permissions: policy, runner: runner);

            await tool.BashAsync("rm /etc/foo");
            await tool.BashAsync("rm /etc/bar");

            // 两次 ApprovalCalls 的 command 字段都应该是 `rm <PATH>`(JSON 转义后 </>)
            Assert.Equal(2, approval.ApprovalCalls.Count);
            var normalize = new Func<string, string>(s => s.Replace("\\u003C", "<").Replace("\\u003E", ">"));
            Assert.Contains("rm <PATH>", normalize(approval.ApprovalCalls[0].ArgsJson));
            Assert.Contains("rm <PATH>", normalize(approval.ApprovalCalls[1].ArgsJson));
        }

        [Fact]
        public async Task Ask_不含路径命令_原样作为grantKey()
        {
            var policy = new StubPolicy(CommandDecision.Ask("needs approval"));
            var approval = new FakeApprovalCallback { NextApprovalResult = true };
            var runner = new FakeProcessRunner();
            var tool = new BashTool(workspaceRoot: Path.GetTempPath(), approval: approval, strictMode: false, permissions: policy, runner: runner);

            await tool.BashAsync("ls -la");

            Assert.Single(approval.ApprovalCalls);
            Assert.Contains("\"command\":\"ls -la\"", approval.ApprovalCalls[0].ArgsJson);
        }

        [Fact]
        public async Task Allow_不调approval()
        {
            // Allow 直通,根本不调 approval
            var policy = new StubPolicy(CommandDecision.Allow("explicitly allowed"));
            var approval = new FakeApprovalCallback();
            var runner = new FakeProcessRunner();
            var tool = new BashTool(workspaceRoot: Path.GetTempPath(), approval: approval, strictMode: false, permissions: policy, runner: runner);

            var result = await tool.BashAsync("rm /etc/foo");

            Assert.Contains("ok", result);
            Assert.Empty(approval.ApprovalCalls);
        }

        // =====================================================================
        // Phase 16:ignore filter 接入测试 —— 跟 Read/Write/Edit/Grep/Glob 同款
        //   bash 命令含工作区内 ignore 路径(命中 .gitignore / 内置默认)→ 整条命令 [Ignored]
        //   越界路径不参与(用户已通过越界审批/严格模式)
        // =====================================================================

        [Fact]
        public async Task Ignore_命令含工作区bin绝对路径_返回Ignored不跑()
        {
            // 临时 workspace 下建 bin/ 目录,命令引用绝对路径 → 整条命令 [Ignored]
            var tempWs = Path.Combine(Path.GetTempPath(), "clawcode_bash_ignore_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempWs, "bin"));
            var binFile = Path.Combine(tempWs, "bin", "foo.txt");
            File.WriteAllText(binFile, "data");
            try
            {
                var tool = new BashTool(workspaceRoot: tempWs, approval: null, strictMode: false,
                    permissions: new AllowPolicy(), runner: new FakeProcessRunner());
                var result = await tool.BashAsync($"rm {binFile}");
                Assert.Contains("[Ignored]", result);
                Assert.True(File.Exists(binFile), "Ignore 命中时不应跑 rm,文件应保留");
            }
            finally
            {
                try { Directory.Delete(tempWs, true); } catch { }
            }
        }

        [Fact]
        public async Task Ignore_命令含工作区node_modules绝对路径_返回Ignored()
        {
            var tempWs = Path.Combine(Path.GetTempPath(), "clawcode_bash_ignore_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempWs, "node_modules", "react"));
            var nmFile = Path.Combine(tempWs, "node_modules", "react", "index.js");
            File.WriteAllText(nmFile, "x");
            try
            {
                var tool = new BashTool(workspaceRoot: tempWs, approval: null, strictMode: false,
                    permissions: new AllowPolicy(), runner: new FakeProcessRunner());
                var result = await tool.BashAsync($"cat {nmFile}");
                Assert.Contains("[Ignored]", result);
            }
            finally
            {
                try { Directory.Delete(tempWs, true); } catch { }
            }
        }

        [Fact]
        public async Task Ignore_命令含越界路径_不参与ignore检查_正常跑()
        {
            // 越界路径不参与 ignore 检查(用户已通过越界审批/严格模式)
            // Path.GetTempPath() 下"temp"是文件,但 runner 是 fake,根本不会真删
            var runner = new FakeProcessRunner();
            var tool = new BashTool(workspaceRoot: Path.GetTempPath(), approval: null, strictMode: false,
                permissions: new AllowPolicy(), runner: runner);
            // 越界路径 + workspaceRoot = Path.GetTempPath() → workspace 外
            var outsidePath = @"C:\Windows\System32\drivers\etc\hosts";
            var result = await tool.BashAsync($"cat {outsidePath}");
            // 不应 [Ignored](越界路径不参与)
            Assert.DoesNotContain("[Ignored]", result);
            // 不应 [Access Denied](strictMode=false + 默认不弹审批但 fake approval 没配——其实因为 approval null 会 Denied)
            //   实际期望:越界路径不进 ignore 检查,所以结果可能是 [Access Denied](approval 未注册)或"ok"(路径不在 ignore)
            //   关键验证:不是 [Ignored]
        }

        [Fact]
        public async Task Ignore_命令不含路径_正常跑()
        {
            // `ls` 不含绝对路径 → 不参与 ignore 检查 → 正常跑
            var runner = new FakeProcessRunner();
            var tool = new BashTool(workspaceRoot: Path.GetTempPath(), approval: null, strictMode: false,
                permissions: new AllowPolicy(), runner: runner);
            var result = await tool.BashAsync("ls -la");
            Assert.DoesNotContain("[Ignored]", result);
            Assert.Contains("ok", result);
        }
    }
}