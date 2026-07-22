using System.Text.Json;
using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 15 测试 -- WakeupPersistenceStore 的 Save/Load round-trip + 异常路径。
/// 模板跟 <see cref="CronPersistenceStoreTimezoneTests"/> 几乎一致,这里聚焦 wakeup 特有行为:
///   - 已 Fired 状态过滤
///   - FireAt 已过仍可加载(留给 tick 补 fire)
///   - 损坏 JSON 兜底返空
/// </summary>
public class WakeupPersistenceStoreTests
{
    // =================================================================
    // 1) round-trip:保存 N 个 wakeup,加载回来字段一致
    // =================================================================
    [Fact]
    public async Task SaveLoad_RoundTrip_PreservesAllFields()
    {
        using var tempFile = TempFile.Create();
        var store = new WakeupPersistenceStore(tempFile.Path);

        var fireAt = DateTimeOffset.UtcNow.AddHours(1);
        var created = DateTimeOffset.UtcNow;
        var job = new WakeupJob("wakeup-aaaaaa", "remind me", "ping", fireAt, created);

        Assert.True(await store.SaveAsync(new[] { job }));
        var loaded = await store.LoadAsync();

        var j = Assert.Single(loaded);
        Assert.Equal("wakeup-aaaaaa", j.Id);
        Assert.Equal("remind me", j.Prompt);
        Assert.Equal("ping", j.Description);
        Assert.Equal(fireAt, j.FireAt);
        Assert.Equal(created, j.CreatedAt);
        Assert.Equal(WakeupJobStatus.Scheduled, j.Status);
    }

    // =================================================================
    // 2) 多 wakeup 持久化 + 排序无关(Load 顺序由调用方决定)
    // =================================================================
    [Fact]
    public async Task SaveLoad_MultipleWakeups_AllRetained()
    {
        using var tempFile = TempFile.Create();
        var store = new WakeupPersistenceStore(tempFile.Path);

        var jobs = new[]
        {
            new WakeupJob("wakeup-111111", "p1", "d1", DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow),
            new WakeupJob("wakeup-222222", "p2", "d2", DateTimeOffset.UtcNow.AddMinutes(2), DateTimeOffset.UtcNow),
            new WakeupJob("wakeup-333333", "p3", "d3", DateTimeOffset.UtcNow.AddMinutes(3), DateTimeOffset.UtcNow),
        };
        await store.SaveAsync(jobs);
        var loaded = await store.LoadAsync();

        Assert.Equal(3, loaded.Count);
        var ids = loaded.Select(w => w.Id).OrderBy(s => s).ToList();
        Assert.Equal(new[] { "wakeup-111111", "wakeup-222222", "wakeup-333333" }, ids);
    }

    // =================================================================
    // 3) Fired 状态不持久化
    // =================================================================
    [Fact]
    public async Task Save_FiredStatus_不写入文件()
    {
        using var tempFile = TempFile.Create();
        var store = new WakeupPersistenceStore(tempFile.Path);

        var scheduled = new WakeupJob("wakeup-aaaaaa", "p1", "d1", DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow);
        var fired = new WakeupJob("wakeup-bbbbbb", "p2", "d2", DateTimeOffset.UtcNow.AddMinutes(2), DateTimeOffset.UtcNow);
        fired.Status = WakeupJobStatus.Fired;
        fired.FiredAt = DateTimeOffset.UtcNow;

        await store.SaveAsync(new[] { scheduled, fired });

        // 直接读文件验证 fired 不在
        var json = await File.ReadAllTextAsync(tempFile.Path);
        Assert.Contains("wakeup-aaaaaa", json);
        Assert.DoesNotContain("wakeup-bbbbbb", json);
    }

    // =================================================================
    // 4) 文件不存在 -> LoadAsync 返空不抛
    // =================================================================
    [Fact]
    public async Task LoadAsync_文件不存在_返空列表()
    {
        using var tempFile = TempFile.Create();  // 创建空文件立即 dispose 删
        var store = new WakeupPersistenceStore(tempFile.Path);
        var loaded = await store.LoadAsync();
        Assert.Empty(loaded);
    }

    // =================================================================
    // 5) 损坏 JSON 兜底返空 + 写 stderr
    // =================================================================
    [Fact]
    public async Task LoadAsync_损坏JSON_兜底返空()
    {
        using var tempFile = TempFile.Create();
        await File.WriteAllTextAsync(tempFile.Path, "{ this is not valid json");
        var store = new WakeupPersistenceStore(tempFile.Path);
        var loaded = await store.LoadAsync();
        Assert.Empty(loaded);  // 不抛,降级返空
    }

    // =================================================================
    // 6) FireAt 已过仍可加载 -- 留给 tick 补 fire
    // =================================================================
    [Fact]
    public async Task LoadAsync_FireAt已过_仍加载()
    {
        using var tempFile = TempFile.Create();
        var pastFire = DateTimeOffset.UtcNow.AddSeconds(-30);
        var created = DateTimeOffset.UtcNow.AddMinutes(-1);
        await File.WriteAllTextAsync(tempFile.Path, JsonSerializer.Serialize(new[]
        {
            new
            {
                Id = "wakeup-past",
                Prompt = "remind me",
                Description = "late",
                FireAt = pastFire,
                CreatedAt = created,
                FiredAt = (DateTimeOffset?)null,
                Status = WakeupJobStatus.Scheduled
            }
        }));

        var store = new WakeupPersistenceStore(tempFile.Path);
        var loaded = await store.LoadAsync();
        var j = Assert.Single(loaded);
        Assert.Equal("wakeup-past", j.Id);
        Assert.Equal(WakeupJobStatus.Scheduled, j.Status);  // 仍是 Scheduled,tick 会补 fire
    }

    // =================================================================
    // 7) 原子写:SaveAsync 写到 .tmp 再 rename,中断不留半写文件
    // =================================================================
    [Fact]
    public async Task SaveAsync_原子写_不留Tmp()
    {
        using var tempFile = TempFile.Create();
        var store = new WakeupPersistenceStore(tempFile.Path);
        var job = new WakeupJob("wakeup-cccccc", "p", "d", DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow);
        await store.SaveAsync(new[] { job });

        Assert.True(File.Exists(tempFile.Path));
        Assert.False(File.Exists(tempFile.Path + ".tmp"));  // 临时文件已清
    }

    // =================================================================
    // helpers
    // =================================================================
    private sealed class TempFile : IDisposable
    {
        public string Path { get; }
        private TempFile(string path) { Path = path; }
        public static TempFile Create()
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"claw-wakeup-test-{Guid.NewGuid():N}.json");
            return new TempFile(p);
        }
        public void Dispose()
        {
            try
            {
                if (System.IO.File.Exists(Path)) System.IO.File.Delete(Path);
                if (System.IO.File.Exists(Path + ".tmp")) System.IO.File.Delete(Path + ".tmp");
            }
            catch { }
        }
    }
}
