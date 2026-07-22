using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClawCode.Agents.Scheduling;

/// <summary>
/// Phase 15:WakeupJob 列表持久化。模板跟 <see cref="CronPersistenceStore"/> 几乎一致。
/// 行为差异:
///   - 不存已 Fired 的 wakeup(TickAsync fire 后立即 TryRemove,本 store 跟着删)
///   - LoadAsync 不做 timezone 换算(wakeup.FireAt 是绝对 UTC,跟 cron 表达式不同)
///   - LoadAsync 不过滤 FireAt&lt;now 的项,留给 TickAsync 走"补 fire"路径:
///     持久化时 Scheduled,加载时若 FireAt 已过,tick 仍把它当 Scheduled,自然 fire
///     (语义:用户设了 wakeup,CLI 没跑,重启后补触发,跟"已 fire 的不持久化"对齐)
/// </summary>
public sealed class WakeupPersistenceStore : IDisposable
{
    private readonly string _path;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Path => _path;

    public WakeupPersistenceStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path cannot be empty", nameof(path));
        _path = path;
    }

    public async Task<IReadOnlyList<WakeupJob>> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path))
            return Array.Empty<WakeupJob>();

        try
        {
            await using var stream = File.OpenRead(_path);
            var records = await JsonSerializer.DeserializeAsync<List<WakeupJobRecord>>(stream, s_jsonOptions, ct).ConfigureAwait(false);
            if (records is null) return Array.Empty<WakeupJob>();

            var jobs = new List<WakeupJob>();
            foreach (var rec in records)
            {
                // 跳过已 Fired 的(理论上不会持久化,但防御性跳过)
                if (rec.Status == WakeupJobStatus.Fired) continue;
                // 跳过空 id 的损坏条目
                if (string.IsNullOrWhiteSpace(rec.Id)) continue;

                var job = new WakeupJob(
                    id: rec.Id,
                    prompt: rec.Prompt ?? "",
                    description: rec.Description ?? "",
                    fireAt: rec.FireAt,
                    createdAt: rec.CreatedAt);
                // Status 默认 Scheduled,这里只覆盖显式非默认的(当前只有 Fired,但保留扩展点)
                if (!string.IsNullOrEmpty(rec.Status) && rec.Status != WakeupJobStatus.Scheduled)
                {
                    job.Status = rec.Status;
                }
                if (rec.FiredAt is not null) job.FiredAt = rec.FiredAt;
                jobs.Add(job);
            }
            return jobs;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Wakeup] 持久化文件读取失败 '{_path}': {ex.Message}");
            return Array.Empty<WakeupJob>();
        }
    }

    public async Task<bool> SaveAsync(IEnumerable<WakeupJob> jobs, CancellationToken ct = default)
    {
        await _saveLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 过滤 Fired 状态(虽然 TickAsync fire 后会 TryRemove,这里是双保险)
            var records = jobs
                .Where(j => j.Status != WakeupJobStatus.Fired)
                .Select(j => new WakeupJobRecord
                {
                    Id = j.Id,
                    Prompt = j.Prompt,
                    Description = j.Description,
                    FireAt = j.FireAt,
                    CreatedAt = j.CreatedAt,
                    FiredAt = j.FiredAt,
                    Status = j.Status
                })
                .ToList();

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
            Console.Error.WriteLine($"[Wakeup] 持久化失败 '{_path}': {ex.Message}");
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

    private sealed record WakeupJobRecord
    {
        public string Id { get; init; } = "";
        public string Prompt { get; init; } = "";
        public string Description { get; init; } = "";
        public DateTimeOffset FireAt { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? FiredAt { get; init; }
        public string Status { get; init; } = WakeupJobStatus.Scheduled;
    }
}
