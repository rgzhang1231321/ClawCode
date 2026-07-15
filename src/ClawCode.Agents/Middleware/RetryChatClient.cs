using System.Net;
using System.Runtime.CompilerServices;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Middleware
{
    /// <summary>
    /// LLM 请求失败重试装饰器。挂在 pipeline 最内层(UseFunctionInvocation 之下),
    /// 让主 Agent 的 SendAsync / ContinueAsync 自动获得重试能力。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>覆盖范围</b>:HttpRequestException(网络层 DNS / 连接失败 / 底层 HttpClient 超时)
    /// + 协议层异常(Azure HttpOperationException / OpenAI client 异常)带 status code = 429 或 5xx。
    /// </para>
    /// <para>
    /// <b>不覆盖</b>:OperationCanceledException(用户取消)/ 401 / 403 / 400 等配置错误
    /// -- 这些重试无用,直接冒泡。
    /// </para>
    /// <para>
    /// <b>流式策略(用户决策 2026-07-15):全重试</b>。首 chunk 前失败 + 流之中失败都重试。
    /// 注意:流之中失败时已 yield 给下游的 chunks 收不回,下游会看到"前半段内容 + 重新开始"。
    /// 当前 ChatDisplay 没有"清屏重发"信号,接受该 UX 副作用(后续可单独开 plan 加 UI 协调)。
    /// </para>
    /// <para>
    /// <b>覆盖范围限制</b>:只覆盖主 Agent。Subagent / WebContentSummarizer 不挂这个装饰器
    /// (SubagentFactory / WebContentSummarizer 各自有降级路径)。
    /// </para>
    /// </remarks>
    public sealed class RetryChatClient : DelegatingChatClient
    {
        private readonly LlmRetryConfig _config;
        private readonly IFrameworkTrace? _trace;
        private readonly Func<int, TimeSpan> _delayFactory;

        /// <summary>
        /// 构造。
        /// </summary>
        /// <param name="inner">被装饰的内层 client(通常是裸 OpenAI / Azure client)</param>
        /// <param name="config">重试配置(MaxAttempts / InitialDelayMs / ...)</param>
        /// <param name="trace">trace 总线,可选。每次重试发 DecisionRecorded("llm.retry", ...) 事件</param>
        /// <param name="delayFactory">
        /// 退避时延工厂,attempt => delay。生产用 <see cref="DefaultBackoff"/>(指数退避 + jitter)。
        /// 单测注入 _ => TimeSpan.Zero 跳过真实延迟(否则 5 次重试会让单测等 30 秒)。
        /// </param>
        public RetryChatClient(IChatClient inner, LlmRetryConfig config, IFrameworkTrace? trace = null,
            Func<int, TimeSpan>? delayFactory = null)
            : base(inner)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _trace = trace;
            _delayFactory = delayFactory ?? DefaultBackoff;
        }

        /// <summary>
        /// 非流式重试。attempt 1 首次,失败后 2..MaxAttempts+1 重试,共 MaxAttempts+1 次请求。
        /// </summary>
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct = default)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await InnerClient.GetResponseAsync(messages, options, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && attempt <= _config.MaxAttempts && IsTransient(ex))
                {
                    await PublishRetryAsync(attempt, ex, ct).ConfigureAwait(false);
                    await Task.Delay(_delayFactory(attempt), ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// 流式重试。for 外层 + while 内层 + try/catch MoveNextAsync。
        /// 失败时 break 内层 while,finally dispose 旧 enumerator,外层 for 重新拿新 enumerator。
        /// 已 yield 的 chunks 不撤回(用户决策)。
        /// </summary>
        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var attempt = 1; ; attempt++)
            {
                var succeeded = false;
                IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
                try
                {
                    enumerator = InnerClient.GetStreamingResponseAsync(messages, options, ct)
                        .GetAsyncEnumerator(ct);
                    while (true)
                    {
                        bool hasNext;
                        try
                        {
                            hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested && attempt <= _config.MaxAttempts && IsTransient(ex))
                        {
                            await PublishRetryAsync(attempt, ex, ct).ConfigureAwait(false);
                            await Task.Delay(_delayFactory(attempt), ct).ConfigureAwait(false);
                            break;  // 跳出内层 while,外层 for 重新拿新 enumerator
                        }
                        if (!hasNext) { succeeded = true; yield break; }
                        yield return enumerator.Current;
                    }
                }
                finally
                {
                    if (enumerator is not null) await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                // 走到这里 = 内层 break 触发了重试,外层 for 继续
                if (succeeded) yield break;
            }
        }

        /// <summary>
        /// 识别瞬时异常:HttpRequestException(网络层)+ HttpOperationException 带 429/5xx。
        /// 用反射查 StatusCode 属性,不直接引 Azure.AI.OpenAI / Microsoft.Extensions.Http.Resilience 依赖
        /// (避免 Agents 层耦合具体协议库;HttpOperationException 在不同 SDK 里 type 全名不同,但都有 StatusCode)。
        /// </summary>
        private static bool IsTransient(Exception ex)
        {
            // HttpRequestException:DNS / 连接失败 / 底层 HttpClient 超时
            if (ex is HttpRequestException) return true;

            // 协议层异常:status code 在 ex.StatusCode
            // 429 Too Many Requests / 5xx 服务器错误 都重试
            var statusProp = ex.GetType().GetProperty("StatusCode");
            if (statusProp is not null)
            {
                var status = statusProp.GetValue(ex);
                switch (status)
                {
                    case int code:
                        return code == 429 || (code >= 500 && code < 600);
                    case HttpStatusCode httpStatus:
                        return httpStatus == HttpStatusCode.TooManyRequests
                            || (int)httpStatus >= 500 && (int)httpStatus < 600;
                }
            }
            return false;
        }

        /// <summary>
        /// 指数退避 + jitter:
        /// delay = min(MaxDelayMs, InitialDelayMs * BackoffMultiplier^(attempt-1)) + random(0, 250ms)。
        /// jitter 防"惊群"(多个 client 同时重试打到同一个 endpoint)。
        /// </summary>
        private TimeSpan DefaultBackoff(int attempt)
        {
            var baseMs = _config.InitialDelayMs * Math.Pow(_config.BackoffMultiplier, attempt - 1);
            var cappedMs = Math.Min(baseMs, _config.MaxDelayMs);
            var jitterMs = Random.Shared.Next(0, 250);
            return TimeSpan.FromMilliseconds(cappedMs + jitterMs);
        }

        /// <summary>
        /// 发 llm.retry 决策事件到 trace。失败不致命(trace 是 best-effort),内部 try/catch 兜底。
        /// </summary>
        private async ValueTask PublishRetryAsync(int attempt, Exception ex, CancellationToken ct)
        {
            if (_trace is null) return;
            try
            {
                await _trace.PublishAsync(new FrameworkEvent.DecisionRecorded(
                    Decision: "llm.retry",
                    Context: $"attempt={attempt}/{_config.MaxAttempts} {ex.GetType().Name}: {ex.Message}",
                    Outcome: attempt <= _config.MaxAttempts ? "retrying" : "exhausted",
                    DurationMs: 0), ct).ConfigureAwait(false);
            }
            catch
            {
                // trace 失败不拖垮重试
            }
        }
    }
}
