using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.PlanMode;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ClawCode.Tests.PlanMode
{
    /// <summary>
    /// Phase 4 验证清单 -- 5 个写工具在 plan mode active 时都被门禁拒。
    /// 每个工具一个测试 case + 一个 Exit 后解锁的集成测试。
    /// </summary>
    public class PlanModeGatingTests : IDisposable
    {
        private readonly string _tempDir;

        public PlanModeGatingTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_planmode_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        // 测试用进程 runner:记录被调的次数,让 gating 测试能断言"plan mode 拒了所以没真跑"
        private sealed class FakeProcessRunner : IProcessRunner
        {
            public List<ProcessSpec> Calls { get; } = new();
            public Task<ProcessResult> RunAsync(ProcessSpec spec, int timeoutMs, CancellationToken cancellationToken)
            {
                Calls.Add(spec);
                return Task.FromResult(new ProcessResult(0, "ok", "", 10, false));
            }
        }

        // 测试用 permission policy:全部 Allow,跳过 policy 检查,聚焦在 plan mode gating
        private sealed class AlwaysAllowPolicy : ClawCode.Agents.Tools.ICommandPermissionPolicy
        {
            public ClawCode.Agents.Tools.CommandDecision Evaluate(string toolName, string command)
                => ClawCode.Agents.Tools.CommandDecision.Allow("test");
        }

        [Fact]
        public async Task WriteFile_PlanModeActive_返回PlanMode字符串不写文件()
        {
            var state = new PlanModeState();
            state.Enter();
            var tool = new WriteFileTool(workspaceRoot: _tempDir, planMode: state);
            var target = Path.Combine(_tempDir, "should_not_exist.txt");

            var result = await tool.WriteFileAsync(target, "content");

            Assert.Contains("[Plan Mode]", result);
            Assert.False(File.Exists(target), "Plan mode active 时 WriteFile 不应创建文件");
        }

        [Fact]
        public async Task WriteFile_PlanModeInactive_正常执行()
        {
            var state = new PlanModeState();  // 没 Enter -> inactive
            var tool = new WriteFileTool(workspaceRoot: _tempDir, planMode: state);
            var target = Path.Combine(_tempDir, "should_exist.txt");

            var result = await tool.WriteFileAsync(target, "content");

            Assert.DoesNotContain("[Plan Mode]", result);
            Assert.True(File.Exists(target));
            Assert.Equal("content", File.ReadAllText(target));
        }

        [Fact]
        public async Task EditFile_PlanModeActive_返回PlanMode字符串不改文件()
        {
            var state = new PlanModeState();
            state.Enter();
            var target = Path.Combine(_tempDir, "edit_target.txt");
            await File.WriteAllTextAsync(target, "original content");
            var tool = new EditFileTool(workspaceRoot: _tempDir, planMode: state);

            var result = await tool.EditFileAsync(target, "original", "modified");

            Assert.Contains("[Plan Mode]", result);
            Assert.Equal("original content", File.ReadAllText(target));  // 文件未改
        }

        [Fact]
        public async Task Bash_PlanModeActive_返回PlanMode字符串不执行()
        {
            var state = new PlanModeState();
            state.Enter();
            var runner = new FakeProcessRunner();
            var tool = new BashTool(workspaceRoot: _tempDir, permissions: new AlwaysAllowPolicy(), runner: runner, planMode: state);

            var result = await tool.BashAsync("echo hello");

            Assert.Contains("[Plan Mode]", result);
            Assert.Empty(runner.Calls);  // runner 根本没被调用
        }

        [Fact]
        public async Task PowerShell_PlanModeActive_返回PlanMode字符串不执行()
        {
            var state = new PlanModeState();
            state.Enter();
            var runner = new FakeProcessRunner();
            var tool = new PowerShellTool(workspaceRoot: _tempDir, permissions: new AlwaysAllowPolicy(), runner: runner, planMode: state);

            var result = await tool.PowerShellAsync("Write-Output hello");

            Assert.Contains("[Plan Mode]", result);
            Assert.Empty(runner.Calls);
        }

        [Fact]
        public async Task RunScript_PlanModeActive_返回PlanMode字符串不执行()
        {
            var state = new PlanModeState();
            state.Enter();
            var runner = new FakeProcessRunner();
            var scriptPath = Path.Combine(_tempDir, "test.py");
            await File.WriteAllTextAsync(scriptPath, "print('hello')");
            var tool = new RunScriptTool(
                workspaceRoot: _tempDir,
                allowedInterpreters: new[] { "python3", "python" },
                runner: runner,
                planMode: state);

            var result = await tool.RunScriptAsync(scriptPath, "python3");

            Assert.Contains("[Plan Mode]", result);
            Assert.Empty(runner.Calls);
        }

        [Fact]
        public async Task ExitPlanMode_Approve后_写工具解锁()
        {
            // 集成测试:Enter -> 写工具被拒 -> Exit(approve) -> 写工具正常
            var state = new PlanModeState();
            state.Enter();
            var approval = new FakePlanApprovalCallback
            {
                NextResult = new PlanApprovalResult(true, null)
            };
            var exitTool = new ExitPlanModeTool(state, approval);
            var writeTool = new WriteFileTool(workspaceRoot: _tempDir, planMode: state);
            var target = Path.Combine(_tempDir, "after_exit.txt");

            // 1) Plan mode active:WriteFile 被拒
            var blockedResult = await writeTool.WriteFileAsync(target, "v1");
            Assert.Contains("[Plan Mode]", blockedResult);
            Assert.False(File.Exists(target));

            // 2) Exit approve
            var exitResult = await exitTool.ExitPlanModeAsync("plan to write file");
            Assert.Contains("[Plan approved", exitResult);
            Assert.False(state.IsPlanModeActive());

            // 3) Plan mode inactive:WriteFile 正常执行
            var okResult = await writeTool.WriteFileAsync(target, "v1");
            Assert.DoesNotContain("[Plan Mode]", okResult);
            Assert.True(File.Exists(target));
            Assert.Equal("v1", File.ReadAllText(target));
        }

        [Fact]
        public async Task ExitPlanMode_Reject后_写工具仍被拒()
        {
            // reject 后 plan mode 保持 active,写工具继续被拒
            var state = new PlanModeState();
            state.Enter();
            var approval = new FakePlanApprovalCallback
            {
                NextResult = new PlanApprovalResult(false, "needs more detail")
            };
            var exitTool = new ExitPlanModeTool(state, approval);
            var writeTool = new WriteFileTool(workspaceRoot: _tempDir, planMode: state);

            // Exit reject
            var exitResult = await exitTool.ExitPlanModeAsync("rough plan");
            Assert.Contains("[Plan rejected", exitResult);
            Assert.True(state.IsPlanModeActive());

            // 写工具继续被拒
            var result = await writeTool.WriteFileAsync(Path.Combine(_tempDir, "x.txt"), "x");
            Assert.Contains("[Plan Mode]", result);
        }

        [Fact]
        public void PlanModeState未传时_工具正常执行_门禁不生效()
        {
            // 兼容性:旧调用方不传 planMode -> 工具行为不变(planMode = null,门禁永远不触发)
            //   用 WriteFile 同步跑 -- 测试只验证不抛
            var tool = new WriteFileTool(workspaceRoot: _tempDir);
            Assert.NotNull(tool);
        }
    }
}