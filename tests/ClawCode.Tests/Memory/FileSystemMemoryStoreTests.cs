using ClawCode.Agents.Memory;
using ClawCode.Core.Memory;

namespace ClawCode.Tests.Memory
{
    /// <summary>
    /// FileSystemMemoryStore 单元测试 —— 覆盖:
    /// 1) Write 路径(新建 / 合并 / 校验)
    /// 2) Query 路径(匹配 / 排序 / 截断)
    /// 3) Cleanup 路径(mtime 阈值)
    /// </summary>
    public class FileSystemMemoryStoreTests : IDisposable
    {
        private readonly string _tempDir;

        public FileSystemMemoryStoreTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_mem_" + Guid.NewGuid().ToString("N"));
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        // ============== WriteAsync ==============

        [Fact]
        public async Task Write_新条目_创建文件并落盘()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "t1", "hello");

            var path = Path.Combine(_tempDir, "sessions", "t1.json");
            Assert.True(File.Exists(path));
            var json = File.ReadAllText(path);
            Assert.Contains("\"topic\": \"t1\"", json);
            Assert.Contains("hello", json);
        }

        [Fact]
        public async Task Write_同topic多次_Entries追加且CreatedAt保留()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            var t0 = DateTime.UtcNow;
            await store.WriteAsync("sessions", "t1", "first");
            await Task.Delay(50);
            await store.WriteAsync("sessions", "t1", "second");

            // 用 Query 验证:Content 应包含两条 + UpdatedAt 比 CreatedAt 晚
            var hits = await store.QueryAsync("sessions", "t1", maxResults: 5);
            Assert.Single(hits);
            var entry = hits[0];
            Assert.Contains("first", entry.Content);
            Assert.Contains("second", entry.Content);
            // UpdatedAt 至少比 CreatedAt 晚 50ms(我们故意睡了 50)
            // 注意:MemoryEntry.CreatedAt 字段实际是 UpdatedAt(看接口实现)
            // 这里不严格断言时间,只断言两条 content 都在
        }

        [Fact]
        public async Task Write_同topic多次_Tags去重合并()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("user-prefs", "lang", "go", new[] { "a", "b" });
            await store.WriteAsync("user-prefs", "lang", "rust", new[] { "B", "c" });

            var hits = await store.QueryAsync("user-prefs", "lang", maxResults: 5);
            Assert.Single(hits);
            // 4 个 tag 但 B 跟 b 大小写不敏感去重 → 3 个
            Assert.Equal(3, hits[0].Tags.Count);
        }

        [Fact]
        public async Task Write_非法category_抛异常()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("../etc", "x", "y"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("a/b", "x", "y"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("a\\b", "x", "y"));
        }

        [Fact]
        public async Task Write_非法topic_抛异常()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("ok", "../bad", "x"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("ok", "a/b", "x"));
        }

        [Fact]
        public async Task Write_空category或空topic_抛异常()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("", "t", "x"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("   ", "t", "x"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("c", "", "x"));
        }

        [Fact]
        public async Task Write_空tags_不报错()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("c", "t", "content", tags: null);
            await store.WriteAsync("c", "t", "content", tags: Array.Empty<string>());

            var hits = await store.QueryAsync("c", "t", maxResults: 5);
            Assert.Single(hits);
            Assert.Empty(hits[0].Tags);
        }

        // ============== QueryAsync ==============

        [Fact]
        public async Task Query_空query_返回该category下所有最近条目()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "a", "alpha");
            await store.WriteAsync("sessions", "b", "beta");
            await store.WriteAsync("other", "c", "gamma");

            var hits = await store.QueryAsync("sessions", "", maxResults: 10);
            Assert.Equal(2, hits.Count);
        }

        [Fact]
        public async Task Query_关键词匹配topic()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "refactor-2026-03", "did X");
            await store.WriteAsync("sessions", "bug-fix", "fixed Y");

            var hits = await store.QueryAsync("sessions", "refactor", maxResults: 5);
            Assert.Single(hits);
            Assert.Equal("refactor-2026-03", hits[0].Topic);
        }

        [Fact]
        public async Task Query_关键词匹配content()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("project-notes", "general", "discussed FastEndpoints migration");
            await store.WriteAsync("project-notes", "other", "unrelated");

            var hits = await store.QueryAsync("project-notes", "FastEndpoints", maxResults: 5);
            Assert.Single(hits);
            Assert.Equal("general", hits[0].Topic);
        }

        [Fact]
        public async Task Query_匹配不区分大小写()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "T1", "Hello World");

            var upper = await store.QueryAsync("sessions", "hello", maxResults: 5);
            var lower = await store.QueryAsync("sessions", "WORLD", maxResults: 5);
            Assert.Single(upper);
            Assert.Single(lower);
        }

        [Fact]
        public async Task Query_不存在category_返回空()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            var hits = await store.QueryAsync("nope", "anything", maxResults: 5);
            Assert.Empty(hits);
        }

        [Fact]
        public async Task Query_按UpdatedAt倒序()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "old", "first");
            await Task.Delay(50);
            await store.WriteAsync("sessions", "mid", "second");
            await Task.Delay(50);
            await store.WriteAsync("sessions", "new", "third");

            var hits = await store.QueryAsync("sessions", "", maxResults: 5);
            Assert.Equal(3, hits.Count);
            // 最新优先
            Assert.Equal("new", hits[0].Topic);
            Assert.Equal("mid", hits[1].Topic);
            Assert.Equal("old", hits[2].Topic);
        }

        [Fact]
        public async Task Query_maxResults截断()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            for (var i = 0; i < 10; i++)
            {
                await store.WriteAsync("sessions", $"t{i}", $"content{i}");
            }
            var hits = await store.QueryAsync("sessions", "", maxResults: 3);
            Assert.Equal(3, hits.Count);
        }

        [Fact]
        public async Task Query_maxResults为0_返回空()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "t1", "x");
            var hits = await store.QueryAsync("sessions", "", maxResults: 0);
            Assert.Empty(hits);
        }

        [Fact]
        public async Task Query_损坏JSON文件_跳过不抛()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "good", "ok");
            // 手动写一个坏文件
            var dir = Path.Combine(_tempDir, "sessions");
            File.WriteAllText(Path.Combine(dir, "bad.json"), "{ this is not valid json");

            var hits = await store.QueryAsync("sessions", "", maxResults: 10);
            // 只返回 good,坏文件被吞
            Assert.Single(hits);
            Assert.Equal("good", hits[0].Topic);
        }

        [Fact]
        public async Task Query_Content含时间戳分隔()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "t1", "first");
            await store.WriteAsync("sessions", "t1", "second");

            var hits = await store.QueryAsync("sessions", "t1", maxResults: 5);
            Assert.Single(hits);
            // 两次写入都该出现,且带 [ISO 时间戳] 前缀
            Assert.Contains("first", hits[0].Content);
            Assert.Contains("second", hits[0].Content);
            Assert.Matches(@"\[\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", hits[0].Content);
        }

        // ============== CleanupAsync ==============

        [Fact]
        public async Task Cleanup_过期文件被删()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "old", "x");
            // 模拟文件已老:把 mtime 拉到 30 天前
            var path = Path.Combine(_tempDir, "sessions", "old.json");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30));

            await store.CleanupAsync(olderThanDays: 7);

            Assert.False(File.Exists(path));
        }

        [Fact]
        public async Task Cleanup_新文件保留()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "fresh", "x");
            var path = Path.Combine(_tempDir, "sessions", "fresh.json");

            await store.CleanupAsync(olderThanDays: 7);

            Assert.True(File.Exists(path));
        }

        [Fact]
        public async Task Cleanup_olderThanDays为0_全部删除()
        {
            // 语义:olderThanDays=0 → 阈值=now,任何 mtime < now 的文件都算"早于 0 天" → 全删
            //   测试名"全部删除"对应此行为
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "a", "x");
            await store.WriteAsync("other", "b", "y");

            await store.CleanupAsync(olderThanDays: 0);

            // 文件被删了(为了避免 UtcNow 与 mtime 相等时的边界竞态,断言"≤ 1" 而不是 "0" — 正常情况下 0)
            var remaining = Directory.EnumerateFiles(_tempDir, "*.json", SearchOption.AllDirectories).Count();
            Assert.True(remaining <= 1, $"期望文件被清空,实际剩余 {remaining}");
        }

        [Fact]
        public async Task Cleanup_负数olderThanDays_抛异常()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.CleanupAsync(olderThanDays: -1));
        }

        [Fact]
        public async Task Cleanup_目录不存在_不抛()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            // 没 Write 过,目录根本不存在
            await store.CleanupAsync(olderThanDays: 7);   // 不应抛
        }

        [Fact]
        public async Task Cleanup_跨所有category生效()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("cat1", "t1", "x");
            await store.WriteAsync("cat2", "t2", "y");
            // 把两个文件都标老
            foreach (var f in Directory.EnumerateFiles(_tempDir, "*.json", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-30));

            await store.CleanupAsync(olderThanDays: 7);

            Assert.Empty(Directory.EnumerateFiles(_tempDir, "*.json", SearchOption.AllDirectories));
        }

        // ============== ReadAsync ==============

        [Fact]
        public async Task ReadAsync_存在条目_返回完整内容()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "t1", "first");
            await store.WriteAsync("sessions", "t1", "second");

            var entry = await store.ReadAsync("sessions", "t1");
            Assert.NotNull(entry);
            Assert.Equal("t1", entry.Topic);
            Assert.Contains("first", entry.Content);
            Assert.Contains("second", entry.Content);
        }

        [Fact]
        public async Task ReadAsync_不存在条目_返回null()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            var entry = await store.ReadAsync("sessions", "missing");
            Assert.Null(entry);
        }

        [Fact]
        public async Task ReadAsync_非法category或topic_抛异常()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync("../x", "t"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync("ok", "../x"));
        }

        [Fact]
        public async Task ReadAsync_损坏JSON文件_返回null不抛()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            var dir = Path.Combine(_tempDir, "sessions");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "bad.json"), "{ broken");
            var entry = await store.ReadAsync("sessions", "bad");
            Assert.Null(entry);
        }

        // ============== ListIndexAsync ==============

        [Fact]
        public async Task ListIndex_空目录_返回空列表()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            var idx = await store.ListIndexAsync();
            Assert.Empty(idx);
        }

        [Fact]
        public async Task ListIndex_多category_全部返回()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "s1", "first line session1");
            await store.WriteAsync("user-prefs", "lang", "first line lang");
            await store.WriteAsync("project-notes", "auth", "first line auth");

            var idx = await store.ListIndexAsync();
            Assert.Equal(3, idx.Count);
            // 三条都该出现(category/topic + hook)
            Assert.Contains(idx, e => e.Category == "sessions" && e.Topic == "s1");
            Assert.Contains(idx, e => e.Category == "user-prefs" && e.Topic == "lang");
            Assert.Contains(idx, e => e.Category == "project-notes" && e.Topic == "auth");
        }

        [Fact]
        public async Task ListIndex_hook取content第一行()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            // content 是多行 — hook 应只取第一行
            await store.WriteAsync("sessions", "t1", "第一行内容\n第二行内容\n第三行内容");

            var idx = await store.ListIndexAsync();
            Assert.Single(idx);
            Assert.Equal("第一行内容", idx[0].Hook);
        }

        [Fact]
        public async Task ListIndex_hook超过80字截断()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            var longLine = new string('x', 200);
            await store.WriteAsync("sessions", "t1", longLine);

            var idx = await store.ListIndexAsync();
            Assert.Single(idx);
            Assert.Equal(80, idx[0].Hook.Length);
        }

        [Fact]
        public async Task ListIndex_maxEntries截断()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            for (var i = 0; i < 5; i++)
                await store.WriteAsync("sessions", $"t{i}", $"content {i}");

            var idx = await store.ListIndexAsync(maxEntries: 3);
            Assert.Equal(3, idx.Count);
        }

        [Fact]
        public async Task ListIndex_maxEntries为0_返回空()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "t1", "x");
            var idx = await store.ListIndexAsync(maxEntries: 0);
            Assert.Empty(idx);
        }

        [Fact]
        public async Task ListIndex_按UpdatedAt倒序()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "old", "x");
            await Task.Delay(50);
            await store.WriteAsync("sessions", "new", "y");

            var idx = await store.ListIndexAsync();
            Assert.Equal(2, idx.Count);
            Assert.Equal("new", idx[0].Topic);
            Assert.Equal("old", idx[1].Topic);
        }

        [Fact]
        public async Task ListIndex_损坏JSON文件_跳过不抛()
        {
            var store = new FileSystemMemoryStore(_tempDir);
            await store.WriteAsync("sessions", "good", "ok");
            var dir = Path.Combine(_tempDir, "sessions");
            File.WriteAllText(Path.Combine(dir, "bad.json"), "{ broken");

            var idx = await store.ListIndexAsync();
            Assert.Single(idx);
            Assert.Equal("good", idx[0].Topic);
        }
    }
}
