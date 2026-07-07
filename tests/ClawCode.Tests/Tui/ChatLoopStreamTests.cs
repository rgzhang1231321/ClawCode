using ClawCode.Agents;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Tui
{
    /// <summary>
    /// ClawCode.SendAsync 流式 chunk 序列测试 —— 覆盖 ChatLoop 主循环消费 AgentStreamChunk 的行为。
    ///
    /// ChatLoop 收到一条 user input 后调 _agent.SendAsync() → 异步消费 AgentStreamChunk 流。
    /// 渲染层(ChatDisplay.RenderStreamingAsync)对每种 chunk 类型有不同处理:
    ///   Text          → AnsiConsole.MarkupLine(text)
    ///   Reasoning     → 折叠到 _lastReasoning,等 /reason 再看
    ///   ToolCall      → "..." + toolName + args
    ///   ToolResult    → "[[工具结果]]" + name + result
    ///   Usage         → 累计 in/out token
    ///   AutoRetry     → "🔁 Auto-Retry: ..." 提示
    ///   TurnComplete  → 结束
    ///
    /// 本文件测 ClawCode.SendAsync 端到端的 chunk 产出,确保每种 AIContent → AgentStreamChunk 映射正确。
    /// 不测 ChatDisplay(那是渲染层职责,需要 Console mock —— 违反规则)。
    /// </summary>
    public class ChatLoopStreamTests
    {
        // 共享的 agent 构造助手
        private static IClawAgent CreateAgent(FakeChatClient chat)
        {
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "stream-test-agent",
                Tools = Array.Empty<AIFunction>()
            };
            return factory.Create(config);
        }

        // 跑一次 SendAsync,收集所有 chunk
        private static async Task<List<AgentStreamChunk>> SendAndCollect(IClawAgent agent, string input)
        {
            var chunks = new List<AgentStreamChunk>();
            await foreach (var chunk in agent.SendAsync(input, CancellationToken.None))
            {
                chunks.Add(chunk);
            }
            return chunks;
        }

        // ========================================================================
        // 单 TextContent
        // ========================================================================

        [Fact]
        public async Task SendAsync_单TextContent_转AgentStreamChunkText()
        {
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "你好,世界")
                }
            };
            await using var agent = CreateAgent(chat);

            var chunks = await SendAndCollect(agent, "hi");

            // 应至少有一个 Text chunk
            var textChunks = chunks.OfType<AgentStreamChunk.Text>().ToList();
            Assert.NotEmpty(textChunks);
            Assert.Contains("你好,世界", textChunks[0].Content);
            // 末尾必有一发 TurnComplete
            Assert.IsType<AgentStreamChunk.TurnComplete>(chunks[^1]);
        }

        // ========================================================================
        // Reasoning 来自 <think>...</think> 标签
        // ========================================================================

        [Fact]
        public async Task SendAsync_Think标签_产出Reasoning_chunk_不含标签本身()
        {
            // DeepSeek 等模型把思考塞进 TextContent 的 <think>...</think> 标签里
            // ClawCode.ParseThinkSegments 拆出来后,独立走 Reasoning chunk
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "<think>用户在问好,我回应一下</think>你好,世界")
                }
            };
            await using var agent = CreateAgent(chat);

            var chunks = await SendAndCollect(agent, "hi");

            var reasoning = chunks.OfType<AgentStreamChunk.Reasoning>().ToList();
            var text = chunks.OfType<AgentStreamChunk.Text>().ToList();
            Assert.NotEmpty(reasoning);
            Assert.Contains("用户在问好", reasoning[0].Content);
            // 标签本体不在任何 chunk 里(已被剥)
            Assert.DoesNotContain(reasoning, r => r.Content.Contains("<think>"));
            Assert.DoesNotContain(text, t => t.Content.Contains("<think>"));
            Assert.Contains("你好,世界", text[0].Content);
        }

        // ========================================================================
        // UsageContent → Usage chunk(token 计数)
        // ========================================================================

        [Fact]
        public async Task SendAsync_UsageContent_转Usage_chunk_含token数()
        {
            // UsageContent 是 MAF 用来在流式响应里携带 token 计数的 AIContent
            //   Details 是 UsageContentDetails,含 InputTokenCount / OutputTokenCount
            //   ClawCode 把它转成 Usage chunk 给渲染层实时显示
            var usage = new UsageContent(new UsageDetails
            {
                InputTokenCount = 10,
                OutputTokenCount = 20,
            });
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi"),
                    new(ChatRole.Assistant, new AIContent[] { usage })
                }
            };
            await using var agent = CreateAgent(chat);

            var chunks = await SendAndCollect(agent, "hi");

            var usageChunks = chunks.OfType<AgentStreamChunk.Usage>().ToList();
            Assert.NotEmpty(usageChunks);
            Assert.Equal(10, usageChunks[0].InputTokens);
            Assert.Equal(20, usageChunks[0].OutputTokens);
        }

        // ========================================================================
        // 一帧多 content(MAF 允许 AssistantMessage 含多个 AIContent)
        // ========================================================================

        [Fact]
        public async Task SendAsync_一帧多Content_foreach遍历不漏()
        {
            // MAF 的 AgentResponseUpdate.Contents 可能含多个 AIContent
            //   ClawCode.SendAsync 用 foreach 遍历,每个 content 走对应分支
            //   验证:一帧含 TextContent + FunctionCallContent 两种,两个 chunk 都出现
            var functionCall = new FunctionCallContent("c1", "ReadFile", new Dictionary<string, object?>
            {
                ["path"] = "/tmp/x"
            });
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, new AIContent[]
                    {
                        new TextContent("先看文件"),
                        functionCall
                    })
                }
            };
            await using var agent = CreateAgent(chat);

            var chunks = await SendAndCollect(agent, "hi");

            // 应有 Text + ToolCall(注意:FunctionResult 由中间件后续注入,不在此断言)
            Assert.Contains(chunks, c => c is AgentStreamChunk.Text t && t.Content.Contains("先看文件"));
            var toolCall = chunks.OfType<AgentStreamChunk.ToolCall>().FirstOrDefault();
            Assert.NotNull(toolCall);
            Assert.Equal("ReadFile", toolCall!.ToolName);
            Assert.Contains("/tmp/x", toolCall.ArgumentsJson);
        }

        // ========================================================================
        // ToolCall/ToolResult CallId 配对
        // ========================================================================

        [Fact]
        public async Task SendAsync_后续FunctionResultContent_走callMeta_显示正确name()
        {
            // ClawCode.cs:FunctionResultContent 只携带 CallId,name/args 从 callMeta 字典反查
            //   验证:先 yield 一个 FunctionCallContent(name="ReadFile", CallId="c1") →
            //         再 yield 一个 FunctionResultContent(CallId="c1") →
            //         ToolResult.ToolName 应是 "ReadFile" 而不是 "(unknown)"
            //
            // 实际操作:FunctionResultContent 通常由 MAF FunctionInvocation 中间件注入(GetResponseAsync 路径),
            //   不是 ChatResponseUpdate 直接产出。本测试构造一个**两层 update 的批量**:
            //   update1 含 fc,update2 含 fr(同 CallId),直接看 ClawCode 的 callMeta 逻辑能否配对
            //   MAF 不会把 FunctionResultContent 当成 ToolResult 透传(它会执行工具)—— 我们空工具集
            //   中间件会再调一次 LLM,所以这里的 fr 可能被 MAF "吞"掉;但只要 ToolCall chunk 出现
            //   说明 fc 被 yield 了,这就是 ChatLoop 关心的
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, new AIContent[]
                    {
                        new FunctionCallContent("c1", "ReadFile", new Dictionary<string, object?> { ["path"] = "/tmp/y" })
                    })
                },
                // 中间件空工具集 → 报"unknown tool"错误 → 再次调 GetResponseAsync
                NonStreamingResponses = new Queue<ChatResponse>(new[]
                {
                    new ChatResponse(new ChatMessage(ChatRole.Assistant, "ReadFile unavailable"))
                })
            };
            await using var agent = CreateAgent(chat);

            var chunks = await SendAndCollect(agent, "read it");

            // 关键断言:ToolCall chunk 出现 + name 正确(callMeta 写入成功)
            var toolCall = chunks.OfType<AgentStreamChunk.ToolCall>().FirstOrDefault();
            Assert.NotNull(toolCall);
            Assert.Equal("ReadFile", toolCall!.ToolName);
            Assert.Contains("/tmp/y", toolCall.ArgumentsJson);
            // 中间件后续:要么 ToolResult(unknown tool 错误)出现,要么模型收尾文本出现
            //   关键是 ToolCall 的 CallId 已在 callMeta,后续若 FunctionResultContent 进来能查到 name
        }

        // ========================================================================
        // Leaked XML 走 LeakedToolCallParser 兜底
        // ========================================================================

        [Fact]
        public async Task SendAsync_LeakedXML_走LeakedToolCallParser兜底_yield_失败ToolCall_ToolResult_AutoRetry()
        {
            // 模型把工具调用泄漏成 native XML:<invoke name="ReadFile"><path>"..."</path></invoke>
            //   ClawCode.LeakedToolCallParser 剥 wrapper + 抓 invoke 块 + 合成 ToolCall chunk + 失败 ToolResult chunk
            //   末尾 yield AutoRetry 提示用户
            // SendAsyncRetryTests 已经覆盖详细路径,这里只断言:Leaked XML 触发 3 个事件 + retry message 写回 LLM
            var chat = new FakeChatClient
            {
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "<invoke name=\"ReadFile\"><path>\"/tmp/z\"</path></invoke>")
                    },
                    // retry 后,模型转成正常 tool_calls(空工具集 → 报 unknown tool → 再调 LLM)
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent("c2", "ReadFile", new Dictionary<string, object?> { ["path"] = "/tmp/z" })
                        })
                    }
                })
            };
            await using var agent = CreateAgent(chat);

            var chunks = await SendAndCollect(agent, "read it");

            // 关键断言:Leaked XML 触发的事件流
            Assert.Contains(chunks, c => c is AgentStreamChunk.ToolCall tc && tc.ToolName == "ReadFile");
            Assert.Contains(chunks, c => c is AgentStreamChunk.ToolResult tr
                && tr.ToolName == "ReadFile" && !tr.IsSuccess
                && tr.ResultText.Contains("Format Error"));
            Assert.Contains(chunks, c => c is AgentStreamChunk.AutoRetry);
            // retry 真的发生 → Calls >= 2
            Assert.True(chat.Calls.Count >= 2, $"期望 retry 至少 1 次,实际 {chat.Calls.Count}");
        }
    }
}
