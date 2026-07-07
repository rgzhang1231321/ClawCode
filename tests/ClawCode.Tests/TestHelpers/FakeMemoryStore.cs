using ClawCode.Core.Memory;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.TestHelpers
{
    /// <summary>
    /// 假的 IMemoryStore —— 纯内存实现,只支持 AgentFactory 测试需要的 <c>ListIndexAsync</c>。
    /// 其它方法抛 <see cref="NotImplementedException"/>(测试不应调到)。
    ///
    /// 跟 <see cref="FileSystemMemoryStore"/> 的差异:
    ///   - 不写盘:测试跑完不需清理
    ///   - <c>IndexEntries</c> 公开可写,测试直接塞数据,不用走 WriteAsync
    ///   - <c>ListIndexAsyncThrow</c>:测试可注入异常路径,验证 AgentFactory 的 catch 降级
    /// </summary>
    public sealed class FakeMemoryStore : IMemoryStore
    {
        /// <summary>
        /// 测试预设的索引条目 —— ListIndexAsync 直接返回这个。
        /// </summary>
        public List<MemoryIndexEntry> IndexEntries { get; } = new();

        /// <summary>
        /// 测试可设:让 ListIndexAsync 抛指定异常,验证 AgentFactory 的降级路径
        /// (不抛/降级到空索引,SystemPromptBuilder 走"(暂无...)"分支)
        /// </summary>
        public Exception? ListIndexAsyncThrow { get; set; }

        public Task<IReadOnlyList<MemoryIndexEntry>> ListIndexAsync(
            int maxEntries = 50,
            CancellationToken ct = default)
        {
            if (ListIndexAsyncThrow is not null) throw ListIndexAsyncThrow;
            // 倒序匹配 FileSystemMemoryStore 行为(最新优先)
            var sorted = IndexEntries
                .OrderByDescending(e => e.UpdatedAt)
                .Take(maxEntries)
                .ToList();
            return Task.FromResult<IReadOnlyList<MemoryIndexEntry>>(sorted);
        }

        // 其它方法:AgentFactory 测试不会调,直接抛 NotImplementedException
        public Task WriteAsync(
            string category, string topic, string content,
            IReadOnlyList<string>? tags = null, CancellationToken ct = default)
            => throw new NotImplementedException("FakeMemoryStore doesn't support WriteAsync");

        public Task<IReadOnlyList<MemoryEntry>> QueryAsync(
            string category, string query, int maxResults = 5, CancellationToken ct = default)
            => throw new NotImplementedException("FakeMemoryStore doesn't support QueryAsync");

        public Task<MemoryEntry?> ReadAsync(
            string category, string topic, CancellationToken ct = default)
            => throw new NotImplementedException("FakeMemoryStore doesn't support ReadAsync");

        public Task CleanupAsync(int olderThanDays, CancellationToken ct = default)
            => throw new NotImplementedException("FakeMemoryStore doesn't support CleanupAsync");
    }
}
