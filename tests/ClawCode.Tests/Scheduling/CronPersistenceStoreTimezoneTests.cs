using System.Text.Json;
using ClawCode.Agents.Scheduling;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 9.1:CronPersistenceStore.LoadAsync 的 timezone 计算回归测试。
/// 背景:之前 LoadAsync 用 <c>expr.GetNextOccurrence(nowUtc)</c>(NCrontab UTC 路径),
///   没有按 job.Timezone 偏移换算 -> Beijing 9 点 cron 重启后首次会在 17:00 Beijing
///   触发(错 8h)。修复后应按 job.Timezone(或 store 默认)用 CronTimezoneShifter。
/// </summary>
public class CronPersistenceStoreTimezoneTests
{
    private static readonly TimeZoneInfo Beijing = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    /// <summary>
    /// 持久化文件中显式 <c>timezone="Asia/Shanghai"</c> + cron="0 9 * * *",
    /// LoadAsync 算出的 NextFireAt 应是下一分钟 09:00 Beijing(= 01:00 UTC),
    /// 而**不是** 09:00 UTC(错版本的行为)。
    /// </summary>
    [Fact]
    public async Task LoadAsync_BeijingTimezone_ComputesNextFireInBeijing()
    {
        using var tempFile = TempFile.Create();
        await WriteJobAsync(tempFile.Path, new
        {
            Id = "cron-bj9",
            Cron = "0 9 * * *",
            Description = "bj-9am",
            Prompt = "say tick",
            Timezone = "Asia/Shanghai",
            OneShot = false,
            CreatedAt = DateTimeOffset.UtcNow,
            LastFiredAt = (DateTimeOffset?)null,
            NextFireAt = DateTimeOffset.UtcNow,  // 这个字段 LoadAsync 会重新算,值不重要
            FireCount = 0
        });

        var store = new CronPersistenceStore(tempFile.Path, defaultTimezone: "Asia/Shanghai");
        var loaded = await store.LoadAsync();

        var job = Assert.Single(loaded);
        // 下一分钟 Beijing 09:00 = 下一分钟 01:00 UTC
        var nextUtc = job.NextFireAt.ToUniversalTime();
        var nextBeijing = nextUtc.ToLocalTime().AddHours(Beijing.GetUtcOffset(nextUtc).TotalHours);  // sanity: round-trip
        // 直接断言:NextFireAt 转 Beijing 后挂钟时间应是 09:00
        var beijingHour = TimeZoneInfo.ConvertTimeFromUtc(nextUtc.UtcDateTime, Beijing).Hour;
        var beijingMinute = TimeZoneInfo.ConvertTimeFromUtc(nextUtc.UtcDateTime, Beijing).Minute;
        Assert.Equal(9, beijingHour);
        Assert.Equal(0, beijingMinute);
        // 排除"恰好等于 09:00 UTC"的错版本行为:
        //   若 fix 没生效,NextFireAt 会被算成下一分钟 09:00 UTC(= 17:00 Beijing)。
        //   所以从 UTC 视角看 NextFireAt 的小时不应是 9。
        Assert.NotEqual(9, nextUtc.Hour);
    }

    /// <summary>
    /// 持久化文件中 <c>timezone=""</c>(留空)时,LoadAsync 应回退到 store 的 defaultTimezone
    /// (传 "Asia/Shanghai")。行为跟 <see cref="LoadAsync_BeijingTimezone_ComputesNextFireInBeijing"/> 等价。
    /// </summary>
    [Fact]
    public async Task LoadAsync_DefaultTimezone_UsedWhenJobTimezoneEmpty()
    {
        using var tempFile = TempFile.Create();
        await WriteJobAsync(tempFile.Path, new
        {
            Id = "cron-default-tz",
            Cron = "0 9 * * *",
            Description = "default-tz",
            Prompt = "say tick",
            Timezone = (string?)null,  // 留空 -> store default
            OneShot = false,
            CreatedAt = DateTimeOffset.UtcNow,
            LastFiredAt = (DateTimeOffset?)null,
            NextFireAt = DateTimeOffset.UtcNow,
            FireCount = 0
        });

        var store = new CronPersistenceStore(tempFile.Path, defaultTimezone: "Asia/Shanghai");
        var loaded = await store.LoadAsync();

        var job = Assert.Single(loaded);
        // Beijing 视角 09:00
        var nextUtc = job.NextFireAt.ToUniversalTime();
        var beijingTime = TimeZoneInfo.ConvertTimeFromUtc(nextUtc.UtcDateTime, Beijing);
        Assert.Equal(9, beijingTime.Hour);
        Assert.Equal(0, beijingTime.Minute);
    }

    /// <summary>
    /// 持久化文件带了非法 IANA id(如 <c>Mars/Olympus_Mons</c>),LoadAsync 不应抛,
    /// 应 fallback 到 UTC 路径(跟运行期 TickAsync 兜底一致)。
    /// </summary>
    [Fact]
    public async Task LoadAsync_UnknownTimezone_FallsBackToUtc()
    {
        using var tempFile = TempFile.Create();
        await WriteJobAsync(tempFile.Path, new
        {
            Id = "cron-mars",
            Cron = "0 9 * * *",
            Description = "mars",
            Prompt = "say tick",
            Timezone = "Mars/Olympus_Mons",
            OneShot = false,
            CreatedAt = DateTimeOffset.UtcNow,
            LastFiredAt = (DateTimeOffset?)null,
            NextFireAt = DateTimeOffset.UtcNow,
            FireCount = 0
        });

        var store = new CronPersistenceStore(tempFile.Path, defaultTimezone: "Asia/Shanghai");

        // 不应抛
        var loaded = await store.LoadAsync();

        var job = Assert.Single(loaded);
        // 兜底 UTC:cron="0 9 * * *" 在 UTC 视角下 NextFireAt 应该是 09:00 UTC
        var nextUtc = job.NextFireAt.ToUniversalTime();
        Assert.Equal(9, nextUtc.Hour);
        Assert.Equal(0, nextUtc.Minute);
        Assert.Equal(TimeSpan.Zero, nextUtc.Offset);  // UTC 视角
    }

    // 手工写一份单条 job 的持久化文件 —— 绕开 SaveAsync 的间接路径,
    //   直接构造持久化布局验证 LoadAsync 的 timezone 换算(把"被测对象"与"被测输入"隔离)。
    private static async Task WriteJobAsync(string path, object job)
    {
        var list = new[] { job };
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, list, new JsonSerializerOptions
        {
            WriteIndented = true
        });
    }

    // 临时文件帮助类 —— 跟 SchedulingRegistrySmokeTests 同款,放在这里避免跨文件耦合。
    private sealed class TempFile : IDisposable
    {
        public string Path { get; }
        private TempFile(string path) { Path = path; }
        public static TempFile Create()
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"claw-cron-tz-test-{Guid.NewGuid():N}.json");
            return new TempFile(p);
        }
        public void Dispose()
        {
            try { if (System.IO.File.Exists(Path)) System.IO.File.Delete(Path); } catch { }
        }
    }
}