using ClawCode.Agents.Scheduling;
using ClawCode.Tests.TestHelpers;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 15 端到端测试 -- SchedulingRegistry 配三路 store 跑完整 Save/Load 流程。
/// 场景:
///   - 加 wakeup + monitor -> dispose -> 新 registry 实例 LoadAsync -> 两者仍在
///   - 老的 cron / wakeup / monitor 各路径(add/remove) 触发 SaveAsync
///   - LoadAsync 走通 -> wakeup FireAt 已过会被 tick 补 fire
/// </summary>
public class SchedulingRegistryPersistenceTests
{
    // =================================================================
    // 1) 端到端:加 wakeup -> dispose -> 新 registry LoadAsync -> wakeup 仍在
    // =================================================================
    [Fact]
    public async Task EndToEnd_Wakeup_AddDisposeLoad_StillThere()
    {
        using var tempDir = TempDir.Create();
        var cronPath = Path.Combine(tempDir.Path, "cron-jobs.json");
        var wakeupPath = Path.Combine(tempDir.Path, "wakeup-jobs.json");
        var monitorPath = Path.Combine(tempDir.Path, "monitor-jobs.json");

        // 第一轮:加 wakeup 后 dispose(模拟 CLI 退出)
        {
            var cronStore = new CronPersistenceStore(cronPath);
            var wakeupStore = new WakeupPersistenceStore(wakeupPath);
            var monitorStore = new MonitorPersistenceStore(monitorPath);
            var registry = new SchedulingRegistry(
                new SchedulingConfig { PersistJobs = true },
                injector: null,
                trace: new FakeFrameworkTrace(),
                persistence: cronStore,
                wakeupPersistence: wakeupStore,
                monitorPersistence: monitorStore);

            var futureFire = DateTimeOffset.UtcNow.AddMinutes(10);
            Assert.True(registry.TryAddWakeup(futureFire, "remind me", "ping", out var id, out _));
            Assert.Equal("wakeup-", id!.Substring(0, 7));

            await registry.DisposeAsync();
        }

        // 第二轮:LoadAsync 应该看到刚才的 wakeup
        {
            var cronStore = new CronPersistenceStore(cronPath);
            var wakeupStore = new WakeupPersistenceStore(wakeupPath);
            var monitorStore = new MonitorPersistenceStore(monitorPath);
            var registry = new SchedulingRegistry(
                new SchedulingConfig { PersistJobs = true },
                injector: null,
                trace: new FakeFrameworkTrace(),
                persistence: cronStore,
                wakeupPersistence: wakeupStore,
                monitorPersistence: monitorStore);

            await registry.LoadAsync();
            Assert.Equal(1, registry.WakeupCount);
            var wakeup = registry.ListWakeups()[0];
            Assert.Equal("remind me", wakeup.Prompt);
            Assert.Equal(WakeupJobStatus.Scheduled, wakeup.Status);

            await registry.DisposeAsync();
        }
    }

    // =================================================================
    // 2) 端到端:加 monitor -> dispose -> 新 registry LoadAsync -> monitor 加载,标 abandoned
    // =================================================================
    [Fact]
    public async Task EndToEnd_Monitor_RunningStatus_LoadedAsAbandoned()
    {
        using var tempDir = TempDir.Create();
        var cronPath = Path.Combine(tempDir.Path, "cron-jobs.json");
        var wakeupPath = Path.Combine(tempDir.Path, "wakeup-jobs.json");
        var monitorPath = Path.Combine(tempDir.Path, "monitor-jobs.json");

        // 第一轮:加 running 状态的 monitor 后 dispose
        {
            var cronStore = new CronPersistenceStore(cronPath);
            var wakeupStore = new WakeupPersistenceStore(wakeupPath);
            var monitorStore = new MonitorPersistenceStore(monitorPath);
            var registry = new SchedulingRegistry(
                new SchedulingConfig { PersistJobs = true },
                injector: null,
                trace: null,
                persistence: cronStore,
                wakeupPersistence: wakeupStore,
                monitorPersistence: monitorStore);

            var job = new MonitorJob(
                "mon-aaaaaa", "ping -n 30 127.0.0.1", "ping", null, 30_000, "C:\\", true, DateTimeOffset.UtcNow);
            job.StartedAt = DateTimeOffset.UtcNow;
            job.Status = MonitorJobStatus.Running;  // 中断在 running
            Assert.True(registry.AddMonitor(job));

            await registry.DisposeAsync();
        }

        // 第二轮:加载回来应标 abandoned(不 respawn)
        {
            var cronStore = new CronPersistenceStore(cronPath);
            var wakeupStore = new WakeupPersistenceStore(wakeupPath);
            var monitorStore = new MonitorPersistenceStore(monitorPath);
            var registry = new SchedulingRegistry(
                new SchedulingConfig { PersistJobs = true },
                injector: null,
                trace: null,
                persistence: cronStore,
                wakeupPersistence: wakeupStore,
                monitorPersistence: monitorStore);

            await registry.LoadAsync();
            Assert.Equal(1, registry.MonitorCount);
            var mon = registry.ListMonitors()[0];
            Assert.Equal("mon-aaaaaa", mon.Id);
            Assert.Equal(MonitorJobStatus.Abandoned, mon.Status);

            await registry.DisposeAsync();
        }
    }

    // =================================================================
    // 3) 端到端:加 wakeup (FireAt 已过) -> tick 补 fire
    // =================================================================
    [Fact]
    public async Task EndToEnd_PastWakeup_AfterLoad_TickFiresIt()
    {
        using var tempDir = TempDir.Create();
        var cronPath = Path.Combine(tempDir.Path, "cron-jobs.json");
        var wakeupPath = Path.Combine(tempDir.Path, "wakeup-jobs.json");
        var monitorPath = Path.Combine(tempDir.Path, "monitor-jobs.json");

        // 第一轮:写一个 FireAt=已过 的 wakeup,直接写文件
        await File.WriteAllTextAsync(wakeupPath, System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new
            {
                Id = "wakeup-past01",
                Prompt = "past fire me",
                Description = "missed",
                FireAt = DateTimeOffset.UtcNow.AddSeconds(-30),  // 已过
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                FiredAt = (DateTimeOffset?)null,
                Status = WakeupJobStatus.Scheduled
            }
        }));

        // 第二轮:新 registry 加载 + 跑 tick,应 fire 一次
        {
            var cronStore = new CronPersistenceStore(cronPath);
            var wakeupStore = new WakeupPersistenceStore(wakeupPath);
            var monitorStore = new MonitorPersistenceStore(monitorPath);
            var trace = new FakeFrameworkTrace();
            var registry = new SchedulingRegistry(
                new SchedulingConfig { PersistJobs = true },
                injector: NullAgentInjector.Instance,  // 不会真注入
                trace: trace,
                persistence: cronStore,
                wakeupPersistence: wakeupStore,
                monitorPersistence: monitorStore);

            await registry.LoadAsync();
            Assert.Equal(1, registry.WakeupCount);

            registry.Start();
            // 最多等 5s 让 tick 跑一轮
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var fires = trace.ReadAllPublished()
                    .OfType<Core.Observability.FrameworkEvent.DecisionRecorded>()
                    .Where(d => d.Decision == "scheduling.wakeup.fire" && d.Context.Contains("wakeup-past01"))
                    .ToList();
                if (fires.Count > 0)
                {
                    Assert.Equal("injected", fires[0].Outcome);
                    await registry.DisposeAsync();
                    return;
                }
                await Task.Delay(200);
            }
            await registry.DisposeAsync();
            Assert.Fail("expected wakeup-past01 to fire within 5s");
        }
    }

    // =================================================================
    // 4) 端到端:TryRemoveWakeup 后文件被清
    // =================================================================
    [Fact]
    public async Task EndToEnd_TryRemoveWakeup_FileUpdated()
    {
        using var tempDir = TempDir.Create();
        var wakeupPath = Path.Combine(tempDir.Path, "wakeup-jobs.json");

        var store = new WakeupPersistenceStore(wakeupPath);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = true },
            injector: null,
            trace: null,
            wakeupPersistence: store);

        Assert.True(registry.TryAddWakeup(
            DateTimeOffset.UtcNow.AddMinutes(5), "remind", "d", out var id, out _));

        // SaveAsync 是 fire-and-forget,等一下让写盘完成
        await WaitForFileAsync(wakeupPath);
        Assert.True(File.Exists(wakeupPath));
        var json1 = await File.ReadAllTextAsync(wakeupPath);
        Assert.Contains(id!, json1);

        // 移除 + dispose 触发 SaveAsync
        Assert.True(registry.TryRemoveWakeup(id!, out _));
        await Task.Delay(100);  // 等 fire-and-forget SaveAsync 落盘
        await registry.DisposeAsync();

        // 二次 save 由 DisposeAsync 触发
        var json2 = await File.ReadAllTextAsync(wakeupPath);
        Assert.DoesNotContain(id!, json2);
    }

    /// <summary>轮询等文件出现,最多 2s(fire-and-forget SaveAsync 落盘时机不可控)</summary>
    private static async Task WaitForFileAsync(string path)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path)) return;
            await Task.Delay(50);
        }
    }

    // =================================================================
    // 5) 端到端:不传 store 时不抛(回归:持久化可选)
    // =================================================================
    [Fact]
    public async Task NoPersistenceStores_StillWorksWithoutThrowing()
    {
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: null,
            trace: null);  // 全 null

        Assert.True(registry.TryAddWakeup(
            DateTimeOffset.UtcNow.AddMinutes(5), "remind", "d", out _, out _));
        Assert.Equal(1, registry.WakeupCount);

        await registry.DisposeAsync();
    }

    // =================================================================
    // helpers
    // =================================================================
    private sealed class TempDir : IDisposable
    {
        public string Path { get; }
        private TempDir(string path) { Path = path; }
        public static TempDir Create()
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"claw-registry-persist-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(p);
            return new TempDir(p);
        }
        public void Dispose()
        {
            try { System.IO.Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}
