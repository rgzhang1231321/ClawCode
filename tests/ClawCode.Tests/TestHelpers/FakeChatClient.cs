using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Linq;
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

        // 多轮响应队列(GetStreamingResponseAsync):每次调用从队首取一个 batch 用完丢弃
        //   配合 ClawCode.SendAsync 的重试循环 —— "第一次泄漏"→"第二次正常" 这种场景
        //   同时设置 NextStreamingUpdates 和 Responses 时,Responses 优先(更明确语义)
        public Queue<List<ChatResponseUpdate>>? Responses { get; set; }

        // 多轮响应队列(GetResponseAsync):每次调用从队首取一个 ChatResponse 用完丢弃
        //   Phase 18 加入 —— MAF FunctionInvocation 中间件走 GetResponseAsync(不是 streaming),
        //   所以多轮 FunctionCall 场景需要这个。
        public Queue<ChatResponse>? NonStreamingResponses { get; set; }

        // llm-retry 测试用的异常注入(非流式):
        //   每次 GetResponseAsync 调用前出队一个,非 null 就抛(模拟 LLM 失败)
        //   出队 null = 这次调用正常,走 NonStreamingResponses / NextResponse 逻辑
        //   队列为空 / null = 不启用异常注入(向后兼容,现有测试不动)
        //   典型用法:Queue = [Exc1, Exc2, Exc3, null] 模拟"前 3 次失败,第 4 次成功"
        public Queue<Exception?>? GetResponseExceptions { get; set; }

        // llm-retry 测试用的异常注入(流式):
        //   每次 GetStreamingResponseAsync 调用前出队一个,非 null 表示这次要抛异常
        //   抛出时机由 ThrowAfterYieldingNChunks 决定(0 = 首 chunk 前,N = yield N 个之后)
        public Queue<Exception?>? GetStreamingExceptions { get; set; }

        // 流式异常抛出时机(配合 GetStreamingExceptions):
        //   默认 0 = 首 chunk 前抛(进入 yield 循环后第一个 chunk 都没 yield 就抛)
        //   N > 0 = yield N 个 chunk 之后抛
        //   现有不设 GetStreamingExceptions 的测试不受影响(异常路径根本不走)
        public int ThrowAfterYieldingNChunks { get; set; } = 0;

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
            // 模拟真实 HTTP 客户端:进来先 check CT(cancelled 立即抛 OCE)
            //   没这一行 → cancelled 测试会拿到内层异常的"原类型"而不是 OCE,语义不清
            cancellationToken.ThrowIfCancellationRequested();
            // 异常注入:出队一个,非 null 就抛(llm-retry 测试用)
            if (GetResponseExceptions is { Count: > 0 })
            {
                var ex = GetResponseExceptions.Dequeue();
                if (ex is not null)
                {
                    throw ex;
                }
            }
            // 优先用 NonStreamingResponses 队列(多轮场景);为空时回退到 NextResponse(单次)
            if (NonStreamingResponses is { Count: > 0 })
            {
                return Task.FromResult(NonStreamingResponses.Dequeue());
            }
            return Task.FromResult(NextResponse ?? new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Add((messages.ToList(), options));
            // 异常注入:出队一个,非 null 记为 pendingException(llm-retry 测试用)
            Exception? pendingException = null;
            if (GetStreamingExceptions is { Count: > 0 })
            {
                pendingException = GetStreamingExceptions.Dequeue();
            }
            // 优先用 Responses 队列(多轮场景);为空时回退到 NextStreamingUpdates(单次)
            var updates = Responses is { Count: > 0 } ? Responses.Dequeue()
                       : NextStreamingUpdates;
            if (updates is not null)
            {
                var idx = 0;
                foreach (var update in updates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // 异常注入:idx == ThrowAfterYieldingNChunks 时抛 pendingException
                    //   0 = 首 chunk 前(进 foreach 立即抛,0 chunks 已 yield)
                    //   N = yield N 个之后抛(0..N-1 已 yield,N 是抛出点)
                    if (pendingException is not null && idx == ThrowAfterYieldingNChunks)
                    {
                        throw pendingException;
                    }
                    await Task.Yield();   // 让出调度器,避免 CPU 100% 死循环
                    yield return update;
                    idx++;
                }
            }
        }

        public void Dispose() { }
    }
}
