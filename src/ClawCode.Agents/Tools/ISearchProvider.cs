namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 搜索 provider 抽象 —— WebSearchTool 不绑定具体供应商
    /// 实现可以是 博查/Tavily/Brave/Serper,只换工厂,工具本身不动
    /// </summary>
    public interface ISearchProvider
    {
        string Name { get; }
        Task<WebSearchResults> SearchAsync(string query, int count, CancellationToken ct = default);
    }

    /// <summary>
    /// 搜索结果集 —— 给 LLM 看的扁平字符串数组(已格式化为 markdown bullet 列表)
    ///   不用结构化 record:工具最终是把整段塞回 LLM context,字符串最省事
    ///   RawResultCount = 实际返回条数;有时用户要的 count 拿不满,告诉 LLM 实际给了多少
    /// </summary>
    public sealed record WebSearchResults(string Formatted, int RawResultCount);
}
