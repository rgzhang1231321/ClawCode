using ClawCode.Core.Models;
using ClawCode.Agents;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Agents
{
    /// <summary>
    /// AgentFactory 测试 —— 验证构造参数校验 + Create 返回的 agent 拿到正确 Id/Name + 工具传递。
    /// 用 FakeChatClient 替代真实 LLM,纯单元测试无网络依赖。
    /// </summary>
    public class AgentFactoryTests
    {
        [Fact]
        public void 构造_ChatClient为null抛()
        {
            var trace = new FakeFrameworkTrace();
            var approval = new FakeApprovalCallback();
            Assert.Throws<ArgumentNullException>(() => new AgentFactory(null!, trace, approval));
        }

        [Fact]
        public void 构造_Trace为null抛()
        {
            var chat = new FakeChatClient();
            var approval = new FakeApprovalCallback();
            Assert.Throws<ArgumentNullException>(() => new AgentFactory(chat, null!, approval));
        }

        [Fact]
        public void 构造_Approval为null抛()
        {
            var chat = new FakeChatClient();
            var trace = new FakeFrameworkTrace();
            Assert.Throws<ArgumentNullException>(() => new AgentFactory(chat, trace, null!));
        }

        [Fact]
        public void Create_Config为null抛()
        {
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());

            Assert.Throws<ArgumentNullException>(() => factory.Create(null!));
        }

        [Fact]
        public async Task Create_返回非空Agent_且IdName匹配()
        {
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test-agent"
            };

            // IClawAgent : IAsyncDisposable,用 await using(不是 using)
            await using var agent = factory.Create(config);

            Assert.NotNull(agent);
            Assert.Equal("test-agent", agent.Name);
            Assert.Equal(config.Id, agent.Id);
        }

        [Fact]
        public async Task Create_Name为空_用默认ClawCode()
        {
            // ClawCode.Name 实现:_config.Name 为空时退到 "ClawCode"
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New() };

            await using var agent = factory.Create(config);

            Assert.Equal("ClawCode", agent.Name);
        }

        [Fact]
        public async Task Create_Id为空_自动生成()
        {
            // ClawCode.Id 实现:_config.Id 为空时调 AgentId.New()
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig { Name = "test" };

            await using var agent = factory.Create(config);

            Assert.False(string.IsNullOrWhiteSpace(agent.Id.Value));
        }

        [Fact]
        public async Task Create_CurrentSessionId非空()
        {
            // ClawCode 构造时立即生成 SessionId.New()
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New() };

            await using var agent = factory.Create(config);

            Assert.False(string.IsNullOrWhiteSpace(agent.CurrentSessionId.Value));
        }

        [Fact]
        public async Task Create_工具传给ChatOptions()
        {
            // 关键契约:AgentConfig.Tools 必须被包成 ChatOptions.Tools 传给底层 IChatClient
            // 通过 FakeChatClient.Calls 拿到调用记录,断言 options.Tools 包含我们的 fakeTool
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());

            AIFunction fakeTool = AIFunctionFactory.Create(
                () => "tool-result",
                "fakeTool",
                "A fake tool for testing");
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Tools = new[] { fakeTool }
            };

            await using var agent = factory.Create(config);

            // 触发一次 SendAsync,内部会调 IChatClient.GetStreamingResponseAsync
            await foreach (var chunk in agent.SendAsync("test", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }

            // FakeChatClient 应该记录到一次调用
            Assert.NotEmpty(chat.Calls);
            var (_, options) = chat.Calls[0];
            Assert.NotNull(options?.Tools);
            Assert.Single(options!.Tools!);
            Assert.Equal("fakeTool", options.Tools![0].Name);
        }
    }
}
