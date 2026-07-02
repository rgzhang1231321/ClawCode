using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.TestHelpers
{
    /// <summary>
    /// 假的 IChatClient:不连真实 LLM,只记录调用 + 返回预设响应。
    /// 测试 AgentFactory / 验证 SendAsync 流式行为时用,避免依赖外部 API。
    /// 实现 IChatClient 接口(M.E.AI 抽象层),所有方法都最小化实现。
    /// </summary>
    public sealed class FakeChatClient : IChatClient
    {
        // 记录每次调用:messages + options,让测试断言"工厂有没有把工具传进来"
        public List<(IList<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = new();

        // 预设响应:GetResponseAsync 返回这个(默认空回复)
        public ChatResponse? NextResponse { get; set; }

        // 预设流式响应:GetStreamingResponseAsync 逐个 yield 这批 update
        public List<ChatResponseUpdate>? NextStreamingUpdates { get; set; }

        // IChatClient.Metadata:框架元数据,测试不关心,返回个名字就行
        public ChatClientMetadata Metadata => new(typeof(FakeChatClient).FullName!, null, null);

        // IChatClient.GetService:服务定位器模式,M.E.AI 10.7+ 新增的接口成员
        //   返回 null 表示"我不提供这个服务" —— 测试不需要任何额外服务
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            // ToList 物化:messages 是 IEnumerable,可能多次枚举(IChatClient 实现可重放)
            Calls.Add((messages.ToList(), options));
            return Task.FromResult(NextResponse ?? new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Add((messages.ToList(), options));
            if (NextStreamingUpdates is not null)
            {
                foreach (var update in NextStreamingUpdates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Yield();   // 让出调度器,避免 CPU 100% 死循环
                    yield return update;
                }
            }
        }

        public void Dispose() { }
    }
}
