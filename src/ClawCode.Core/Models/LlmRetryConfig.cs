namespace ClawCode.Core.Models
{
    /// <summary>
    /// LLM 请求失败重试配置。挂 <see cref="ClawCode.Agents.Middleware.RetryChatClient"/> 装饰器,只覆盖主 Agent。
    /// 配置段:appsettings.json 的 "LLM:Retry" + 环境变量 <c>LLM__RETRY__MAXATTEMPTS</c> 等。
    /// </summary>
    /// <remarks>
    /// 默认值是 5 次重试 + 指数退避 + jitter。覆盖的瞬时异常:
    /// <list type="bullet">
    /// <item><description><see cref="System.Net.Http.HttpRequestException"/> —— DNS / 连接失败 / 底层 HttpClient 超时</description></item>
    /// <item><description>协议层异常(Azure <c>HttpOperationException</c> / OpenAI client 异常)带 status code = 429 或 5xx</description></item>
    /// </list>
    /// 不覆盖:<see cref="OperationCanceledException"/>(用户取消) / 401 / 403 / 400 等配置错误。
    /// </remarks>
    public sealed record LlmRetryConfig
    {
        /// <summary>
        /// true = 启用重试(默认)。false = pipeline 不挂 RetryChatClient,行为等价当前。
        /// </summary>
        public bool Enabled { get; init; } = true;

        /// <summary>
        /// 最大重试次数。默认 5(总请求次数 = 1 首次 + 5 重试 = 6 次)。
        /// 注意语义:MaxAttempts=5 意味着首次失败后还能再试 5 次,共 6 次请求。
        /// 设成 0 等价于禁用重试(等价 Enabled=false)。
        /// </summary>
        public int MaxAttempts { get; init; } = 5;

        /// <summary>首次重试前延迟(毫秒)。默认 500ms。</summary>
        public int InitialDelayMs { get; init; } = 500;

        /// <summary>
        /// 退避乘数(指数退避 base)。默认 2.0 -> 500ms, 1000ms, 2000ms, 4000ms, 8000ms。
        /// </summary>
        public double BackoffMultiplier { get; init; } = 2.0;

        /// <summary>单次退避上限(毫秒)。默认 30000ms(30s),封顶防指数爆炸。</summary>
        public int MaxDelayMs { get; init; } = 30_000;
    }
}