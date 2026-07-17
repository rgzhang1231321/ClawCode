using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Host.Persistence
{
    // 会话文件的"信封"格式 -- JSON 形态,字段顺序无关
    //   MAF session 状态藏在 SessionJson(紧凑 JSON 字符串,落盘不再二次 pretty-print)
    //   UpdatedAt 用 UTC ISO-8601("o" 格式),跨时区可比较
    //   CreatedAt 仅在首次保存时写入,UpdatedAt 每次覆盖
    //
    // Phase 2:从 ClawCode.TUI.Persistence 迁到 ClawCode.Host.Persistence
    //   BuiltHost 要暴露 SessionStore 给 TUI 用,Host 必须能引用此类型
    public sealed record SessionFile
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = "";

        [JsonPropertyName("name")]
        public string Name { get; init; } = "";

        [JsonPropertyName("created_at")]
        public DateTime CreatedAt { get; init; }

        [JsonPropertyName("updated_at")]
        public DateTime UpdatedAt { get; init; }

        [JsonPropertyName("agent_id")]
        public string AgentId { get; init; } = "";

        [JsonPropertyName("model")]
        public string Model { get; init; } = "";

        [JsonPropertyName("session")]
        public string SessionJson { get; init; } = "";
    }

    // /sessions 列表项 -- 不读 session 字段(可能很大),只列元数据
    public sealed record SessionListItem(
        string Id,
        string Name,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        string Model,
        long SizeBytes);

    // 磁盘存储:
    //   - 目录创建在 ctor(目录不存在一次性建好)
    //   - 单文件保存/读/删
    //   - 列出所有(按 UpdatedAt 倒序)
    //   - 超出 MaxSaved 时删最旧的(UpdatedAt 最小的非空)
    // 不引入 System.Text.Json 的 Source Generator:SessionFile 字段少,反射性能够用
    public sealed class SessionStore
    {
        // Encoder 用 UnicodeRanges.All:CJK / emoji / RTL 不写 \uXXXX 转义,落盘后 grep + /sessions 读回都是原文
        private static readonly JsonSerializerOptions s_jsonOpts = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        };

        private readonly string _dir;
        private readonly int _maxSaved;

        public SessionStore(string directory, int maxSaved)
        {
            _dir = directory;
            _maxSaved = maxSaved;
            // 不抛:目录创建失败留给后续 Save/Load 时再报(可能权限/路径错)
            try { System.IO.Directory.CreateDirectory(_dir); } catch { }
        }

        public string Directory => _dir;

        public string GetPath(string id) => Path.Combine(_dir, id + ".json");

        // 保存:覆盖写,CreatedAt 保留(若文件已存在),UpdatedAt 每次更新
        //   name 空且新文件 -> 用 SessionId 作默认名(区分用)
        public async Task SaveAsync(SessionFile file, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(file.Id))
                throw new ArgumentException("session id is empty", nameof(file));

            var path = GetPath(file.Id);
            // 保留旧文件的 CreatedAt(如果存在):让"创建时间"是真正的创建,不是更新
            var created = file.CreatedAt;
            if (File.Exists(path))
            {
                try
                {
                    var existing = await ReadEnvelopeAsync(path, ct).ConfigureAwait(false);
                    if (existing is not null && existing.CreatedAt != default)
                        created = existing.CreatedAt;
                }
                catch { /* 旧文件解析坏,忽略保留逻辑 */ }
            }
            var updated = file with { CreatedAt = created, UpdatedAt = DateTime.UtcNow };
            var json = JsonSerializer.Serialize(updated, s_jsonOpts);
            // 写临时文件再 Move:防止写到一半被 Ctrl+C 截断,留下半截 JSON(下次 Load 报 JsonException)
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, json, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);

            // 超量裁剪:MaxSaved > 0 才裁
            if (_maxSaved > 0) Trim();
        }

        public async Task<SessionFile?> LoadAsync(string id, CancellationToken ct = default)
        {
            var path = GetPath(id);
            if (!File.Exists(path)) return null;
            return await ReadEnvelopeAsync(path, ct).ConfigureAwait(false);
        }

        public void Delete(string id)
        {
            var path = GetPath(id);
            if (File.Exists(path)) File.Delete(path);
        }

        // 列出所有:按 UpdatedAt 倒序(最新的在前)
        //   读不到/解析坏的文件静默跳过(用户手动改了 JSON / 写半截都属这种情况)
        public async Task<IReadOnlyList<SessionListItem>> ListAsync(CancellationToken ct = default)
        {
            if (!System.IO.Directory.Exists(_dir)) return Array.Empty<SessionListItem>();
            var items = new List<SessionListItem>();
            foreach (var path in System.IO.Directory.EnumerateFiles(_dir, "*.json"))
            {
                try
                {
                    var f = await ReadEnvelopeAsync(path, ct).ConfigureAwait(false);
                    if (f is null) continue;
                    var size = new FileInfo(path).Length;
                    items.Add(new SessionListItem(f.Id, f.Name, f.CreatedAt, f.UpdatedAt, f.Model, size));
                }
                catch { /* 解析坏 -> 跳过 */ }
            }
            items.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
            return items;
        }

        // 内部:读信封(不解析 SessionJson -- 太重;LoadAsync 时再 Parse 一次)
        private static async Task<SessionFile?> ReadEnvelopeAsync(string path, CancellationToken ct)
        {
            try
            {
                await using var fs = File.OpenRead(path);
                return await JsonSerializer.DeserializeAsync<SessionFile>(fs, cancellationToken: ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        // 超量裁剪:超过 MaxSaved 则按 UpdatedAt 升序删到 <= MaxSaved
        //   只删 SessionStore 自己写的 .json,不动 .tmp
        private void Trim()
        {
            try
            {
                var files = System.IO.Directory.EnumerateFiles(_dir, "*.json")
                    .Select(p => new FileInfo(p))
                    .Where(fi => fi.Length > 0)
                    .OrderBy(fi => fi.LastWriteTimeUtc)   // 越老越先删
                    .ToList();
                var toDelete = files.Count - _maxSaved;
                for (var i = 0; i < toDelete; i++)
                {
                    try { files[i].Delete(); } catch { /* 单文件删失败不影响其他 */ }
                }
            }
            catch { /* 列举失败不影响主流程 */ }
        }
    }
}