using ClawCode.Core.PlanMode;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ClawCode.Tests.PlanMode
{
    /// <summary>
    /// PlanModeState 单例状态机测试 -- Phase 1 验证清单。
    /// 覆盖 Enter/Exit/SetPlan/IsPlanModeActive + 多线程并发。
    /// </summary>
    public class PlanModeStateTests
    {
        [Fact]
        public void Enter_后IsPlanModeActive返True()
        {
            var state = new PlanModeState();
            Assert.False(state.IsPlanModeActive());

            state.Enter();
            Assert.True(state.IsPlanModeActive());
        }

        [Fact]
        public void Exit_后IsPlanModeActive返False且Plan清空()
        {
            var state = new PlanModeState();
            state.Enter();
            state.SetPlan("some plan");

            state.Exit();

            Assert.False(state.IsPlanModeActive());
            Assert.Null(state.GetPlan());
            Assert.Null(state.GetEnteredAt());
        }

        [Fact]
        public void SetPlan_Inactive时抛InvalidOperationException()
        {
            var state = new PlanModeState();
            Assert.False(state.IsPlanModeActive());

            var ex = Assert.Throws<InvalidOperationException>(() => state.SetPlan("plan"));
            Assert.Contains("plan mode", ex.Message);
        }

        [Fact]
        public void SetPlan_空字符串抛ArgumentException()
        {
            var state = new PlanModeState();
            state.Enter();

            Assert.Throws<ArgumentException>(() => state.SetPlan(""));
            Assert.Throws<ArgumentException>(() => state.SetPlan("   "));
            Assert.Throws<ArgumentNullException>(() => state.SetPlan(null!));
        }

        [Fact]
        public void SetPlan_Active时存plan成功()
        {
            var state = new PlanModeState();
            state.Enter();

            state.SetPlan("Plan v1");

            Assert.Equal("Plan v1", state.GetPlan());
        }

        [Fact]
        public void Enter_幂等_重复Enter不抛时间刷新()
        {
            var state = new PlanModeState();
            state.Enter();
            var firstAt = state.GetEnteredAt();

            Thread.Sleep(10);  // 间隔足够让时间戳不同
            state.Enter();   // 再次 Enter:不应抛

            var secondAt = state.GetEnteredAt();
            Assert.NotNull(firstAt);
            Assert.NotNull(secondAt);
            Assert.True(secondAt > firstAt, "Enter 应该刷新时间戳");
        }

        [Fact]
        public void Exit_Inactive时调用安全()
        {
            var state = new PlanModeState();
            // 没 Enter 直接 Exit:不应抛,状态保持 inactive
            state.Exit();

            Assert.False(state.IsPlanModeActive());
        }

        [Fact]
        public void 并发EnterExit_线程安全无异常()
        {
            var state = new PlanModeState();
            var errors = new ConcurrentBag<Exception>();

            Parallel.For(0, 100, i =>
            {
                try
                {
                    if (i % 2 == 0) state.Enter();
                    else state.Exit();
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });

            Assert.Empty(errors);
            // 最终状态不强制(invariant 不强制,因为并发顺序不定),只要不抛
        }

        [Fact]
        public void 并发SetPlan跟读线程_不抛异常()
        {
            var state = new PlanModeState();
            state.Enter();
            var errors = new ConcurrentBag<Exception>();

            Parallel.For(0, 200, i =>
            {
                try
                {
                    if (i % 3 == 0) state.SetPlan($"plan {i}");
                    else if (i % 3 == 1) _ = state.GetPlan();
                    else _ = state.IsPlanModeActive();
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });

            Assert.Empty(errors);
        }

        // ============== Phase 26.5:PlanId + PlanFilePath ==============

        [Fact]
        public void Enter_首次进入生成PlanId_6字符base36()
        {
            var state = new PlanModeState();

            Assert.Null(state.GetPlanId());

            state.Enter();

            var planId = state.GetPlanId();
            Assert.NotNull(planId);
            Assert.Equal(6, planId!.Length);
            // base36 = [0-9a-z]
            foreach (var c in planId)
            {
                Assert.True((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z'),
                    $"char '{c}' is not base36");
            }
        }

        [Fact]
        public void Enter_已Active时不重新生成PlanId()
        {
            var state = new PlanModeState();
            state.Enter();
            var firstId = state.GetPlanId();

            state.Enter();   // 重复 Enter

            Assert.Equal(firstId, state.GetPlanId());
        }

        [Fact]
        public void Exit_后PlanId清空()
        {
            var state = new PlanModeState();
            state.Enter();
            var firstId = state.GetPlanId();
            Assert.NotNull(firstId);

            state.Exit();

            Assert.Null(state.GetPlanId());
        }

        [Fact]
        public void Exit再Enter_生成新PlanId()
        {
            var state = new PlanModeState();
            state.Enter();
            var firstId = state.GetPlanId();

            state.Exit();
            state.Enter();
            var secondId = state.GetPlanId();

            Assert.NotNull(secondId);
            Assert.NotEqual(firstId, secondId);
        }

        [Fact]
        public void SetPlanFilePath_Active时存路径_Exit后清空()
        {
            var state = new PlanModeState();
            state.Enter();

            state.SetPlanFilePath("/tmp/plan-abc123.md");
            Assert.Equal("/tmp/plan-abc123.md", state.GetPlanFilePath());

            state.Exit();
            Assert.Null(state.GetPlanFilePath());
        }

        [Fact]
        public void SetPlanFilePath_Inactive时抛InvalidOperationException()
        {
            var state = new PlanModeState();

            Assert.Throws<InvalidOperationException>(() => state.SetPlanFilePath("/tmp/x.md"));
        }

        [Fact]
        public void SetPlanFilePath_空字符串抛ArgumentException()
        {
            var state = new PlanModeState();
            state.Enter();

            Assert.Throws<ArgumentNullException>(() => state.SetPlanFilePath(null!));
            Assert.Throws<ArgumentException>(() => state.SetPlanFilePath(""));
            Assert.Throws<ArgumentException>(() => state.SetPlanFilePath("   "));
        }
    }
}