using System.Text.Json;
using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 15 测试 -- MonitorPersistenceStore round-trip + 异常路径。
/// 关键点:
///   - 元数据(command/pattern/状态/退出码) 持久化 + 复原
///   - Process/RunTask/Cts **不** 持久化(也不应)
///   - 加载回来时,非终态 status 自动改 "abandoned"
///   - 损坏 JSON 兜底返空
/// </summary>
public class MonitorPersistenceStoreTests
{
    // =================================================================
    // 1) round-trip:terminal 状态保留
    // =================================================================
    [Fact]
    public async Task SaveLoad_RoundTrip_TerminalStatus_Preserved()
    {
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);

        var created = DateTimeOffset.UtcNow.AddMinutes(-5);
        var started = created.AddSeconds(1);
        var completed = created.AddSeconds(10);
        var job = new MonitorJob(
            id: "mon-aaaaaa",
            command: "echo hello",
            pattern: "hello",
            patternRegex: null,
            durationMs: 60_000,
            workingDirectory: "C:\\tmp",
            background: false,
            createdAt: created);
        job.StartedAt = started;
        job.CompletedAt = completed;
        job.ExitCode = 0;
        job.Status = MonitorJobStatus.Exited;
        job.MatchFound = true;

        await store.SaveAsync(new[] { job });
        var loaded = await store.LoadAsync();

        var j = Assert.Single(loaded);
        Assert.Equal("mon-aaaaaa", j.Id);
        Assert.Equal("echo hello", j.Command);
        Assert.Equal("hello", j.Pattern);
        Assert.Equal(60_000, j.DurationMs);
        Assert.Equal("C:\\tmp", j.WorkingDirectory);
        Assert.False(j.Background);
        Assert.Equal(created, j.CreatedAt);
        Assert.Equal(started, j.StartedAt);
        Assert.Equal(completed, j.CompletedAt);
        Assert.Equal(MonitorJobStatus.Exited, j.Status);   // 终态保留
        Assert.Equal(0, j.ExitCode);
        Assert.True(j.MatchFound);
        // RunTask/Process/Cts 不持久化
        Assert.Null(j.RunTask);
    }

    // =================================================================
    // 2) 非终态 status (running) 加载回来自动改 abandoned
    // =================================================================
    [Fact]
    public async Task LoadAsync_NonTerminalStatus_改为Abandoned()
    {
        using var tempFile = TempFile.Create();
        await File.WriteAllTextAsync(tempFile.Path, JsonSerializer.Serialize(new[]
        {
            new
            {
                Id = "mon-running",
                Command = "ping -n 30 127.0.0.1",
                Pattern = (string?)null,
                DurationMs = 30_000,
                WorkingDirectory = "C:\\",
                Background = true,
                CreatedAt = DateTimeOffset.UtcNow,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = (DateTimeOffset?)null,
                Status = MonitorJobStatus.Running,  // 非终态
                ExitCode = (int?)null,
                MatchFound = false
            }
        }));

        var store = new MonitorPersistenceStore(tempFile.Path);
        var loaded = await store.LoadAsync();
        var j = Assert.Single(loaded);
        Assert.Equal(MonitorJobStatus.Abandoned, j.Status);  // 自动改 abandoned
    }

    // =================================================================
    // 3) 各终态都保留 (matched/timeout/cancelled/failed/exited)
    // =================================================================
    [Theory]
    [InlineData(MonitorJobStatus.Matched)]
    [InlineData(MonitorJobStatus.Timeout)]
    [InlineData(MonitorJobStatus.Cancelled)]
    [InlineData(MonitorJobStatus.Failed)]
    [InlineData(MonitorJobStatus.Exited)]
    [InlineData(MonitorJobStatus.Abandoned)]  // 已 abandoned 的不动
    public async Task LoadAsync_AllTerminalStatuses_Preserved(string status)
    {
        using var tempFile = TempFile.Create();
        await File.WriteAllTextAsync(tempFile.Path, JsonSerializer.Serialize(new[]
        {
            new
            {
                Id = $"mon-{status}",
                Command = "echo",
                Pattern = (string?)null,
                DurationMs = 1000,
                WorkingDirectory = "",
                Background = false,
                CreatedAt = DateTimeOffset.UtcNow,
                StartedAt = (DateTimeOffset?)null,
                CompletedAt = (DateTimeOffset?)null,
                Status = status,
                ExitCode = (int?)null,
                MatchFound = false
            }
        }));

        var store = new MonitorPersistenceStore(tempFile.Path);
        var loaded = await store.LoadAsync();
        Assert.Equal(status, loaded[0].Status);
    }

    // =================================================================
    // 4) 文件不存在 -> 返空
    // =================================================================
    [Fact]
    public async Task LoadAsync_文件不存在_返空()
    {
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);
        var loaded = await store.LoadAsync();
        Assert.Empty(loaded);
    }

    // =================================================================
    // 5) 损坏 JSON 兜底
    // =================================================================
    [Fact]
    public async Task LoadAsync_损坏JSON_兜底返空()
    {
        using var tempFile = TempFile.Create();
        await File.WriteAllTextAsync(tempFile.Path, "{ corrupt");
        var store = new MonitorPersistenceStore(tempFile.Path);
        var loaded = await store.LoadAsync();
        Assert.Empty(loaded);
    }

    // =================================================================
    // 6) 多个 monitor round-trip
    // =================================================================
    [Fact]
    public async Task SaveLoad_MultipleMonitors_AllRetained()
    {
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);

        var monitors = new[]
        {
            new MonitorJob("mon-111111", "cmd1", null, null, 1000, "", false, DateTimeOffset.UtcNow),
            new MonitorJob("mon-222222", "cmd2", "pat", null, 2000, "wd", true, DateTimeOffset.UtcNow),
            new MonitorJob("mon-333333", "cmd3", null, null, 3000, "", false, DateTimeOffset.UtcNow),
        };
        await store.SaveAsync(monitors);
        var loaded = await store.LoadAsync();

        Assert.Equal(3, loaded.Count);
        Assert.Contains(loaded, m => m.Id == "mon-111111");
        Assert.Contains(loaded, m => m.Id == "mon-222222" && m.Pattern == "pat" && m.Background);
        Assert.Contains(loaded, m => m.Id == "mon-333333");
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
                $"claw-monitor-test-{Guid.NewGuid():N}.json");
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
