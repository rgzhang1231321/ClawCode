using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Tools
{
    /// <remarks>
    /// Web 工具的二次摘要器 —— 用便宜模型(FastModel,没配则降级 Model)把长正文/搜索结果蒸馏掉。
    ///   目的:主模型 context 很贵,别把几万字原始 HTML/结果直接灌进去;先让便宜模型压成要点。
    /// 这里拿的是"裸" IChatClient(不挂 UseFunctionInvocation)—— 摘要是纯文本生成,不需要工具循环。
    /// 失败不致命:调用方 catch 后降级返回原始内容,数据不丢(见 WebFetchTool/WebSearchTool)。
    /// </remarks>
    public sealed class WebContentSummarizer
    {
        private readonly IChatClient _client;

        public WebContentSummarizer(IChatClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
        }

        /// <summary>
        /// 用便宜模型对 content 做一次摘要。instruction 描述"要提取什么"(WebFetch 传页面场景,WebSearch 传查询)。
        /// 抛异常由调用方兜底降级 —— 这里不吞,让上层决定是否回退到原始内容。
        /// </summary>
        public async Task<string> SummarizeAsync(string instruction, string content, CancellationToken ct = default)
        {
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, instruction),
                new(ChatRole.User, content)
            };
            // Temperature 压低:摘要要忠实,不要发挥
            var resp = await _client.GetResponseAsync(
                messages, new ChatOptions { Temperature = 0.2f }, ct).ConfigureAwait(false);
            return resp.Text ?? "";
        }
    }
}
