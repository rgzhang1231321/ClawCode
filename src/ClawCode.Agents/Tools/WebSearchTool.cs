using System.ComponentModel;

namespace ClawCode.Agents.Tools
{
    /// <remarks>
    /// LLM 可调工具:对外网做关键词搜索(走配置的 ISearchProvider,默认博查 Bocha)
    ///   注意:WebSearch 仅在配好 provider+key 时才被注册(由 DefaultTools.CreateWebToolSet 负责),
    ///   没配的 TUI 实例 LLM 看不到这个工具 —— 避免"调一次必报错"的安慰剂陷阱
    /// </remarks>
    public sealed class WebSearchTool
    {
        private readonly ISearchProvider _provider;
        private readonly int _maxContentLength;
        private readonly WebContentSummarizer? _summarizer;

        public WebSearchTool(ISearchProvider provider, int maxContentLength = 100_000, WebContentSummarizer? summarizer = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _maxContentLength = maxContentLength > 0 ? maxContentLength : 100_000;
            _summarizer = summarizer;
        }

        [Description("Search the public web for a query. " +
            "Returns a fast-model synthesized answer to the query, with source URLs preserved for citation. " +
            "Use this when you need up-to-date information (news, docs, current events) that is not in your training data.")]
        public async Task<string> WebSearchAsync(
            [Description("The search query in natural language. Be specific. Use the user's language.")]
            string query,
            [Description("Number of results to fetch, between 1 and 50. Default 10.")]
            int count = 10,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return "ERROR: query is empty. Provide a non-empty search query.";
            }

            WebSearchResults res;
            try
            {
                res = await _provider.SearchAsync(query, count, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return "ERROR: search cancelled or timed out.";
            }
            catch (Exception ex)
            {
                return $"ERROR: search failed: {ex.Message}";
            }

            // provider 已返回 ERROR/空 → 原样透传,别送去摘要(摘要一堆 ERROR 没意义)
            var raw = res.Formatted;
            if (res.RawResultCount == 0 || raw.StartsWith("ERROR", StringComparison.Ordinal))
            {
                return Truncate(raw);
            }

            // 二次摘要:让便宜模型基于原始结果综合出针对 query 的答案,并保留来源 URL 供引用/深挖
            //   没注入 summarizer → 直接回原始结果列表(截断)
            if (_summarizer is null)
            {
                return Truncate(raw);
            }
            try
            {
                var instruction =
                    $"你是联网搜索助手。下面是针对用户查询「{query}」的搜索结果。" +
                    "请用中文综合这些结果,简洁回答该查询;每条关键结论后用 [来源](URL) 的形式保留对应来源链接,方便后续引用或深入抓取。" +
                    "只依据搜索结果作答,不要编造;结果之间矛盾时指出分歧。";
                var summary = await _summarizer.SummarizeAsync(instruction, raw, cancellationToken).ConfigureAwait(false);
                // 便宜模型返回空 → 降级回原始结果,别把空丢给主模型
                return string.IsNullOrWhiteSpace(summary) ? Truncate(raw) : Truncate(summary);
            }
            catch (OperationCanceledException)
            {
                return "ERROR: search cancelled or timed out.";
            }
            catch
            {
                // 摘要模型报错 → 降级返回原始结果列表,信息不丢
                return Truncate(raw);
            }
        }

        private string Truncate(string s) =>
            s.Length <= _maxContentLength ? s : s.Substring(0, _maxContentLength) + $"\n\n... [truncated at {_maxContentLength} chars]";
    }
}
