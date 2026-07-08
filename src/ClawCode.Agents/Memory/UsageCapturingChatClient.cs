using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Memory;

/// <summary>
/// 包装 <see cref="IChatClient"/>,捕获每次 LLM 响应的 <see cref="UsageDetails.TotalTokenCount"/>,
/// 给 <see cref="LlmSummaryChatReducer"/> 用作压缩触发依据。
///
/// 替代本地 <c>TokenCounter</c> -- 后者只数 <c>TextContent</c>,漏掉
/// <c>FunctionCallContent</c>/<c>FunctionResultContent</c>,工具调用密集的会话
/// 算出来的 token 数严重偏低,压缩触发太晚。
///
/// 用 LLM API 自己返回的 <see cref="UsageDetails.TotalTokenCount"/> 最准确 --
/// 包含工具调用 JSON、工具结果、所有 content。
///
/// **生命周期**:<see cref="AgentFactory"/> 每次 <c>Create()</c> 都 new 一个新实例,
/// 这样 <c>/new</c>、<c>/resume</c> 重建 agent 时 <see cref="LastTotalTokens"/> 自然重置为 null,
/// 第一次请求不会因为没历史 usage 误判。
/// </summary>
public sealed class UsageCapturingChatClient : DelegatingChatClient
{
    private long _lastTotalTokens;

    public UsageCapturingChatClient(IChatClient inner) : base(inner) { }

    /// <summary>
    /// 最近一次 LLM 响应的 <see cref="UsageDetails.TotalTokenCount"/>。
    /// null = 还没捕获过(第一次请求前 / 刚 /new 重建)。
    /// reducer 在 null 时退化到 keepLastN+1 消息数判断,所以 null 不会导致漏压缩。
    /// </summary>
    public long? LastTotalTokens
    {
        get
        {
            var v = Interlocked.Read(ref _lastTotalTokens);
            return v > 0 ? v : null;
        }
    }

    /// <summary>
    /// 重置 captured usage 为 null(下次 <c>LastTotalTokens</c> 读出来是 null)。
    /// 通常不需要手动调 -- 因为 <see cref="AgentFactory"/> 每次 <c>Create()</c> 都 new 一个新实例,
    /// <c>/new</c> / <c>/resume</c> 重建 agent 时旧 capturer 直接被 GC,新 capturer 是空的。
    /// 留这个方法给测试 / 极端场景用。
    /// </summary>
    public void Reset() => Interlocked.Exchange(ref _lastTotalTokens, 0);

    /// <summary>
    /// 仅供测试用:直接设置 <see cref="LastTotalTokens"/>。
    /// 生产代码应该通过 <see cref="GetResponseAsync"/> 让 LLM 响应自然更新,
    /// 这样能验证捕获链路完整(响应 Usage -> 字段更新)。
    /// 测试 reducer 触发逻辑时不需要走完整 capture,直接 set 更快更聚焦。
    /// </summary>
    internal void TestSetLastTotalTokens(long value) =>
        Interlocked.Exchange(ref _lastTotalTokens, value);

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        CaptureUsage(response?.Usage);
        return response!;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChatResponseUpdate? lastUpdate = null;
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken)
            .ConfigureAwait(false))
        {
            lastUpdate = update;
            yield return update;
        }
        // 流式响应:MAF OpenAI provider 把 Usage 放在最后一个 update 的 Contents 里(UsageContent)
        //   没 UsageContent 的 provider(部分代理) -> 保留上次值,不重置
        if (lastUpdate?.Contents is { } contents)
        {
            foreach (var c in contents)
            {
                if (c is UsageContent uc)
                {
                    CaptureUsage(uc.Details);
                    break;
                }
            }
        }
    }

    private void CaptureUsage(UsageDetails? usage)
    {
        // 只在 TotalTokenCount > 0 时更新 -- 某些 provider 不返 usage 或返 0,
        //   保留上次有效值比覆盖成 0 更稳(避免假触发)
        if (usage?.TotalTokenCount is long total && total > 0)
        {
            Interlocked.Exchange(ref _lastTotalTokens, total);
        }
    }
}
