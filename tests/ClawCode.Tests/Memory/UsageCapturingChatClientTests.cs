using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Agents.Memory;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using Xunit;

namespace ClawCode.Tests.Memory
{
    /// <summary>
    /// <see cref="UsageCapturingChatClient"/> 装饰器测试。
    ///
    /// 验证:
    ///   1) 非流式响应:Usage.TotalTokenCount 被捕获到 LastTotalTokens
    ///   2) 流式响应:最后一个 update 的 UsageContent.Details 被捕获
    ///   3) Usage=null 或 TotalTokenCount=0 不更新(保留上次值)
    ///   4) 初始状态 LastTotalTokens 是 null
    ///   5) Reset() 清空 captured usage
    /// </summary>
    public class UsageCapturingChatClientTests
    {
        // -- 1. 非流式响应 --
        [Fact]
        public async Task GetResponseAsync_捕获TotalTokenCount到LastTotalTokens()
        {
            var fake = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
                {
                    Usage = new UsageDetails { TotalTokenCount = 12345, InputTokenCount = 10000, OutputTokenCount = 2345 }
                }
            };
            var capturer = new UsageCapturingChatClient(fake);

            // 初始状态 null
            Assert.Null(capturer.LastTotalTokens);

            await capturer.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") });

            Assert.Equal(12345, capturer.LastTotalTokens);
        }

        // -- 2. 流式响应 --
        [Fact]
        public async Task GetStreamingResponseAsync_捕获最后Update的UsageContent()
        {
            var fake = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hello") { },
                    new(ChatRole.Assistant, " world") { },
                    // 最后一个 update 带 UsageContent(MAF OpenAI 实现就是这样发)
                    new()
                    {
                        Contents = new List<AIContent>
                        {
                            new UsageContent(new UsageDetails { TotalTokenCount = 9999 })
                        }
                    }
                }
            };
            var capturer = new UsageCapturingChatClient(fake);

            // 流式消费
            var updates = new List<ChatResponseUpdate>();
            await foreach (var u in capturer.GetStreamingResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") }))
            {
                updates.Add(u);
            }

            Assert.Equal(9999, capturer.LastTotalTokens);
            Assert.Equal(3, updates.Count);  // 转发所有 update
        }

        // -- 3. Usage=null 或 TotalTokenCount=0 不更新 --
        [Fact]
        public async Task GetResponseAsync_Usage为null_保留上次值()
        {
            var fake = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
                {
                    Usage = new UsageDetails { TotalTokenCount = 5000 }
                }
            };
            var capturer = new UsageCapturingChatClient(fake);

            // 第一次:捕获 5000
            await capturer.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "first") });
            Assert.Equal(5000, capturer.LastTotalTokens);

            // 第二次:Usage=null -> 保留 5000(不重置)
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "second")) { Usage = null };
            await capturer.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "second") });
            Assert.Equal(5000, capturer.LastTotalTokens);
        }

        [Fact]
        public async Task GetResponseAsync_TotalTokenCount为0_不更新()
        {
            var fake = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
                {
                    Usage = new UsageDetails { TotalTokenCount = 7000 }
                }
            };
            var capturer = new UsageCapturingChatClient(fake);

            await capturer.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "first") });
            Assert.Equal(7000, capturer.LastTotalTokens);

            // 第二次:TotalTokenCount=0(某些 provider 出错时返 0)-> 保留 7000
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "second"))
            {
                Usage = new UsageDetails { TotalTokenCount = 0 }
            };
            await capturer.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "second") });
            Assert.Equal(7000, capturer.LastTotalTokens);
        }

        // -- 4. 初始状态 --
        [Fact]
        public void 初始状态_LastTotalTokens为null()
        {
            var fake = new FakeChatClient();
            var capturer = new UsageCapturingChatClient(fake);
            Assert.Null(capturer.LastTotalTokens);
        }

        // -- 5. Reset 清空 --
        [Fact]
        public async Task Reset_清空CapturedUsage()
        {
            var fake = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
                {
                    Usage = new UsageDetails { TotalTokenCount = 1234 }
                }
            };
            var capturer = new UsageCapturingChatClient(fake);
            await capturer.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") });
            Assert.Equal(1234, capturer.LastTotalTokens);

            capturer.Reset();

            Assert.Null(capturer.LastTotalTokens);
        }
    }
}
