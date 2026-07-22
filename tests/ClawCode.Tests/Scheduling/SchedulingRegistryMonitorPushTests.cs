using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 16 e2e 测试 -- SchedulingRegistry.AddMonitor 订阅 MonitorJob 事件,
/// 通过 IAgentInjector 主动推送 monitor_match / monitor_done。
///   - 命中时推 monitor_match,prompt 含 id + pattern + 命中行
///   - 进程退出时推 monitor_done,prompt 含 id + status + exit + output
///   - injector.InjectAsync 抛异常时 registry 不挂(吞掉)
/// 重点:验证 registry -> event -> injector 链路上每个环节正确串起来。
/// </summary>
public class SchedulingRegistryMonitorPushTests
{
    // =================================================================
    // 1) AddMonitor 触发 OnMatched 事件 -> injector 收到 monitor_match
    // =================================================================
    [Fact]
    public async Task AddMonitor后_触发OnMatched_injector收到MonitorMatch()
    {
        var capturing = new CapturingInjector();
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: capturing,
            trace: null,
            monitorPersistence: store);
        try
        {
            var job = new MonitorJob(
                "mon-aaaaaa", "ping -n 1 127.0.0.1", "Reply from", null,
                5000, "", true, DateTimeOffset.UtcNow);
            Assert.True(registry.AddMonitor(job));

            // 模拟 monitor 进程输出
            job.Append("Pinging 127.0.0.1 with 32 bytes of data:\n");
            job.Append("Reply from 127.0.0.1: bytes=32 time<1ms TTL=128\n");

            // 触发首次命中
            job.FireMatchIfFirst();

            // 等异步注入完成
            await capturing.WaitForInjectionCountAsync(1, TimeSpan.FromSeconds(2));

            var injection = Assert.Single(capturing.Injections);
            Assert.Equal("monitor_match", injection.Kind);
            Assert.Equal("mon-aaaaaa", injection.SourceId);
            Assert.Contains("id=mon-aaaaaa", injection.Prompt);
            Assert.Contains("pattern=Reply from", injection.Prompt);
            Assert.Contains("Reply from 127.0.0.1", injection.Prompt);
        }
        finally
        {
            await registry.DisposeAsync();
        }
    }

    // =================================================================
    // 2) AddMonitor 触发 OnCompleted 事件 -> injector 收到 monitor_done
    // =================================================================
    [Fact]
    public async Task AddMonitor后_触发OnCompleted_injector收到MonitorDone()
    {
        var capturing = new CapturingInjector();
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: capturing,
            trace: null,
            monitorPersistence: store);
        try
        {
            var job = new MonitorJob(
                "mon-bbbbbb", "echo hello", "hello", null,
                5000, "", false, DateTimeOffset.UtcNow);
            Assert.True(registry.AddMonitor(job));

            // 模拟 monitor 进程跑完
            job.Append("hello world\n");
            lock (job.Lock)
            {
                job.StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
                job.CompletedAt = DateTimeOffset.UtcNow;
                job.ExitCode = 0;
                job.MatchFound = true;
                job.Status = MonitorJobStatus.Matched;
            }

            // 触发完成
            job.FireCompletedIfFirst();

            // 等异步注入完成
            await capturing.WaitForInjectionCountAsync(1, TimeSpan.FromSeconds(2));

            var injection = Assert.Single(capturing.Injections);
            Assert.Equal("monitor_done", injection.Kind);
            Assert.Equal("mon-bbbbbb", injection.SourceId);
            Assert.Contains("id=mon-bbbbbb", injection.Prompt);
            Assert.Contains("status=matched", injection.Prompt);
            Assert.Contains("exit=0", injection.Prompt);
            Assert.Contains("matched=True", injection.Prompt);
            Assert.Contains("hello world", injection.Prompt);
        }
        finally
        {
            await registry.DisposeAsync();
        }
    }

    // =================================================================
    // 3) monitor_done 输出超过 8KB 时被截断
    // =================================================================
    [Fact]
    public async Task MonitorDone_超8KB输出_被截断并标注TotalChars()
    {
        var capturing = new CapturingInjector();
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: capturing,
            trace: null,
            monitorPersistence: store);
        try
        {
            var job = new MonitorJob(
                "mon-ccccccc", "big", null, null,
                5000, "", false, DateTimeOffset.UtcNow);
            Assert.True(registry.AddMonitor(job));

            // 模拟 20KB 输出(8KB cap 在 registry 端)
            var bigLine = new string('x', 20_000);
            job.Append(bigLine);
            lock (job.Lock)
            {
                job.StartedAt = DateTimeOffset.UtcNow;
                job.CompletedAt = DateTimeOffset.UtcNow;
                job.ExitCode = 0;
                job.Status = MonitorJobStatus.Exited;
            }

            job.FireCompletedIfFirst();
            await capturing.WaitForInjectionCountAsync(1, TimeSpan.FromSeconds(2));

            var injection = capturing.Injections[0];
            // 提示语前缀有 8KB 输出 + 截断提示
            Assert.Contains("truncated", injection.Prompt);
            Assert.Contains("total chars=", injection.Prompt);
            // prompt 长度上限:前缀 ~ 100 chars + 8KB 输出 + truncated 提示 ~ 30 chars
            Assert.True(injection.Prompt.Length < 9000, $"prompt too long: {injection.Prompt.Length}");
        }
        finally
        {
            await registry.DisposeAsync();
        }
    }

    // =================================================================
    // 4) injector 抛异常时 registry 不挂
    // =================================================================
    [Fact]
    public async Task Injector抛异常_Registry不挂_事件流正常走完()
    {
        var throwing = new ThrowingInjector();
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: throwing,
            trace: null,
            monitorPersistence: store);
        try
        {
            var job = new MonitorJob(
                "mon-dddddd", "echo", "ok", null,
                5000, "", true, DateTimeOffset.UtcNow);
            Assert.True(registry.AddMonitor(job));

            job.Append("ok\n");
            // 触发 match + complete -- 即使 injector 抛,也不能挂
            var ex1 = Record.Exception(() => job.FireMatchIfFirst());
            var ex2 = Record.Exception(() => job.FireCompletedIfFirst());
            Assert.Null(ex1);
            Assert.Null(ex2);

            // 给异步注入留时间(让异常被吞掉)
            await Task.Delay(100);
            Assert.True(throwing.InjectionAttempts >= 2,
                $"expected ≥2 injection attempts, got {throwing.InjectionAttempts}");
        }
        finally
        {
            await registry.DisposeAsync();
        }
    }

    // =================================================================
    // 5) 同一 monitor match 只推一次 + done 只推一次
    // =================================================================
    [Fact]
    public async Task 同一Monitor_Match和Done各自只推一次()
    {
        var capturing = new CapturingInjector();
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: capturing,
            trace: null,
            monitorPersistence: store);
        try
        {
            var job = new MonitorJob(
                "mon-eeeeee", "ping", "pong", null,
                5000, "", true, DateTimeOffset.UtcNow);
            Assert.True(registry.AddMonitor(job));

            // 多次 fire match
            for (int i = 0; i < 5; i++)
            {
                job.Append($"pong {i}\n");
                job.FireMatchIfFirst();
            }
            // 多次 fire complete
            for (int i = 0; i < 5; i++) job.FireCompletedIfFirst();

            // 等异步注入完成
            await capturing.WaitForInjectionCountAsync(2, TimeSpan.FromSeconds(2));

            // 应只有 1 个 match + 1 个 done
            var matchCount = capturing.Injections.Count(i => i.Kind == "monitor_match");
            var doneCount = capturing.Injections.Count(i => i.Kind == "monitor_done");
            Assert.Equal(1, matchCount);
            Assert.Equal(1, doneCount);
        }
        finally
        {
            await registry.DisposeAsync();
        }
    }

    // =================================================================
    // 6) AddMonitor 后换 injector (SetInjector) -- 后续 monitor 用新 injector
    // =================================================================
    [Fact]
    public async Task AddMonitor后_SetInjector_后续事件用新Injector()
    {
        var firstInjector = new CapturingInjector();
        var secondInjector = new CapturingInjector();
        using var tempFile = TempFile.Create();
        var store = new MonitorPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false },
            injector: firstInjector,
            trace: null,
            monitorPersistence: store);
        try
        {
            var job = new MonitorJob(
                "mon-ffffff", "ping", "ok", null,
                5000, "", true, DateTimeOffset.UtcNow);
            Assert.True(registry.AddMonitor(job));

            // 换 injector
            registry.SetInjector(secondInjector);

            job.Append("ok line\n");
            job.FireMatchIfFirst();
            await secondInjector.WaitForInjectionCountAsync(1, TimeSpan.FromSeconds(2));

            Assert.Empty(firstInjector.Injections);
            Assert.Single(secondInjector.Injections);
            Assert.Equal("monitor_match", secondInjector.Injections[0].Kind);
        }
        finally
        {
            await registry.DisposeAsync();
        }
    }

    // =================================================================
    // helpers
    // =================================================================
    private sealed class CapturingInjector : IAgentInjector
    {
        private readonly object _lock = new();
        public List<(string Prompt, string Kind, string SourceId)> Injections { get; } = new();
        private readonly TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InjectAsync(string prompt, string kind, string sourceId, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                Injections.Add((prompt, kind, sourceId));
            }
            _signal.TrySetResult();
            return Task.CompletedTask;
        }

        public async Task WaitForInjectionCountAsync(int target, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                int count;
                lock (_lock) count = Injections.Count;
                if (count >= target) return;
                await Task.Delay(20);
            }
        }
    }

    private sealed class ThrowingInjector : IAgentInjector
    {
        private int _attempts;
        public int InjectionAttempts => Volatile.Read(ref _attempts);
        public Task InjectAsync(string prompt, string kind, string sourceId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("simulated injector failure");
        }
    }

    private sealed class TempFile : IDisposable
    {
        public string Path { get; }
        private TempFile(string path) { Path = path; }
        public static TempFile Create()
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"claw-mon-push-{Guid.NewGuid():N}.json");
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
