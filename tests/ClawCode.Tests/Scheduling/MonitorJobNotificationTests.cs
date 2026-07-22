using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 16 测试 -- MonitorJob 通知钩子(FireMatchIfFirst / FireCompletedIfFirst)的单点测试。
///   - FireMatchIfFirst 第一次调触发 OnMatched,第二次不触发(lock + firstTime 守护)
///   - FireCompletedIfFirst 第一次调触发 OnCompleted,第二次不触发(Interlocked CAS 守护)
///   - 事件处理器异常被吞掉,不传播给调用方
/// 配合 SchedulingRegistry 端 FireMonitorMatchAsync / FireMonitorCompletedAsync 走 e2e 流程
/// (在 SchedulingRegistryMonitorPushTests 里覆盖)。
/// </summary>
public class MonitorJobNotificationTests
{
    // =================================================================
    // 1) FireMatchIfFirst 首次触发 + 重复不触发
    // =================================================================
    [Fact]
    public void FireMatchIfFirst_首次调用触发OnMatched_重复调用不触发()
    {
        var job = new MonitorJob(
            "mon-aaaaaa", "ping", "ping", null,
            5000, "", false, DateTimeOffset.UtcNow);
        int matchCount = 0;
        job.OnMatched += () => matchCount++;

        // 第一次 -> 触发
        job.FireMatchIfFirst();
        Assert.Equal(1, matchCount);
        Assert.True(job.MatchFound);

        // 后续 N 次 -> 不再触发
        for (int i = 0; i < 10; i++) job.FireMatchIfFirst();
        Assert.Equal(1, matchCount);
    }

    // =================================================================
    // 2) FireCompletedIfFirst 首次触发 + 重复不触发 (CAS 守护)
    // =================================================================
    [Fact]
    public void FireCompletedIfFirst_首次调用触发OnCompleted_重复调用不触发()
    {
        var job = new MonitorJob(
            "mon-bbbbbb", "ping", null, null,
            5000, "", false, DateTimeOffset.UtcNow);
        int completeCount = 0;
        job.OnCompleted += () => completeCount++;

        // 第一次 -> 触发
        job.FireCompletedIfFirst();
        Assert.Equal(1, completeCount);

        // 后续 N 次 -> 不再触发
        for (int i = 0; i < 10; i++) job.FireCompletedIfFirst();
        Assert.Equal(1, completeCount);
    }

    // =================================================================
    // 3) 事件处理器抛异常不传播 (registry SafeInjectAsync 双保险 + 这层兜底)
    // =================================================================
    [Fact]
    public void FireMatchIfFirst_回调抛异常_不传播()
    {
        var job = new MonitorJob(
            "mon-cccccc", "ping", "ping", null,
            5000, "", false, DateTimeOffset.UtcNow);
        job.OnMatched += () => throw new InvalidOperationException("subscriber boom");

        // 不应该抛
        var ex = Record.Exception(() => job.FireMatchIfFirst());
        Assert.Null(ex);
        Assert.True(job.MatchFound);  // 状态依然更新了
    }

    [Fact]
    public void FireCompletedIfFirst_回调抛异常_不传播()
    {
        var job = new MonitorJob(
            "mon-dddddd", "ping", null, null,
            5000, "", false, DateTimeOffset.UtcNow);
        job.OnCompleted += () => throw new InvalidOperationException("subscriber boom");

        // 不应该抛
        var ex = Record.Exception(() => job.FireCompletedIfFirst());
        Assert.Null(ex);
    }

    // =================================================================
    // 4) OnMatched 和 OnCompleted 各自独立(不会互相吞)
    // =================================================================
    [Fact]
    public void FireMatch和FireCompleted_独立触发_不互相吞()
    {
        var job = new MonitorJob(
            "mon-eeeeee", "ping", "ping", null,
            5000, "", false, DateTimeOffset.UtcNow);
        int matchCount = 0;
        int completeCount = 0;
        job.OnMatched += () => matchCount++;
        job.OnCompleted += () => completeCount++;

        job.FireMatchIfFirst();
        Assert.Equal(1, matchCount);
        Assert.Equal(0, completeCount);

        job.FireCompletedIfFirst();
        Assert.Equal(1, matchCount);
        Assert.Equal(1, completeCount);

        // 二次 fire match 不应再触发 complete
        job.FireMatchIfFirst();
        Assert.Equal(1, matchCount);
        Assert.Equal(1, completeCount);

        // 二次 fire complete 不应再触发 match
        job.FireCompletedIfFirst();
        Assert.Equal(1, matchCount);
        Assert.Equal(1, completeCount);
    }
}
