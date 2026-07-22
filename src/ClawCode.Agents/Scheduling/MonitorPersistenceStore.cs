using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClawCode.Agents.Scheduling;

/// <summary>
/// Phase 15:MonitorJob 元数据持久化。模板跟 <see cref="CronPersistenceStore"/> 几乎一致。
///
/// 关键差异(plan Phase 15 决策):
///   - 只持久化元数据(命令/pattern/时长/工作目录/创建时间/状态/退出码/命中标志)
///   - **不**持久化 <see cref="MonitorJob.Process"/> / <see cref="MonitorJob.RunTask"/>
///     / <see cref="MonitorJob.Cts"/> / _buffer(不可序列化 + 重启恢复语义模糊)
///   - LoadAsync 把"重启前还在 running/pending"的 monitor 标记为 "abandoned"
///     (新增 MonitorJobStatus.Abandoned 常量),用户能通过 MonitorList 看到历史记录
///   - 重启后**不**自动 respawn -- 历史记录只读,可 TryRemove 清理
/// </summary>
public sealed class MonitorPersistenceStore : IDisposable
{
    private readonly string _path;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Path => _path;

    public MonitorPersistenceStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path cannot be empty", nameof(path));
        _path = path;
    }

    public async Task<IReadOnlyList<MonitorJob>> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path))
            return Array.Empty<MonitorJob>();

        try
        {
            await using var stream = File.OpenRead(_path);
            var records = await JsonSerializer.DeserializeAsync<List<MonitorJobRecord>>(stream, s_jsonOptions, ct).ConfigureAwait(false);
            if (records is null) return Array.Empty<MonitorJob>();

            var jobs = new List<MonitorJob>();
            foreach (var rec in records)
            {
                if (string.IsNullOrWhiteSpace(rec.Id)) continue;

                // 重启时未到终态 -> 标 abandoned,不再 respawn
                var effectiveStatus = IsTerminalStatus(rec.Status)
                    ? rec.Status
                    : MonitorJobStatus.Abandoned;

                var job = new MonitorJob(
                    id: rec.Id,
                    command: rec.Command ?? "",
                    pattern: rec.Pattern,
                    patternRegex: null,   // 重启后 pattern 文本保留,Regex 不重建(LazyRegex 见 Phase 16 决策)
                    durationMs: rec.DurationMs,
                    workingDirectory: rec.WorkingDirectory ?? "",
                    background: rec.Background,
                    createdAt: rec.CreatedAt);
                job.Status = effectiveStatus;
                if (rec.StartedAt is not null) job.StartedAt = rec.StartedAt;
                if (rec.CompletedAt is not null) job.CompletedAt = rec.CompletedAt;
                if (rec.ExitCode is not null) job.ExitCode = rec.ExitCode;
                job.MatchFound = rec.MatchFound;
                // CharCount / Overflowed 不重建 -- buffer 不持久化(plan Phase 15 决策),
                //   加载回来的 monitor 拿不到实际输出,CharCount 仅作历史统计参考
                jobs.Add(job);
            }
            return jobs;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Monitor] 持久化文件读取失败 '{_path}': {ex.Message}");
            return Array.Empty<MonitorJob>();
        }
    }

    public async Task<bool> SaveAsync(IEnumerable<MonitorJob> jobs, CancellationToken ct = default)
    {
        await _saveLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var records = jobs.Select(j => new MonitorJobRecord
            {
                Id = j.Id,
                Command = j.Command,
                Pattern = j.Pattern,
                DurationMs = j.DurationMs,
                WorkingDirectory = j.WorkingDirectory,
                Background = j.Background,
                CreatedAt = j.CreatedAt,
                StartedAt = j.StartedAt,
                CompletedAt = j.CompletedAt,
                Status = j.Status,
                ExitCode = j.ExitCode,
                MatchFound = j.MatchFound
                // CharCount 不持久化(buffer 不存,CharCount 单独存意义不大)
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
            Console.Error.WriteLine($"[Monitor] 持久化失败 '{_path}': {ex.Message}");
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

    private static bool IsTerminalStatus(string status) =>
        status == MonitorJobStatus.Matched
        || status == MonitorJobStatus.Timeout
        || status == MonitorJobStatus.Exited
        || status == MonitorJobStatus.Cancelled
        || status == MonitorJobStatus.Failed
        || status == MonitorJobStatus.Abandoned;

    private sealed record MonitorJobRecord
    {
        public string Id { get; init; } = "";
        public string Command { get; init; } = "";
        public string? Pattern { get; init; }
        public int DurationMs { get; init; }
        public string WorkingDirectory { get; init; } = "";
        public bool Background { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? StartedAt { get; init; }
        public DateTimeOffset? CompletedAt { get; init; }
        public string Status { get; init; } = MonitorJobStatus.Pending;
        public int? ExitCode { get; init; }
        public bool MatchFound { get; init; }
    }
}
