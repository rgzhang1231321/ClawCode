using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 把 CronJob 列表持久化到 JSON 文件。
/// 文件不存在 → LoadAsync 返回空列表,不报错。
/// 序列化失败 → 保留旧文件 + 写日志,返回 false。
/// </summary>
public sealed class CronPersistenceStore : IDisposable
{
    private readonly string _path;
    // Phase 9.1:持久化加载时按 job.Timezone(留空 -> 此默认)算首次 NextFireAt,
    //   跟运行期 TickAsync 行为保持一致。默认 Asia/Shanghai 与 SchedulingConfig.DefaultTimezone 对齐。
    private readonly string _defaultTimezone;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Path => _path;

    public CronPersistenceStore(string path, string defaultTimezone = "Asia/Shanghai")
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path cannot be empty", nameof(path));
        _path = path;
        _defaultTimezone = string.IsNullOrWhiteSpace(defaultTimezone) ? "Asia/Shanghai" : defaultTimezone;
    }

    public async Task<IReadOnlyList<CronJob>> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path))
            return Array.Empty<CronJob>();

        try
        {
            await using var stream = File.OpenRead(_path);
            var records = await JsonSerializer.DeserializeAsync<List<CronJobRecord>>(stream, s_jsonOptions, ct).ConfigureAwait(false);
            if (records is null) return Array.Empty<CronJob>();

            var jobs = new List<CronJob>();
            foreach (var rec in records)
            {
                if (!CronExpression.TryParse(rec.Cron, out var expr, out var parseErr))
                {
                    Console.Error.WriteLine($"[Cron] 持久化文件中跳过非法表达式 '{rec.Cron}': {parseErr}");
                    continue;
                }

                var now = DateTimeOffset.UtcNow;
                // Phase 9.1:按 job.Timezone(或 store 默认)算首次 NextFireAt,
                //   之前用 UTC → Beijing 9 点 cron 重启后第一次会在 17:00 Beijing 触发(错 8h)。
                var nextFireUtc = ComputeNextFire(expr!, rec.Timezone, now);
                var job = new CronJob(
                    id: rec.Id,
                    expression: expr,
                    cron: rec.Cron,
                    description: rec.Description,
                    prompt: rec.Prompt,
                    timezone: rec.Timezone ?? "",
                    oneShot: rec.OneShot,
                    createdAt: rec.CreatedAt,
                    nextFireAt: nextFireUtc);
                job.LastFiredAt = rec.LastFiredAt;
                job.FireCount = rec.FireCount;
                jobs.Add(job);
            }
            return jobs;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Cron] 持久化文件读取失败 '{_path}': {ex.Message}");
            return Array.Empty<CronJob>();
        }
    }

    /// <summary>
    /// Phase 9.1:持久化加载时按 job 的 Timezone 算首次 NextFireAt。
    ///   之前用 UTC 计算 → Beijing 9 点 cron 重启后第一次会在 17:00 Beijing 触发(错 8h)。
    ///   用 CronTimezoneShifter 按 tz 偏移换算,跟运行期 TickAsync 行为一致。
    ///   非法 tz → fallback 到 UTC(不阻断启动,跟 TickAsync 兜底一致)。
    /// </summary>
    private DateTimeOffset ComputeNextFire(CronExpression expr, string? jobTimezone, DateTimeOffset nowUtc)
    {
        var tzId = string.IsNullOrWhiteSpace(jobTimezone) ? _defaultTimezone : jobTimezone;
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(tzId);
            return CronTimezoneShifter.GetNextOccurrenceInTimezone(expr.Schedule, nowUtc, tz);
        }
        catch (TimeZoneNotFoundException)
        {
            // tz 找不到 → fallback UTC,跟 TickAsync 之前的行为一致(不阻断启动)
            return expr.GetNextOccurrence(nowUtc);
        }
    }

    public async Task<bool> SaveAsync(IEnumerable<CronJob> jobs, CancellationToken ct = default)
    {
        await _saveLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 在 lock 内部 ToList,避免 enumeration 期间外部修改 IEnumerable
            var records = jobs.ToList().Select(j => new CronJobRecord
            {
                Id = j.Id,
                Cron = j.Cron,
                Description = j.Description,
                Prompt = j.Prompt,
                Timezone = j.Timezone,
                OneShot = j.OneShot,
                CreatedAt = j.CreatedAt,
                LastFiredAt = j.LastFiredAt,
                NextFireAt = j.NextFireAt,
                FireCount = j.FireCount
            }).ToList();

            // 写到临时文件再原子替换,避免半写
            var tmpPath = _path + ".tmp";
            await using (var stream = File.Create(tmpPath))
            {
                await JsonSerializer.SerializeAsync(stream, records, s_jsonOptions, ct).ConfigureAwait(false);
            }
            File.Move(tmpPath, _path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Cron] 持久化失败 '{_path}': {ex.Message}");
            return false;
        }
        finally
        {
            _saveLock.Release();
        }
    }

    public void Dispose()
    {
        _saveLock.Dispose();
    }

    /// <summary>
    /// JSON 序列化 record。跟 CronJob 1:1 映射,持久化字段集。
    /// </summary>
    private sealed record CronJobRecord
    {
        public string Id { get; init; } = "";
        public string Cron { get; init; } = "";
        public string Description { get; init; } = "";
        public string Prompt { get; init; } = "";
        public string? Timezone { get; init; }
        public bool OneShot { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? LastFiredAt { get; init; }
        public DateTimeOffset NextFireAt { get; init; }
        public int FireCount { get; init; }
    }
}