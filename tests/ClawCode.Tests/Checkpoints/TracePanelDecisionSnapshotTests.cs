using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.TUI.Rendering;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ClawCode.Tests.Checkpoints
{
    /// <summary>
    /// TracePanel 的 Phase C 测试 —— 只测 SnapshotDecisions:
    ///   1) 空缓冲返回空列表
    ///   2) 只含 DecisionRecorded(其他事件被过滤掉)
    ///   3) 顺序保持(enqueue 顺序)
    ///   4) 环形缓冲挤掉老决策(MaxEvents=200,这里手动模拟)
    /// 不测渲染:渲染涉及 Spectre.Console + ConsoleGate,不在单元测试范围内
    /// </summary>
    public class TracePanelDecisionSnapshotTests
    {
        [Fact]
        public void 空缓冲_SnapshotDecisions_返回空列表()
        {
            var panel = new TracePanel();
            var snapshot = panel.SnapshotDecisions();

            Assert.Empty(snapshot);
        }

        [Fact]
        public void 混合事件_只返回DecisionRecorded()
        {
            var panel = new TracePanel();
            // 推 6 种 Phase 8 事件 + 2 条 Phase C 决策
            //   SnapshotDecisions 应该只返回 DecisionRecorded,其他事件被过滤掉
            panel.Append(new FrameworkEvent.SessionStarted(
                new AgentId("a-1"), new SessionId("s-1")));
            panel.Append(new FrameworkEvent.TextEmitted("hello"));
            panel.Append(new FrameworkEvent.ToolInvoking("Bash", "{}"));
            panel.Append(new FrameworkEvent.ToolCompleted("Bash", false, 50));
            panel.Append(new FrameworkEvent.AwaitingApproval("Bash", "{}"));
            panel.Append(new FrameworkEvent.ApprovalResolved("Bash", true));
            panel.Append(new FrameworkEvent.DecisionRecorded("tool.invoke", "Bash(ls)", "called", 0));
            panel.Append(new FrameworkEvent.DecisionRecorded("tool.completed", "Bash", "success", 50));

            var snapshot = panel.SnapshotDecisions();

            Assert.Equal(2, snapshot.Count);
            Assert.All(snapshot, d => Assert.IsType<FrameworkEvent.DecisionRecorded>(d));
            Assert.Equal("tool.invoke", snapshot[0].Decision);
            Assert.Equal("tool.completed", snapshot[1].Decision);
        }

        [Fact]
        public void 顺序保持_enqueue顺序返回()
        {
            // 验证 ConcurrentQueue.ToArray 的顺序保证(enqueue 顺序 = dequeue 顺序)
            //   /checkpoint 看决策时,人能按时间顺序回放"先调了啥,后调了啥"
            var panel = new TracePanel();
            for (var i = 0; i < 10; i++)
            {
                panel.Append(new FrameworkEvent.DecisionRecorded(
                    Decision: $"step.{i}",
                    Context: $"context-{i}",
                    Outcome: i % 2 == 0 ? "success" : "error",
                    DurationMs: i * 10));
            }

            var snapshot = panel.SnapshotDecisions();

            Assert.Equal(10, snapshot.Count);
            for (var i = 0; i < 10; i++)
            {
                Assert.Equal($"step.{i}", snapshot[i].Decision);
                Assert.Equal($"context-{i}", snapshot[i].Context);
            }
        }

        [Fact]
        public void 环形缓冲_超200条_老的被挤掉()
        {
            // MaxEnvents=200(私有 const,测试不直接改,但行为可观察)
            //   推 250 条 → 缓冲只保留最近 200 条 → SnapshotDecisions 也只剩 200 条
            //   最老的 50 条(step.0 ~ step.49)被挤掉,step.50 起开始保留
            var panel = new TracePanel();
            for (var i = 0; i < 250; i++)
            {
                panel.Append(new FrameworkEvent.DecisionRecorded(
                    Decision: $"step.{i}",
                    Context: "",
                    Outcome: "ok",
                    DurationMs: 0));
            }

            var snapshot = panel.SnapshotDecisions();

            Assert.Equal(200, snapshot.Count);
            // 最老的应该是 step.50(前面 50 条被挤掉)
            Assert.Equal("step.50", snapshot[0].Decision);
            // 最新的是 step.249
            Assert.Equal("step.249", snapshot[199].Decision);
        }

        [Fact]
        public void TotalReceived_计数不受环形缓冲影响()
        {
            // TotalReceived 是累计计数,即使老事件被挤掉,总数仍然准确
            //   /trace 状态行用这个显示"自启动以来收到 N 条事件"
            var panel = new TracePanel();
            for (var i = 0; i < 250; i++)
            {
                panel.Append(new FrameworkEvent.DecisionRecorded(
                    Decision: $"step.{i}",
                    Context: "",
                    Outcome: "ok",
                    DurationMs: 0));
            }

            Assert.Equal(250, panel.TotalReceived);
        }
    }
}
