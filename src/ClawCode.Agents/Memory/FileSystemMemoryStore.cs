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
using ClawCode.Core.Memory;

namespace ClawCode.Agents.Memory
{
    /// <summary>
    /// <see cref="IMemoryStore"/> 的文件系统实现 —— 落地到 <c>{root}/{category}/{topic}.json</c>。
    /// 每个 topic 一个 JSON 文件,内容包含元数据 + entries 列表(每次 WriteAsync 追加一条)。
    /// </summary>
    /// <remarks>
    /// 设计:
    /// - 幂等合并:同 (category, topic) 多次 Write 写到同一文件,Entries 列表追加,CreatedAt 保留
    /// - 原子写:写 .tmp 再 Move,防止 Ctrl+C 截断留下半截 JSON
    /// - 容错读:解析失败返 null(调用方按"文件不存在"处理)
    /// - 路径安全:category/topic 校验不含 .. / / \,防止跳出 _root
    /// - 落地格式是 JSON(不是 YAML/SKILL.md 风格):写入逻辑简单可靠,跟 SessionFile 保持一致
    /// 边界(ARCHITECTURE_EVOLUTION_PLAN.md Phase B):
    /// - 不做向量搜索,QueryAsync 用关键词 substring 匹配
    /// - 不做 embedding
    /// - CleanupAsync 不主动调度,靠 /cleanup 命令触发
    /// </remarks>
    public sealed class FileSystemMemoryStore : IMemoryStore
    {
        // 写盘用 -- Encoder 放全部 Unicode(包含 CJK / emoji / RTL),落盘字符串不写 \uXXXX
        //   读盘 s_readOpts 不设 Encoder:decoder 反向解码与 encoder 选择无关,旧存档照常读
        private static readonly JsonSerializerOptions s_jsonOpts = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        };

        private static readonly JsonSerializerOptions s_readOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        private readonly string _root;

        public FileSystemMemoryStore(string root)
        {
            _root = root ?? throw new ArgumentNullException(nameof(root));
            // 不抛:目录创建失败留给后续 Write/Query 报错(可能是权限/路径错)
            try { Directory.CreateDirectory(_root); } catch { /* swallow */ }
        }

        public async Task WriteAsync(
            string category,
            string topic,
            string content,
            IReadOnlyList<string>? tags = null,
            CancellationToken ct = default)
        {
            ValidateName(category, nameof(category));
            ValidateName(topic, nameof(topic));
            ArgumentNullException.ThrowIfNull(content);

            var path = GetFilePath(category, topic);
            // 读现有文件(存在的话)用于合并
            var existing = await ReadFileAsync(path, ct).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            var newEntry = new MemoryFileEntry(now, content);

            MemoryFile merged;
            if (existing is null)
            {
                merged = new MemoryFile
                {
                    Category = category,
                    Topic = topic,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Tags = DedupeTags(tags ?? Array.Empty<string>()),
                    Entries = new List<MemoryFileEntry> { newEntry }
                };
            }
            else
            {
                // 幂等合并:CreatedAt 保留,UpdatedAt 刷新,Entries 追加,tags 去重合并
                var entries = new List<MemoryFileEntry>(existing.Entries.Count + 1);
                entries.AddRange(existing.Entries);
                entries.Add(newEntry);
                merged = new MemoryFile
                {
                    Category = existing.Category,
                    Topic = existing.Topic,
                    CreatedAt = existing.CreatedAt == default ? now : existing.CreatedAt,
                    UpdatedAt = now,
                    Tags = DedupeTags(existing.Tags.Concat(tags ?? Array.Empty<string>())),
                    Entries = entries
                };
            }
            await WriteFileAtomicAsync(path, merged, ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<MemoryEntry>> QueryAsync(
            string category,
            string query,
            int maxResults = 5,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(category))
                throw new ArgumentException("category is required", nameof(category));
            if (maxResults <= 0) return Array.Empty<MemoryEntry>();

            var dir = Path.Combine(_root, category);
            if (!Directory.Exists(dir)) return Array.Empty<MemoryEntry>();

            var needle = (query ?? string.Empty).Trim();
            var hits = new List<MemoryFile>();
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                MemoryFile? f;
                try { f = await ReadFileAsync(path, ct).ConfigureAwait(false); }
                catch { continue; }
                if (f is null) continue;

                // 匹配规则:needle 空 = 命中所有;否则 topic 或任意 entry content 包含 needle(case-insensitive)
                var matched = string.IsNullOrEmpty(needle)
                    || ContainsIgnoreCase(f.Topic, needle)
                    || f.Entries.Any(e => ContainsIgnoreCase(e.Content, needle));
                if (matched) hits.Add(f);
            }

            // 按 UpdatedAt 倒序(最新优先),稳定排序保证 maxResults 截断确定性
            hits.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
            return hits
                .Take(maxResults)
                .Select(f => new MemoryEntry(
                    Category: f.Category,
                    Topic: f.Topic,
                    Content: string.Join("\n\n", f.Entries.Select(e => $"[{e.Timestamp:O}]\n{e.Content}")),
                    CreatedAt: f.UpdatedAt,
                    Tags: f.Tags))
                .ToList();
        }

        public Task CleanupAsync(int olderThanDays, CancellationToken ct = default)
        {
            if (olderThanDays < 0)
                throw new ArgumentOutOfRangeException(nameof(olderThanDays), "must be >= 0");
            if (!Directory.Exists(_root)) return Task.CompletedTask;

            var threshold = DateTime.UtcNow.AddDays(-olderThanDays);
            // 跨所有子目录扫 .json(不区分 category)
            foreach (var path in Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(path);
                    // 用 mtime 作为兜底(比读 frontmatter 快,代价是依赖文件系统时钟)
                    // CreatedAt 跟 UpdatedAt 同步在 Write 时设,mtime 跟它们一致
                    if (fi.LastWriteTimeUtc < threshold)
                    {
                        fi.Delete();
                    }
                }
                catch { /* 单文件失败不影响其他 */ }
            }
            return Task.CompletedTask;
        }

        public async Task<MemoryEntry?> ReadAsync(
            string category,
            string topic,
            CancellationToken ct = default)
        {
            ValidateName(category, nameof(category));
            ValidateName(topic, nameof(topic));

            var path = GetFilePath(category, topic);
            // 不存在返回 null(没 file 或解析失败都当"读不到")
            //   GetFilePath 内部已 Directory.CreateDirectory,这里不会因目录缺失抛
            if (!File.Exists(path)) return null;
            var f = await ReadFileAsync(path, ct).ConfigureAwait(false);
            if (f is null) return null;

            return new MemoryEntry(
                Category: f.Category,
                Topic: f.Topic,
                Content: string.Join("\n\n", f.Entries.Select(e => $"[{e.Timestamp:O}]\n{e.Content}")),
                CreatedAt: f.UpdatedAt,
                Tags: f.Tags);
        }

        public async Task<IReadOnlyList<MemoryIndexEntry>> ListIndexAsync(
            int maxEntries = 50,
            CancellationToken ct = default)
        {
            if (maxEntries <= 0) return Array.Empty<MemoryIndexEntry>();
            if (!Directory.Exists(_root)) return Array.Empty<MemoryIndexEntry>();

            // 扫所有 .json 文件,读 metadata + 第一条 entry 的第一行做 hook
            //   不读完整 content:省内存 + 省反序列化时间(N 个文件 = N 次小读)
            var entries = new List<(DateTime Mtime, MemoryIndexEntry Entry)>();
            foreach (var path in Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                MemoryFile? f;
                try
                {
                    var fi = new FileInfo(path);
                    f = await ReadFileAsync(path, ct).ConfigureAwait(false);
                    if (f is null) continue;
                    // hook = 第一条 entry 的第一行,截前 80 字;entries 为空就用 topic 兜底
                    var hook = BuildHook(f);
                    entries.Add((fi.LastWriteTimeUtc, new MemoryIndexEntry(
                        Category: f.Category,
                        Topic: f.Topic,
                        Hook: hook,
                        UpdatedAt: f.UpdatedAt)));
                }
                catch { /* 单文件失败不影响其他 */ }
            }

            // 按 UpdatedAt(= mtime)倒序,截 maxEntries
            entries.Sort((a, b) => b.Mtime.CompareTo(a.Mtime));
            return entries
                .Take(maxEntries)
                .Select(t => t.Entry)
                .ToList();
        }

        // ============== 内部辅助 ==============

        private static string BuildHook(MemoryFile f)
        {
            // hook 来源优先级:第一条 entry content 的第一行 > topic > "(空)"
            //   截 80 字:够 LLM 判断相关性,又不会让系统提示膨胀
            string firstLine = "";
            if (f.Entries.Count > 0)
            {
                var content = f.Entries[0].Content ?? "";
                var nl = content.IndexOf('\n');
                firstLine = nl < 0 ? content : content[..nl];
            }
            if (string.IsNullOrWhiteSpace(firstLine)) firstLine = f.Topic;
            return firstLine.Length <= 80 ? firstLine : firstLine[..80];
        }

        private string GetFilePath(string category, string topic)
        {
            var dir = Path.Combine(_root, category);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, topic + ".json");
        }

        // 路径安全校验:防止 category=".." topic="x" 跳出 _root
        private static void ValidateName(string name, string paramName)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"{paramName} is required", paramName);
            if (name.Contains("..") || name.Contains('/') || name.Contains('\\'))
                throw new ArgumentException($"{paramName} contains illegal characters", paramName);
        }

        private static bool ContainsIgnoreCase(string haystack, string needle)
        {
            return haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
        }

        private static IReadOnlyList<string> DedupeTags(IEnumerable<string> tags)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var t in tags)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (seen.Add(t)) result.Add(t);
            }
            return result;
        }

        private static async Task<MemoryFile?> ReadFileAsync(string path, CancellationToken ct)
        {
            try
            {
                await using var fs = File.OpenRead(path);
                return await JsonSerializer.DeserializeAsync<MemoryFile>(fs, s_readOpts, ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        private static async Task WriteFileAtomicAsync(string path, MemoryFile file, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(file, s_jsonOpts);
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, json, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }

        // ============== 文件 schema ==============
        // 不暴露给接口:内部 JSON 结构,跟 IMemoryStore 的 MemoryEntry 是不同形态
        // MemoryEntry 是"累积后吐出"的视图(Content 把所有 entries 拼起来),
        // MemoryFile 是"原样存盘"的形态(Entries 列表 + 各自时间戳)
        private sealed class MemoryFile
        {
            [JsonPropertyName("category")]
            public string Category { get; set; } = "";

            [JsonPropertyName("topic")]
            public string Topic { get; set; } = "";

            [JsonPropertyName("created_at")]
            public DateTime CreatedAt { get; set; }

            [JsonPropertyName("updated_at")]
            public DateTime UpdatedAt { get; set; }

            [JsonPropertyName("tags")]
            public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();

            [JsonPropertyName("entries")]
            public List<MemoryFileEntry> Entries { get; set; } = new();
        }

        private sealed class MemoryFileEntry
        {
            public MemoryFileEntry() { }
            public MemoryFileEntry(DateTime timestamp, string content)
            {
                Timestamp = timestamp;
                Content = content;
            }

            [JsonPropertyName("timestamp")]
            public DateTime Timestamp { get; set; }

            [JsonPropertyName("content")]
            public string Content { get; set; } = "";
        }
    }
}
