using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

public class SchedulingRegistryLifecycleTests
{
    [Fact]
    public async Task StartLoop_RunsWithoutThrowing_AndDisposeStopsCleanly()
    {
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false }, persistence: store);

        // 加一个 30 秒后的 wakeup(确保 2 秒内不会 fire)
        var ok = registry.TryAddWakeup(
            fireAt: DateTimeOffset.UtcNow.AddSeconds(30),
            prompt: "later", description: "noop",
            out var id, out var error);
        Assert.True(ok);
        Assert.NotNull(id);

        // Start loop,跑 2 秒
        registry.Start();
        await Task.Delay(2000);

        // 应仍只有 1 个 wakeup(没 fire,因为 30 秒还没到)
        Assert.Equal(1, registry.WakeupCount);

        // Dispose 不抛
        await registry.DisposeAsync();
    }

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
