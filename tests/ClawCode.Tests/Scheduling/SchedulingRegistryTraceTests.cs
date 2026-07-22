using System.Text.RegularExpressions;
using ClawCode.Agents.Scheduling;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 14 测试 -- SchedulingRegistry 关键操作发 DecisionRecorded trace 事件:
///   - add/remove: cron + wakeup + monitor 三类
///   - cancel: monitor
///   - fire: cron + wakeup(tick loop 实际 fire)
///   - _trace 为 null 时不抛
///   - 字段格式(decision/context/outcome) 跟现有约定对齐
/// </summary>
public class SchedulingRegistryTraceTests
{
    // ============================================================
    // 1) cron add
    // ============================================================
    [Fact]
    public void TryAddCron_成功_Publish调度CronAdd事件()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            registry.TryAddCron("*/5 * * * *", "test desc", "say tick", "Asia/Shanghai",
                oneShot: false, out var id, out _, out _);

            var drs = trace.ReadAllPublished().OfType<FrameworkEvent.DecisionRecorded>().ToList();
            var addDr = drs.SingleOrDefault(d => d.Decision == "scheduling.cron.add");
            Assert.NotNull(addDr);
            Assert.Equal($"id={id}", addDr!.Outcome);
            Assert.Contains("*/5 * * * *", addDr.Context);
            Assert.Contains("Asia/Shanghai", addDr.Context);
            Assert.Contains("say tick", addDr.Context);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 2) cron add 失败 (MaxJobs) -- 不发 trace
    // ============================================================
    [Fact]
    public void TryAddCron_超MaxJobs_不发Trace()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { MaxJobs = 1, PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            registry.TryAddCron("*/5 * * * *", "a", "p", "", false, out _, out _, out _);
            // 第二个超限
            registry.TryAddCron("*/10 * * * *", "b", "p", "", false, out _, out _, out _);

            var cronAdds = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.cron.add")
                .ToList();
            Assert.Single(cronAdds);  // 只有第一个 add
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 3) cron remove 成功 + 失败
    // ============================================================
    [Fact]
    public void TryRemoveCron_成功_PublishOk_Remove失败_PublishError()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            registry.TryAddCron("*/5 * * * *", "d", "p", "", false, out var id, out _, out _);
            registry.TryRemoveCron(id!, out _);
            registry.TryRemoveCron("cron-bogus", out _);

            var removes = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.cron.remove")
                .ToList();
            Assert.Equal(2, removes.Count);
            Assert.Equal("ok", removes[0].Outcome);
            Assert.Equal($"id={id}", removes[0].Context);
            Assert.Contains("error=", removes[1].Outcome);
            Assert.Equal("id=cron-bogus", removes[1].Context);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 4) wakeup add/remove
    // ============================================================
    [Fact]
    public void TryAddRemoveWakeup_Publish对应Trace()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            var fireAt = DateTimeOffset.UtcNow.AddSeconds(60);
            registry.TryAddWakeup(fireAt, "remind me", "ping me later", out var id, out _);
            registry.TryRemoveWakeup(id!, out _);
            registry.TryRemoveWakeup("wakeup-bogus", out _);

            var events = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision.StartsWith("scheduling.wakeup."))
                .ToList();
            Assert.Equal(3, events.Count);
            Assert.Equal("scheduling.wakeup.add", events[0].Decision);
            Assert.Equal($"id={id}", events[0].Outcome);
            Assert.Contains("remind me", events[0].Context);
            Assert.Equal("scheduling.wakeup.remove", events[1].Decision);
            Assert.Equal("ok", events[1].Outcome);
            Assert.Equal("scheduling.wakeup.remove", events[2].Decision);
            Assert.Contains("error=", events[2].Outcome);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 5) monitor add (成功 + id 冲突)
    // ============================================================
    [Fact]
    public void AddMonitor_成功AndId冲突_各发一条Trace()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            var job1 = NewMonitor("mon-aaaaaa");
            Assert.True(registry.AddMonitor(job1));

            // 第二次加同 id 应该失败(id-conflict)且不覆盖
            var job2 = NewMonitor("mon-aaaaaa");
            Assert.False(registry.AddMonitor(job2));
            Assert.Same(job1, registry.GetMonitor("mon-aaaaaa"));

            var adds = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.monitor.add")
                .ToList();
            Assert.Equal(2, adds.Count);
            Assert.Equal("id=mon-aaaaaa", adds[0].Outcome);
            Assert.Equal("id-conflict id=mon-aaaaaa", adds[1].Outcome);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 6) monitor cancel (成功 + 未知)
    // ============================================================
    [Fact]
    public void CancelMonitor_PublishCancelTrace()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            var job = NewMonitor("mon-bbbbbb");
            registry.AddMonitor(job);

            registry.CancelMonitor("mon-bbbbbb");
            registry.CancelMonitor("mon-unknown");

            var cancels = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.monitor.cancel")
                .ToList();
            Assert.Equal(2, cancels.Count);
            Assert.Equal("id=mon-bbbbbb", cancels[0].Context);
            Assert.Equal("ok", cancels[0].Outcome);
            Assert.Equal("id=mon-unknown", cancels[1].Context);
            Assert.Equal("not-found", cancels[1].Outcome);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 7) monitor remove
    // ============================================================
    [Fact]
    public void TryRemoveMonitor_PublishRemoveTrace()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            var job = NewMonitor("mon-cccccc");
            registry.AddMonitor(job);

            registry.TryRemoveMonitor("mon-cccccc", out _);
            registry.TryRemoveMonitor("mon-bogus", out _);

            var removes = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.monitor.remove")
                .ToList();
            Assert.Equal(2, removes.Count);
            Assert.Equal("ok", removes[0].Outcome);
            Assert.Contains("error=", removes[1].Outcome);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 8) cron fire -- tick loop 触发后发 scheduling.cron.fire
    // ============================================================
    [Fact]
    public async Task TickAsync_Cron到期_Publish调度CronFire事件()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: NullAgentInjector.Instance, trace: trace, persistence: store);
        try
        {
            // 每 1 秒,几秒内必 fire
            registry.TryAddCron("*/5 * * * * *", "tick", "say tick", "", oneShot: false, out var id, out _, out _);

            registry.Start();
            // 等最多 10 秒 -- 跟 wakeup 测试对齐(全量并行时 cron tick 调度可能慢)
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var fires = trace.ReadAllPublished()
                    .OfType<FrameworkEvent.DecisionRecorded>()
                    .Where(d => d.Decision == "scheduling.cron.fire")
                    .ToList();
                if (fires.Count > 0)
                {
                    Assert.Equal($"id={id}", fires[0].Context.Split(" prompt=")[0]);
                    Assert.Equal("injected", fires[0].Outcome);
                    return;
                }
                await Task.Delay(200);
            }
            Assert.Fail("expected scheduling.cron.fire within 5s");
        }
        finally { await registry.DisposeAsync(); }
    }

    // ============================================================
    // 9) wakeup fire -- 1.5s 后 fire
    // ============================================================
    [Fact]
    public async Task TickAsync_Wakeup到期_Publish调度WakeupFire事件()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: NullAgentInjector.Instance, trace: trace, persistence: store);
        try
        {
            registry.TryAddWakeup(
                DateTimeOffset.UtcNow.AddSeconds(1),
                "wake me up", "ping", out var id, out _);

            registry.Start();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var fires = trace.ReadAllPublished()
                    .OfType<FrameworkEvent.DecisionRecorded>()
                    .Where(d => d.Decision == "scheduling.wakeup.fire")
                    .ToList();
                if (fires.Count > 0)
                {
                    Assert.Contains("wake me up", fires[0].Context);
                    Assert.Equal("injected", fires[0].Outcome);
                    return;
                }
                await Task.Delay(200);
            }
            Assert.Fail("expected scheduling.wakeup.fire within 5s");
        }
        finally { await registry.DisposeAsync(); }
    }

    // ============================================================
    // 10) _trace null 不抛 (回归 -- trace 应当是可选的)
    // ============================================================
    [Fact]
    public void TryAddCron_Trace为Null_不抛正常完成()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: null, persistence: store);
        try
        {
            // 不传 trace,add/remove/fire 都不应抛
            var ok = registry.TryAddCron("*/5 * * * *", "d", "p", "", false, out var id, out _, out _);
            Assert.True(ok);
            Assert.True(registry.TryRemoveCron(id!, out _));
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 11) Phase 17: cron prompt 含 "Load skill X" 时发 skill.reference trace
    // ============================================================
    [Fact]
    public void TryAddCron_Prompt含LoadSkill引用_发SkillReferenceTrace()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            registry.TryAddCron(
                "*/10 * * * *", "d",
                "Load skill git-commit then review staged changes",
                "UTC", false, out var id, out _, out _);

            var drs = trace.ReadAllPublished().OfType<FrameworkEvent.DecisionRecorded>().ToList();
            var skillRefs = drs.Where(d => d.Decision == "scheduling.skill.reference").ToList();
            var one = Assert.Single(skillRefs);
            Assert.Equal($"kind=cron id={id} skillName=git-commit", one.Context);
            Assert.Equal("referenced", one.Outcome);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 12) Phase 17: 多个 "Load skill X" 引用 -> 多个 trace 事件
    // ============================================================
    [Fact]
    public void TryAddCron_多个LoadSkill引用_发多个Trace事件()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            registry.TryAddCron(
                "*/15 * * * *", "d",
                "Load skill alpha then do X; later Load skill beta-1 then do Y",
                "UTC", false, out _, out _, out _);

            var skillRefs = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.skill.reference")
                .Select(d => d.Context)
                .ToList();
            Assert.Equal(2, skillRefs.Count);
            Assert.Contains(skillRefs, c => c.Contains("skillName=alpha"));
            Assert.Contains(skillRefs, c => c.Contains("skillName=beta-1"));
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 13) Phase 17: prompt 不含 skill 引用时,不发 trace
    // ============================================================
    [Fact]
    public void TryAddCron_Prompt不含LoadSkill引用_不发SkillReferenceTrace()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            registry.TryAddCron("*/5 * * * *", "d", "just review the changelog", "UTC", false, out _, out _, out _);

            var skillRefs = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.skill.reference")
                .ToList();
            Assert.Empty(skillRefs);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    // ============================================================
    // 14) Phase 17: wakeup 也支持 skill 引用
    // ============================================================
    [Fact]
    public async Task TryAddWakeup_Prompt含LoadSkill引用_发SkillReferenceTrace()
    {
        using var tempFile = TempFile.Create();
        var store = new WakeupPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, wakeupPersistence: store);
        try
        {
            registry.TryAddWakeup(
                DateTimeOffset.UtcNow.AddMinutes(5),
                "Load skill daily-standup then summarize git activity",
                "standup", out var id, out _);

            var skillRefs = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.skill.reference")
                .ToList();
            var one = Assert.Single(skillRefs);
            Assert.Equal($"kind=wakeup id={id} skillName=daily-standup", one.Context);
        }
        finally { await registry.DisposeAsync(); }
    }

    // ============================================================
    // 15) Phase 17: 大小写不敏感
    // ============================================================
    [Theory]
    [InlineData("load skill alpha then do X", "alpha")]
    [InlineData("LOAD SKILL Bravo then do Y", "Bravo")]
    [InlineData("Load  skill  charlie then do Z", "charlie")]  // 多空格
    public void TryAddCron_Skill引用匹配_大小写和空格容错(string prompt, string expectedName)
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var trace = new FakeFrameworkTrace();
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null, trace: trace, persistence: store);
        try
        {
            registry.TryAddCron("*/5 * * * *", "d", prompt, "UTC", false, out _, out _, out _);

            var skillRefs = trace.ReadAllPublished()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "scheduling.skill.reference")
                .Select(d => d.Context)
                .ToList();
            var one = Assert.Single(skillRefs);
            Assert.Contains($"skillName={expectedName}", one);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static MonitorJob NewMonitor(string id)
    {
        return new MonitorJob(
            id: id,
            command: "echo hello",
            pattern: null,
            patternRegex: null,
            durationMs: 60_000,
            workingDirectory: System.IO.Directory.GetCurrentDirectory(),
            background: false,
            createdAt: DateTimeOffset.UtcNow);
    }

    private sealed class TempFile : IDisposable
    {
        public string Path { get; }
        private TempFile(string path) { Path = path; }
        public static TempFile Create()
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"claw-trace-test-{Guid.NewGuid():N}.json");
            return new TempFile(p);
        }
        public void Dispose()
        {
            try { if (System.IO.File.Exists(Path)) System.IO.File.Delete(Path); } catch { }
        }
    }
}
