using ClawCode.Agents;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Agents
{
    /// <summary>
    /// ClawCode.SendAsync 的 todo reminder 注入测试 -- 验证每轮 LLM 调用前,
    /// 当前 todo 状态被拼成 <c>&lt;system-reminder&gt;</c> 注入到 messages 末尾(对标 Claude Code)。
    ///
    /// 直接走 SendAsync + FakeChatClient(抄 SendAsyncRetryTests.cs 的最小启动模式):
    ///   1) Create agent with optional ITodoStore
    ///   2) Drain agent.SendAsync("hi") -- FakeChatClient 记下每次调用的 messages
    ///   3) 断言 chat.Calls[0].Messages 是否含 reminder
    ///
    /// 不测持久化(内存存储),不测 TodoWrite 工具本身(见 TodoWriteToolTests.cs)。
    /// </summary>
    public class TodoReminderTests
    {
        // 构造一个能正常 init 的 ClawCode 实例 -- 抄 SendAsyncRetryTests.cs:21
        //   todoStore 可选:null = 不注入 reminder(向后兼容);非 null = 每轮注入当前 todo
        private static async Task<IClawAgent> CreateAgent(FakeChatClient chat, ITodoStore? todoStore = null)
        {
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback(),
                todoStore: todoStore);
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "reminder-test-agent",
                Tools = System.Array.Empty<AIFunction>()
            };
            return factory.Create(config);
        }

        // 把一轮 SendAsync 跑完 -- 让 FakeChatClient 至少记录一次调用(messages 进 chat.Calls)
        private static async Task DrainSendAsync(IClawAgent agent, string userMsg = "hi")
        {
            await foreach (var _ in agent.SendAsync(userMsg, CancellationToken.None))
            {
                // 不关心 chunk,只要让 SendAsync 跑完(触发 RunStreamingAsync -> chat.Calls 落一条)
            }
        }

        // 收集所有 user role 消息的文本(reminder 是 ChatRole.User + <system-reminder> 标签)
        private static string AllUserText(IList<ChatMessage> messages)
        {
            return string.Join("\n", messages
                .Where(m => m.Role == ChatRole.User)
                .Select(m => m.Text ?? ""));
        }

        // ============================================================================
        // 1) todoStore 为 null -> 不注入 reminder(向后兼容老调用方 / Subagent 场景)
        // ============================================================================
        [Fact]
        public async Task Reminder_todoStore为null_不注入()
        {
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "ok")
                }
            };
            await using var agent = await CreateAgent(chat, todoStore: null);

            await DrainSendAsync(agent);

            Assert.NotEmpty(chat.Calls);
            var userText = AllUserText(chat.Calls[0].Messages);
            Assert.DoesNotContain("<system-reminder>", userText);
            Assert.DoesNotContain("Current todo list", userText);
        }

        // ============================================================================
        // 2) todoStore 是空列表 -> 不注入 reminder(空列表没信息量,省 token)
        // ============================================================================
        [Fact]
        public async Task Reminder_todoStore为空_不注入()
        {
            var store = new TodoStore();  // 空 store,GetAll 返空数组
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "ok")
                }
            };
            await using var agent = await CreateAgent(chat, todoStore: store);

            await DrainSendAsync(agent);

            Assert.NotEmpty(chat.Calls);
            var userText = AllUserText(chat.Calls[0].Messages);
            Assert.DoesNotContain("<system-reminder>", userText);
            Assert.DoesNotContain("Current todo list", userText);
        }

        // ============================================================================
        // 3) todoStore 有 1 个 pending -> messages 含 <system-reminder> + "[ ]" + Content
        // ============================================================================
        [Fact]
        public async Task Reminder_有1个pending_注入SystemReminder含空框()
        {
            var store = new TodoStore();
            store.Replace(new List<TodoItem>
            {
                new("Fix auth bug", "Fixing auth bug", TodoStatuses.Pending),
            });

            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "ok")
                }
            };
            await using var agent = await CreateAgent(chat, todoStore: store);

            await DrainSendAsync(agent);

            Assert.NotEmpty(chat.Calls);
            var userText = AllUserText(chat.Calls[0].Messages);
            Assert.Contains("<system-reminder>", userText);
            Assert.Contains("Current todo list", userText);
            Assert.Contains("[ ]", userText);              // pending 标记
            Assert.Contains("Fix auth bug", userText);
            Assert.Contains("</system-reminder>", userText);
            // pending 项不该带 ActiveForm(省 token -- 只 in_progress 才带)
            Assert.DoesNotContain("Fixing auth bug", userText);
        }

        // ============================================================================
        // 4) todoStore 有 1 个 in_progress -> reminder 含 "[~]" + ActiveForm
        // ============================================================================
        [Fact]
        public async Task Reminder_有1个in_progress_注入含波浪线和ActiveForm()
        {
            var store = new TodoStore();
            store.Replace(new List<TodoItem>
            {
                new("Implement feature", "Implementing feature", TodoStatuses.InProgress),
            });

            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "ok")
                }
            };
            await using var agent = await CreateAgent(chat, todoStore: store);

            await DrainSendAsync(agent);

            Assert.NotEmpty(chat.Calls);
            var userText = AllUserText(chat.Calls[0].Messages);
            Assert.Contains("<system-reminder>", userText);
            Assert.Contains("[~]", userText);                       // in_progress 标记
            Assert.Contains("Implement feature", userText);         // Content
            Assert.Contains("Implementing feature", userText);      // ActiveForm(in_progress 才带)
            Assert.Contains("in progress:", userText);              // "(in progress: ...)" 前缀
        }

        // ============================================================================
        // 5) todoStore 有 1 个 completed -> reminder 含 "[x]"
        // ============================================================================
        [Fact]
        public async Task Reminder_有1个completed_注入含对勾()
        {
            var store = new TodoStore();
            store.Replace(new List<TodoItem>
            {
                new("Done task", "Doing task", TodoStatuses.Completed),
            });

            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "ok")
                }
            };
            await using var agent = await CreateAgent(chat, todoStore: store);

            await DrainSendAsync(agent);

            Assert.NotEmpty(chat.Calls);
            var userText = AllUserText(chat.Calls[0].Messages);
            Assert.Contains("<system-reminder>", userText);
            Assert.Contains("[x]", userText);                  // completed 标记
            Assert.Contains("Done task", userText);
            // completed 项不该带 ActiveForm(只 in_progress 才带)
            Assert.DoesNotContain("Doing task", userText);
        }

        // ============================================================================
        // 6) 混合状态 -- pending + in_progress + completed 全在一个 reminder 里
        //    验证三项都按顺序渲染,各带对应标记
        // ============================================================================
        [Fact]
        public async Task Reminder_混合状态_三个标记都出现()
        {
            var store = new TodoStore();
            store.Replace(new List<TodoItem>
            {
                new("Pending task", "Pending form", TodoStatuses.Pending),
                new("Active task", "Active form", TodoStatuses.InProgress),
                new("Done task", "Done form", TodoStatuses.Completed),
            });

            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "ok")
                }
            };
            await using var agent = await CreateAgent(chat, todoStore: store);

            await DrainSendAsync(agent);

            Assert.NotEmpty(chat.Calls);
            var userText = AllUserText(chat.Calls[0].Messages);
            Assert.Contains("[ ]", userText);   // pending
            Assert.Contains("[~]", userText);   // in_progress
            Assert.Contains("[x]", userText);   // completed
            Assert.Contains("Pending task", userText);
            Assert.Contains("Active task", userText);
            Assert.Contains("Done task", userText);
            Assert.Contains("Active form", userText);     // in_progress 带 ActiveForm
            Assert.DoesNotContain("Pending form", userText);  // pending 不带
            Assert.DoesNotContain("Done form", userText);     // completed 不带
        }
    }
}
