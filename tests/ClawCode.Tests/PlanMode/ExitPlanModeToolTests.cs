using ClawCode.Agents.Tools;
using ClawCode.Core.PlanMode;
using ClawCode.Tests.TestHelpers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.Tests.PlanMode
{
    /// <summary>
    /// ExitPlanModeTool 测试 -- Phase 3 验证清单。
    /// 覆盖参数校验 / 状态校验 / approve 路径 / reject 路径 / 拒绝反馈兜底 / trace。
    /// </summary>
    public class ExitPlanModeToolTests
    {
        [Fact]
        public async Task plan空时返Error且不调Approval()
        {
            var state = new PlanModeState();
            var approval = new FakePlanApprovalCallback();
            var tool = new ExitPlanModeTool(state, approval);

            var result = await tool.ExitPlanModeAsync("   ");

            Assert.Contains("[Error]", result);
            Assert.Contains("non-empty", result);
            Assert.Equal(0, approval.CallCount);  // approval 完全没被调用
        }

        [Fact]
        public async Task 非Active时返Error且不调Approval()
        {
            var state = new PlanModeState();  // 没 Enter
            var approval = new FakePlanApprovalCallback();
            var tool = new ExitPlanModeTool(state, approval);

            var result = await tool.ExitPlanModeAsync("some plan content here");

            Assert.Contains("[Error]", result);
            Assert.Contains("Not in plan mode", result);
            Assert.Equal(0, approval.CallCount);
        }

        [Fact]
        public async Task Approve_状态翻False且返回Approved字符串()
        {
            var state = new PlanModeState();
            state.Enter();
            var approval = new FakePlanApprovalCallback
            {
                NextResult = new PlanApprovalResult(true, null)
            };
            var tool = new ExitPlanModeTool(state, approval);

            var result = await tool.ExitPlanModeAsync("implement X by doing A B C");

            Assert.False(state.IsPlanModeActive());
            Assert.Contains("[Plan approved", result);
            Assert.Equal(1, approval.CallCount);
            Assert.Equal("implement X by doing A B C", approval.LastPlan);
        }

        [Fact]
        public async Task Reject_留Active且返回反馈内容()
        {
            var state = new PlanModeState();
            state.Enter();
            var approval = new FakePlanApprovalCallback
            {
                NextResult = new PlanApprovalResult(false, "too risky, add rollback plan first")
            };
            var tool = new ExitPlanModeTool(state, approval);

            var result = await tool.ExitPlanModeAsync("some plan");

            Assert.True(state.IsPlanModeActive());  // 关键:reject 时留 active,LLM 继续优化
            Assert.Contains("[Plan rejected", result);
            Assert.Contains("too risky, add rollback plan first", result);
        }

        [Fact]
        public async Task Reject_无反馈时返兜底文案()
        {
            var state = new PlanModeState();
            state.Enter();
            var approval = new FakePlanApprovalCallback
            {
                NextResult = new PlanApprovalResult(false, null)
            };
            var tool = new ExitPlanModeTool(state, approval);

            var result = await tool.ExitPlanModeAsync("some plan");

            Assert.True(state.IsPlanModeActive());
            Assert.Contains("No specific feedback", result);
        }

        [Fact]
        public async Task Approve路径_发PlanModeApprovalRequested跟PlanModeExited事件()
        {
            var state = new PlanModeState();
            state.Enter();
            var approval = new FakePlanApprovalCallback
            {
                NextResult = new PlanApprovalResult(true, null)
            };
            var trace = new FakeFrameworkTrace();
            var tool = new ExitPlanModeTool(state, approval, trace);
            var plan = "a longer plan with more content than 60 chars to test preview truncation behavior";

            await tool.ExitPlanModeAsync(plan);

            var published = trace.ReadAllPublished();
            Assert.Contains(published, e => e is PlanModeApprovalRequested);
            Assert.Contains(published, e => e is PlanModeExited { Approved: true });

            // plan 长度 + preview 截断到 60
            var req = published.OfType<PlanModeApprovalRequested>().Single();
            Assert.Equal(plan.Length, req.PlanLength);
            Assert.Equal(60, req.PlanPreview.Length);
            Assert.Equal(plan.Substring(0, 60), req.PlanPreview);
        }

        [Fact]
        public async Task Reject路径_发PlanModeExited带Feedback()
        {
            var state = new PlanModeState();
            state.Enter();
            var approval = new FakePlanApprovalCallback
            {
                NextResult = new PlanApprovalResult(false, "needs error handling")
            };
            var trace = new FakeFrameworkTrace();
            var tool = new ExitPlanModeTool(state, approval, trace);

            await tool.ExitPlanModeAsync("plan");

            var published = trace.ReadAllPublished();
            var exited = Assert.Single(published.OfType<PlanModeExited>());
            Assert.False(exited.Approved);
            Assert.Equal("needs error handling", exited.Feedback);
        }

        [Fact]
        public void Create工厂返回的AIFunctionName是ExitPlanMode()
        {
            var state = new PlanModeState();
            var approval = new FakePlanApprovalCallback();
            var fn = ExitPlanModeTool.Create(state, approval);
            Assert.Equal("ExitPlanMode", fn.Name);
        }

        // ============== PlanFileStore 集成(Phase 26.5)==============
        // 验证 plan 落盘行为:写到 ~/.clawcode/plans/plan-<shortid>.md + 返回值带路径 + 覆盖同文件 + 落盘失败不阻塞审批

        [Fact]
        public async Task Approve_有Store时_Plan落盘且返回值含Path()
        {
            var dir = NewTempDir();
            try
            {
                var state = new PlanModeState();
                state.Enter();
                var planId = state.GetPlanId();
                Assert.False(string.IsNullOrEmpty(planId));   // Enter 后必须生成 PlanId

                var store = new PlanFileStore(dir);
                var approval = new FakePlanApprovalCallback
                {
                    NextResult = new PlanApprovalResult(true, null)
                };
                var tool = new ExitPlanModeTool(state, approval, store: store);
                var plan = "# Test Plan\n\nimplement X by doing A B C";

                var result = await tool.ExitPlanModeAsync(plan);

                // 文件存在 + 路径形如 plan-<6字符base36>.md
                var expectedPath = Path.Combine(dir, $"plan-{planId}.md");
                Assert.True(System.IO.File.Exists(expectedPath), $"expected file at {expectedPath}");
                var content = System.IO.File.ReadAllText(expectedPath);
                Assert.Contains("plan_id: " + planId, content);
                Assert.Contains("created_at:", content);
                Assert.Contains(plan, content);

                // 返回值含路径 (state.GetPlanFilePath 在 Exit 后已被清空,所以只能从返回值断言)
                Assert.Contains("[Plan approved", result);
                Assert.Contains("Plan saved to: " + expectedPath, result);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public async Task Reject_有Store时_Plan落盘且返回值含Path()
        {
            var dir = NewTempDir();
            try
            {
                var state = new PlanModeState();
                state.Enter();
                var planId = state.GetPlanId();

                var store = new PlanFileStore(dir);
                var approval = new FakePlanApprovalCallback
                {
                    NextResult = new PlanApprovalResult(false, "add error handling")
                };
                var tool = new ExitPlanModeTool(state, approval, store: store);

                var result = await tool.ExitPlanModeAsync("plan v1");

                var expectedPath = Path.Combine(dir, $"plan-{planId}.md");
                Assert.True(System.IO.File.Exists(expectedPath));
                Assert.Contains("Plan saved to: " + expectedPath, result);
                Assert.Contains("[Plan rejected", result);
                Assert.Contains("add error handling", result);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public async Task 多次Exit同会话_PlanId稳定_文件覆盖()
        {
            var dir = NewTempDir();
            try
            {
                var state = new PlanModeState();
                state.Enter();
                var firstPlanId = state.GetPlanId();

                var store = new PlanFileStore(dir);
                var approval = new FakePlanApprovalCallback();

                // 第一次 reject
                approval.NextResult = new PlanApprovalResult(false, "feedback 1");
                var tool = new ExitPlanModeTool(state, approval, store: store);
                await tool.ExitPlanModeAsync("plan v1");

                // reject 后 PlanId 不变(同一次 plan mode 会话)
                Assert.Equal(firstPlanId, state.GetPlanId());

                // 第二次 reject (覆盖同文件)
                approval.NextResult = new PlanApprovalResult(false, "feedback 2");
                await tool.ExitPlanModeAsync("plan v2 longer content");

                // 只生成一个文件,内容是最新版本
                var files = System.IO.Directory.GetFiles(dir, "plan-*.md");
                Assert.Single(files);
                Assert.Equal($"plan-{firstPlanId}.md", Path.GetFileName(files[0]));
                var content = System.IO.File.ReadAllText(files[0]);
                Assert.Contains("plan v2 longer content", content);
                Assert.DoesNotContain("plan v1\"", content);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public async Task Exit后重新Enter_新PlanId新文件()
        {
            var dir = NewTempDir();
            try
            {
                var state = new PlanModeState();
                state.Enter();
                var firstPlanId = state.GetPlanId();

                var store = new PlanFileStore(dir);
                var approval = new FakePlanApprovalCallback
                {
                    NextResult = new PlanApprovalResult(true, null)
                };
                var tool = new ExitPlanModeTool(state, approval, store: store);
                await tool.ExitPlanModeAsync("first plan");

                // 第一次 Exit 后 PlanId 清空
                Assert.False(state.IsPlanModeActive());
                Assert.Null(state.GetPlanId());

                // 重新 Enter -- 生成新 PlanId
                state.Enter();
                var secondPlanId = state.GetPlanId();
                Assert.NotNull(secondPlanId);
                Assert.NotEqual(firstPlanId, secondPlanId);

                // 第二次 ExitPlanMode 写新文件
                approval.NextResult = new PlanApprovalResult(true, null);
                await tool.ExitPlanModeAsync("second plan");

                var files = System.IO.Directory.GetFiles(dir, "plan-*.md");
                Assert.Equal(2, files.Length);
                Assert.Contains($"plan-{firstPlanId}.md", files[0] + files[1]);
                Assert.Contains($"plan-{secondPlanId}.md", files[0] + files[1]);
            }
            finally { TryDeleteDir(dir); }
        }

        [Fact]
        public async Task 无Store时_不落盘且返回值不含Path()
        {
            var state = new PlanModeState();
            state.Enter();
            var approval = new FakePlanApprovalCallback
            {
                NextResult = new PlanApprovalResult(true, null)
            };
            var tool = new ExitPlanModeTool(state, approval);  // 不传 store

            var result = await tool.ExitPlanModeAsync("plan content");

            Assert.Contains("[Plan approved", result);
            Assert.DoesNotContain("Plan saved to:", result);
            Assert.Null(state.GetPlanFilePath());
        }

        [Fact]
        public async Task 落盘失败_不阻塞审批_且返回值不含Path()
        {
            var dir = NewTempDir();
            try
            {
                var state = new PlanModeState();
                state.Enter();

                // 构造一个会让 Write 失败的 store:用一个 read-only 文件当目录(Windows 下"目录已存在为文件"抛 UnauthorizedAccess)
                //   跨平台简单方式:把 store 指向一个文件路径而不是目录
                //   但 PlanFileStore 构造允许任何 string,这里直接传一个会写失败的位置
                //   更可靠:传一个含非法字符的目录(Windows 下 ":" 之类)
                var bogusStore = new PlanFileStore(@"Z:\nonexistent\path\that\cant\exist\plans");
                var approval = new FakePlanApprovalCallback
                {
                    NextResult = new PlanApprovalResult(true, null)
                };
                var tool = new ExitPlanModeTool(state, approval, store: bogusStore);

                var result = await tool.ExitPlanModeAsync("plan content");

                // 审批流程仍走完 -- approve 翻 active=false + 返回 approved
                Assert.False(state.IsPlanModeActive());
                Assert.Contains("[Plan approved", result);
                // 落盘失败时不附路径
                Assert.DoesNotContain("Plan saved to:", result);
            }
            finally { TryDeleteDir(dir); }
        }

        // 测试辅助:临时目录隔离
        private static string NewTempDir()
        {
            return Path.Combine(Path.GetTempPath(), "clawcode-plans-test-" + Guid.NewGuid().ToString("N"));
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true); } catch { }
        }
    }
}