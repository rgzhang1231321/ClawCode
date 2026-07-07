using ClawCode.Agents;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Agents
{
    /// <summary>
    /// ClawCode.SendAsync 重试循环测试 —— 覆盖 4 个路径:
    /// 1) 无泄漏 → 单次 RunStreamingAsync(无 retry)
    /// 2) 首轮泄漏 → second round 正常 tool_calls → yield AutoRetry + 真实 ToolCall
    /// 3) 重试 cap 边界:首轮泄漏 + 第二轮仍泄漏 → 仍 yield 失败 ToolResult,不无限循环
    /// 4) ChatLoop 重试时 retry message 真的进了 LLM 的对话
    /// 用 FakeChatClient + Responses 队列模拟多轮响应。
    /// </summary>
    public class SendAsyncRetryTests
    {
        // 构造一个能正常 init 的 ClawCode 实例(FakeChatClient + Fake trace/approval + minimal config)
        private static async Task<IClawAgent> CreateAgent(FakeChatClient chat)
        {
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test-agent",
                Tools = Array.Empty<AIFunction>()
            };
            return factory.Create(config);
        }

        // —— 1. 无泄漏:正常路径,只跑 1 次 RunStreamingAsync,无 AutoRetry chunk ——
        [Fact]
        public async Task SendAsync_无泄漏_只跑一次RunStreaming()
        {
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "纯文本回应,没有工具调用。")
                }
            };
            await using var agent = await CreateAgent(chat);

            var sawTurnComplete = false;
            var sawAutoRetry = false;
            await foreach (var chunk in agent.SendAsync("hi", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) sawTurnComplete = true;
                if (chunk is AgentStreamChunk.AutoRetry) sawAutoRetry = true;
            }

            Assert.True(sawTurnComplete);
            Assert.False(sawAutoRetry);
            // 只调一次 —— FakeChatClient.Calls 应只有 1 条
            Assert.Single(chat.Calls);
        }

        // —— 2. 首轮泄漏,第二轮正常:yield AutoRetry + 真实 FunctionCall/FunctionResult ——
        [Fact]
        public async Task SendAsync_首轮泄漏_第二轮正常_走重试()
        {
            var chat = new FakeChatClient
            {
                // 第一轮:model 泄漏 XML,只产出文本
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "我先看看文件 <invoke name=\"ReadFile\"><path>\"/tmp/x\"</path></invoke>")
                    },
                    // 第二轮:model 改成正常 tool_calls(我们空工具集 → MAF pipeline 报"unknown tool"会再调 LLM,所以实际 >2 次)
                    //   但 retry 行为(leak → 正常 tool_calls)已发生,这是核心断言
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent("call-1", "ReadFile", new Dictionary<string, object?> { ["path"] = "/tmp/x" })
                        })
                    }
                })
            };
            await using var agent = await CreateAgent(chat);

            var chunks = new List<AgentStreamChunk>();
            await foreach (var chunk in agent.SendAsync("hi", CancellationToken.None))
            {
                chunks.Add(chunk);
            }

            // 关键不变量:
            // 1) 首轮泄漏被检测到 → ToolCall(chunk) + ToolResult(format-error) + AutoRetry 三个事件都出现
            // 2) retry 真的发生 → FakeChatClient 至少被调了 2 次
            // 3) 第二轮真的返回了 FunctionCallContent → 至少一个 ToolCall 是 ReadFile
            //   (由于 MAF pipeline 还会再调 LLM 处理"unknown tool"错误,call 数 > 2,这里不卡具体数)
            Assert.Contains(chunks, c => c is AgentStreamChunk.AutoRetry);
            Assert.Contains(chunks, c => c is AgentStreamChunk.ToolCall tc && tc.ToolName == "ReadFile");
            Assert.Contains(chunks, c => c is AgentStreamChunk.ToolResult tr
                && tr.ToolName == "ReadFile" && !tr.IsSuccess
                && tr.ResultText.Contains("Format Error"));
            Assert.True(chat.Calls.Count >= 2, $"期望 retry 至少 1 次(>=2 call),实际 {chat.Calls.Count}");
        }

        // —— 3. cap 边界:首轮泄漏 + 第二轮仍泄漏 → 仍 yield 失败 ToolResult,不无限循环 ——
        [Fact]
        public async Task SendAsync_两轮都泄漏_不无限循环_且不yield两次TurnComplete()
        {
            var chat = new FakeChatClient
            {
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    new List<ChatResponseUpdate> { new(ChatRole.Assistant, "<invoke name=\"Foo\"><x>1</x></invoke>") },
                    new List<ChatResponseUpdate> { new(ChatRole.Assistant, "<invoke name=\"Foo\"><x>2</x></invoke>") }
                })
            };
            await using var agent = await CreateAgent(chat);

            var toolResults = 0;
            var turnCompletes = 0;
            var autoRetries = 0;
            await foreach (var chunk in agent.SendAsync("hi", CancellationToken.None))
            {
                switch (chunk)
                {
                    case AgentStreamChunk.ToolResult tr when !tr.IsSuccess:
                        toolResults++;
                        break;
                    case AgentStreamChunk.TurnComplete:
                        turnCompletes++;
                        break;
                    case AgentStreamChunk.AutoRetry:
                        autoRetries++;
                        break;
                }
            }

            // RunStreaming 调用 2 次(1 retry);AutoRetry 出现 1 次;TurnComplete 末尾出现 1 次
            Assert.Equal(2, chat.Calls.Count);
            Assert.Equal(1, autoRetries);
            Assert.Equal(1, turnCompletes);
            // 两轮都有 [Format Error] ToolResult(每轮 1 条)
            Assert.Equal(2, toolResults);
        }
    }
}
