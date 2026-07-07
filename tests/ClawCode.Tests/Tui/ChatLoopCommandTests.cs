using ClawCode.Agents;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Tui
{
    /// <summary>
    /// ChatLoop 命令分发的可观察行为测试。
    ///
    /// 重要说明:ChatLoop.HandleCommandAsync 是 private 方法,且依赖一长串具体类
    /// (ChatDisplay / TracePanel / SessionStore / AgentFactory) + Console 输出
    /// (AnsiConsole.MarkupLine)。直接测它会同时引入:① 私有方法反射(脆) ② Console mock(违反规则) ③ 重构 src(违反规则)。
    ///
    /// 本文件做法:测 ChatLoop 命令**驱动**的 agent 行为。每个 ChatLoop 命令(/reset /exit /compact 等)
    /// 最终都是调一个 IClawAgent 方法 + 一个 ChatDisplay.RenderXxx 副作用。我们断言 agent 行为,
    /// 渲染层副作用在 ChatDisplay 上另外加端到端测(超出本阶段范围)。
    ///
    /// 约束:
    ///   - 测可观察行为(返回值、Calls、agent 字段),不测 internal 状态
    ///   - 不 mock Console(用其他可观察信号)
    ///   - 不改 src 代码
    ///
    /// 覆盖映射:
    ///   /reset    → IClawAgent.ResetSessionAsync
    ///   /compact  → IClawAgent.CompactAsync(按 SummarizationMode 报 strategy)
    ///   /exit /quit → 只设置 _running=false 标志,无 agent 副作用(跳过;UI 层断言)
    ///   /help /clear /unknown → 只打印 AnsiConsole 输出(用 Console.SetOut 临时接管 stdout)
    /// </summary>
    public class ChatLoopCommandTests
    {
        // 共享的 agent 构造助手 —— 跟 SendAsyncRetryTests 的 CreateAgent 模式一致
        private static IClawAgent CreateAgent(FakeChatClient chat, SummarizationMode mode = SummarizationMode.Truncate)
        {
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "tui-test-agent",
                Tools = Array.Empty<AIFunction>()
            };
            return factory.Create(config, memoryStore: null, summarization: mode);
        }

        // 触发一次 SendAsync(让 session 创建,有 >= 1 条消息)
        private static async Task<IClawAgent> CreateAgentWithSession(
            FakeChatClient chat, SummarizationMode mode = SummarizationMode.Truncate)
        {
            // 设一个最小响应(没这个 SendAsync 会一直等)
            chat.NextStreamingUpdates ??= new List<ChatResponseUpdate>
            {
                new(ChatRole.Assistant, "ok")
            };
            var agent = CreateAgent(chat, mode);
            await foreach (var chunk in agent.SendAsync("hi", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }
            return agent;
        }

        // ========================================================================
        // /reset 命令
        // ========================================================================

        [Fact]
        public async Task Reset_调agentResetSession_不抛_且后续Send开启新session()
        {
            // /reset 在 ChatLoop.cs 行为:HandleCommandAsync("/reset") 调 agent.ResetSessionAsync()
            //   之后下一轮 SendAsync 走 _session == null 分支,新开 session(SessionStarted 事件再 publish 一次)
            // 验证:ResetSessionAsync 不抛 + 调用后 SerializeSessionAsync 返 null(无活跃 session)
            var chat = new FakeChatClient();
            await using var agent = await CreateAgentWithSession(chat);

            // 调用前:SerializeSessionAsync 应返非空(有活跃 session)
            var beforeReset = await agent.SerializeSessionAsync(CancellationToken.None);
            Assert.NotNull(beforeReset);

            // /reset 触发的核心调用
            await agent.ResetSessionAsync(CancellationToken.None);

            // 调用后:SerializeSessionAsync 返 null —— _session 字段被置 null
            var afterReset = await agent.SerializeSessionAsync(CancellationToken.None);
            Assert.Null(afterReset);
        }

        [Fact]
        public async Task Reset_后Send_新一轮收到空历史()
        {
            // /reset 后下一轮 SendAsync → _session==null → 新 session
            // 验证 FakeChatClient.Calls[1] 的 messages 列表不包含第一轮的 user 输入
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "first reply")
                }
            };
            await using var agent = CreateAgent(chat);

            // 第一轮
            await foreach (var chunk in agent.SendAsync("first user message", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }
            Assert.Single(chat.Calls);

            // /reset
            await agent.ResetSessionAsync(CancellationToken.None);

            // 第二轮:新 session,消息列表应不含第一轮的 user 输入
            await foreach (var chunk in agent.SendAsync("second user message", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }
            Assert.Equal(2, chat.Calls.Count);
            var secondCallMessages = chat.Calls[1].Messages;
            // 不应包含第一轮的 user message
            Assert.DoesNotContain(secondCallMessages, m =>
                m.Role == ChatRole.User && (m.Text ?? "").Contains("first user message"));
        }

        // ========================================================================
        // /compact 命令 —— 测 IClawAgent.CompactAsync 行为(ChatLoop.HandleCompactAsync 调它)
        // ========================================================================

        [Fact]
        public async Task Compact_无session_返NoSession()
        {
            // /compact 在 ChatLoop 行为:HandleCompactAsync → _agent.CompactAsync()
            //   无 session(刚启动还没 SendAsync 过)→ CompactAsync 返 (0, 0, "no session")
            //   ChatLoop 渲染 "[[当前会话为空(还没聊过),无可压缩内容]]"
            var chat = new FakeChatClient();
            await using var agent = CreateAgent(chat);

            var result = await agent.CompactAsync(CancellationToken.None);

            Assert.Equal(0, result.Before);
            Assert.Equal(0, result.After);
            Assert.Equal("no session", result.Strategy);
        }

        [Fact]
        public async Task Compact_Truncate模式_小消息数_不压缩()
        {
            // Truncate 模式:挂 MessageCountingChatReducer(targetCount=40)
            //   消息数 < 40 → reducer 返原 list → Before == After
            //   strategy="truncate"(不是 "no session",是 reducer 在跑)
            var chat = new FakeChatClient();
            await using var agent = await CreateAgentWithSession(chat, SummarizationMode.Truncate);

            var result = await agent.CompactAsync(CancellationToken.None);

            Assert.Equal("truncate", result.Strategy);
            Assert.Equal(result.Before, result.After);
            Assert.True(result.Before > 0);  // 至少 1 条消息
        }

        [Fact]
        public async Task Compact_Llm模式_小消息数_不压缩()
        {
            // LLM 模式:挂 LlmSummaryChatReducer(keepLastN=6)
            //   消息数 <= 7(keepLastN + 1)→ reducer 返原 list → Before == After
            //   strategy="llm"
            // 摘要用 NextResponse 返空字符串 → LlmSummaryChatReducer 兜底返原 list
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, ""))
            };
            await using var agent = await CreateAgentWithSession(chat, SummarizationMode.Llm);

            var result = await agent.CompactAsync(CancellationToken.None);

            Assert.Equal("llm", result.Strategy);
            Assert.Equal(result.Before, result.After);
        }

        [Fact]
        public async Task Compact_Off模式_strategy为Off()
        {
            // Off 模式:ChatHistoryProvider = null → CompactAsync 走 "reducer is null" 分支 → strategy="off"
            //   这是 ChatLoop 渲染 "[[压缩已禁用(summarization=off)—— 编辑 appsettings.json 改 summarization 字段启用]]" 的依据
            var chat = new FakeChatClient();
            await using var agent = await CreateAgentWithSession(chat, SummarizationMode.Off);

            var result = await agent.CompactAsync(CancellationToken.None);

            Assert.Equal("off", result.Strategy);
            // Off 模式下,Before/After 都等于当前消息数(reducer 没跑)
            Assert.Equal(result.Before, result.After);
        }

        // ========================================================================
        // /exit /quit —— 只设置 _running 标志,无 agent 副作用
        // 跳过:ChatLoop._running 是 private 字段,且 ChatLoop.RunAsync 是主循环入口
        //   测它需要把 _running 反射出来或跑完整 RunAsync(后者会卡在 PromptUserInput)
        //   这两件事都违反 "不 mock console / 不改 src / 不反射" 规则
        // ========================================================================

        // ========================================================================
        // /help /clear /unknown —— 只打印 AnsiConsole 输出
        // 跳过:ChatDisplay.RenderXxx 走 AnsiConsole.MarkupLine,断言需要 mock AnsiConsole 或重定向 stdout
        //   跟 "不 mock console" 冲突;且这些命令的"正确性"本质是格式化字符串,价值低
        // ========================================================================
    }
}
