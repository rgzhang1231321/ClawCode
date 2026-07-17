using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.Tests.PlanMode
{
    /// <summary>
    /// EnterPlanModeTool 测试 -- Phase 2 验证清单。
    /// </summary>
    public class EnterPlanModeToolTests
    {
        [Fact]
        public async Task 调用后IsActive返True且返回字符串含PlanModeEntered()
        {
            var state = new PlanModeState();
            var trace = new FakeFrameworkTrace();
            var tool = new EnterPlanModeTool(state, trace);

            var result = await tool.EnterPlanModeAsync("implementing feature X");

            Assert.True(state.IsPlanModeActive());
            Assert.Contains("[Plan mode entered", result);
            Assert.Contains("ExitPlanMode", result);
        }

        [Fact]
        public async Task 已Active时再调返AlreadyInPlanMode()
        {
            var state = new PlanModeState();
            state.Enter();
            var tool = new EnterPlanModeTool(state);

            var result = await tool.EnterPlanModeAsync();

            Assert.Contains("[Already in plan mode", result);
        }

        [Fact]
        public async Task 调用发PlanModeEnteredTraceEvent()
        {
            var state = new PlanModeState();
            var trace = new FakeFrameworkTrace();
            var tool = new EnterPlanModeTool(state, trace);

            await tool.EnterPlanModeAsync("my reason");

            var published = trace.ReadAllPublished();
            var entered = Assert.Single(published.OfType<PlanModeEntered>());
            Assert.Equal("my reason", entered.Reason);
        }

        [Fact]
        public async Task reason为null时Trace事件Reason也为null()
        {
            var state = new PlanModeState();
            var trace = new FakeFrameworkTrace();
            var tool = new EnterPlanModeTool(state, trace);

            await tool.EnterPlanModeAsync();

            var published = trace.ReadAllPublished();
            var entered = Assert.Single(published.OfType<PlanModeEntered>());
            Assert.Null(entered.Reason);
        }

        [Fact]
        public void Create工厂返回的AIFunctionName是EnterPlanMode()
        {
            var state = new PlanModeState();
            var fn = EnterPlanModeTool.Create(state);
            Assert.Equal("EnterPlanMode", fn.Name);
        }

        [Fact]
        public async Task trace为null时不抛()
        {
            // 不传 trace 也不应该崩 -- 工具内部检查 _trace is not null
            var state = new PlanModeState();
            var tool = new EnterPlanModeTool(state, trace: null);

            var result = await tool.EnterPlanModeAsync("test");

            Assert.True(state.IsPlanModeActive());
            Assert.Contains("[Plan mode entered", result);
        }
    }
}