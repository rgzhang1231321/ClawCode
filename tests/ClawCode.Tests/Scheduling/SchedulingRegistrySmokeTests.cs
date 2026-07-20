using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

public class SchedulingRegistrySmokeTests
{
    [Fact]
    public void TryAddCron_Valid_ReturnsIdAndNextFire()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { MaxJobs = 10, PersistJobs = false },
            injector: null, persistence: store);
        try
        {
            var ok = registry.TryAddCron(
                cron: "*/5 * * * *",
                description: "test",
                prompt: "say tick",
                timezone: "",
                oneShot: false,
                out var id, out var next, out var error);

            Assert.True(ok);
            Assert.NotNull(id);
            Assert.NotNull(next);
            Assert.Null(error);
            Assert.StartsWith("cron-", id!);
            Assert.True(next!.Value > DateTimeOffset.UtcNow);
            Assert.Equal(1, registry.CronCount);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [Fact]
    public void TryAddCron_InvalidCron_ReturnsError()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false }, persistence: store);
        try
        {
            var ok = registry.TryAddCron("not-a-cron", "d", "p", "", false,
                out var id, out var next, out var error);
            Assert.False(ok);
            Assert.Null(id);
            Assert.NotNull(error);
            Assert.Equal(0, registry.CronCount);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [Fact]
    public void TryAddCron_MaxJobs_Rejected()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { MaxJobs = 2, PersistJobs = false }, persistence: store);
        try
        {
            Assert.True(registry.TryAddCron("*/5 * * * *", "a", "p", "", false, out _, out _, out _));
            Assert.True(registry.TryAddCron("*/10 * * * *", "b", "p", "", false, out _, out _, out _));
            var ok = registry.TryAddCron("*/15 * * * *", "c", "p", "", false, out _, out _, out var err);
            Assert.False(ok);
            Assert.NotNull(err);
            Assert.Contains("MaxJobs", err);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [Fact]
    public void TryAddWakeup_PastTime_Rejected()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false }, persistence: store);
        try
        {
            var ok = registry.TryAddWakeup(
                fireAt: DateTimeOffset.UtcNow.AddMinutes(-1),
                prompt: "p", description: "d",
                out var id, out var error);
            Assert.False(ok);
            Assert.NotNull(error);
            Assert.Contains("future", error);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [Fact]
    public void TryRemoveCron_Unknown_ReturnsError()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false }, persistence: store);
        try
        {
            var ok = registry.TryRemoveCron("cron-unknown", out var err);
            Assert.False(ok);
            Assert.NotNull(err);
        }
        finally { registry.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [Fact]
    public async Task CronPersistenceStore_RoundTrip_Works()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = true }, persistence: store);
        try
        {
            registry.TryAddCron("*/5 * * * *", "test", "say tick", "", false, out _, out _, out _);

            // 等 fire-and-forget SaveAsync 完成
            await Task.Delay(100);

            // 新 registry 加载
            var store2 = new CronPersistenceStore(tempFile.Path);
            var loaded = await store2.LoadAsync();
            Assert.Single(loaded);
            Assert.Equal("test", loaded[0].Description);
            Assert.Equal("*/5 * * * *", loaded[0].Cron);
        }
        finally { await registry.DisposeAsync(); }
    }

    // 临时文件帮助类
    private sealed class TempFile : IDisposable
    {
        public string Path { get; }
        private TempFile(string path) { Path = path; }
        public static TempFile Create()
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"claw-cron-test-{Guid.NewGuid():N}.json");
            return new TempFile(p);
        }
        public void Dispose()
        {
            try { if (System.IO.File.Exists(Path)) System.IO.File.Delete(Path); } catch { }
        }
    }
}
