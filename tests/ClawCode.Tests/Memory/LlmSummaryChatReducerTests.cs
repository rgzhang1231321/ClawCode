using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Agents.Memory;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Memory
{
    /// <summary>
    /// Phase 20:<see cref="LlmSummaryChatReducer"/> 的契约测试。
    /// 覆盖:
    ///   1) 消息数 &lt;= keepLastN + 1 → 不压缩,原样返回
    ///   2) 消息数足够多 → 调 LLM,返 [Summary] + preserved
    ///   3) LLM 抛异常 → 返原 list(不破坏流程)
    ///   4) 摘要消息以 [Summary] 前缀开头
    /// </summary>
    public class LlmSummaryChatReducerTests
    {
        // —— 1. 消息少 → 不压缩 ——
        [Fact]
        public async Task ReduceAsync_消息数小于等于keepLastN加1_不压缩_原样返回()
        {
            var chat = new FakeChatClient();
            var reducer = new LlmSummaryChatReducer(chat, keepLastN: 6);
            // 7 条消息 = keepLastN(6) + 1,正好不压缩
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, "你是一个助手"),
                new(ChatRole.User, "msg 1"),
                new(ChatRole.Assistant, "resp 1"),
                new(ChatRole.User, "msg 2"),
                new(ChatRole.Assistant, "resp 2"),
                new(ChatRole.User, "msg 3"),
                new(ChatRole.Assistant, "resp 3"),
            };
            var before = messages.Count;

            var reduced = (await reducer.ReduceAsync(messages)).ToList();

            Assert.Equal(before, reduced.Count);
            // 不调 LLM
            Assert.Empty(chat.Calls);
        }

        [Fact]
        public async Task ReduceAsync_消息数刚好keepLastN_不压缩_原样返回()
        {
            // 边界:消息数 == keepLastN(没有 +1) → 也不压缩
            var chat = new FakeChatClient();
            var reducer = new LlmSummaryChatReducer(chat, keepLastN: 6);
            var messages = Enumerable.Range(1, 6).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            var reduced = (await reducer.ReduceAsync(messages)).ToList();

            Assert.Equal(6, reduced.Count);
            Assert.Empty(chat.Calls);
        }

        // —— 2. 消息多 → 调 LLM,返 [Summary] + preserved ——
        [Fact]
        public async Task ReduceAsync_消息足够多_调LLM_返Summary加preserved()
        {
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "这是摘要内容: 用户问了文件操作,已完成 3 个 read"))
            };
            var reducer = new LlmSummaryChatReducer(chat, keepLastN: 3);
            // 10 条消息:压前 7 条,保后 3 条
            var messages = Enumerable.Range(1, 10).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            var reduced = (await reducer.ReduceAsync(messages)).ToList();

            // 验证:1 条 summary + 3 条 preserved = 4 条
            Assert.Equal(4, reduced.Count);
            // 第一条是 [Summary] 开头的 Assistant 消息
            Assert.Equal(ChatRole.Assistant, reduced[0].Role);
            Assert.StartsWith("[Summary]", reduced[0].Text);
            Assert.Contains("这是摘要内容", reduced[0].Text);
            // 后 3 条是 preserved(m8, m9, m10)
            Assert.Equal("m8", reduced[1].Text);
            Assert.Equal("m9", reduced[2].Text);
            Assert.Equal("m10", reduced[3].Text);
            // 调了一次 LLM
            Assert.Single(chat.Calls);
            // LLM 收到的 system message 包含中文 prompt
            var llmMessages = chat.Calls[0].Messages;
            Assert.Equal(ChatRole.System, llmMessages[0].Role);
            Assert.Contains("对话压缩", llmMessages[0].Text);
            // LLM 收到的 user message 包含待压缩的对话内容
            Assert.Equal(ChatRole.User, llmMessages[1].Role);
            Assert.Contains("m1", llmMessages[1].Text);
            Assert.Contains("m7", llmMessages[1].Text);
            // 注意:不包含 preserved 的 m8/m9/m10
            Assert.DoesNotContain("m8", llmMessages[1].Text);
        }

        // —— 3. LLM 抛异常 → 返原 list(不破坏) ——
        [Fact]
        public async Task ReduceAsync_LLM抛异常_返原list不破坏()
        {
            // 让 GetResponseAsync 抛 InvalidOperationException
            var throwingChat = new ThrowingChatClient();
            var reducer = new LlmSummaryChatReducer(throwingChat, keepLastN: 3);
            var messages = Enumerable.Range(1, 8).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();
            var before = messages.Count;

            var reduced = (await reducer.ReduceAsync(messages)).ToList();

            // 返原 list,消息数不变
            Assert.Equal(before, reduced.Count);
            Assert.Equal("m1", reduced[0].Text);
            Assert.Equal("m8", reduced[7].Text);
        }

        // —— 4. 摘要消息以 [Summary] 开头 ——
        [Fact]
        public async Task ReduceAsync_摘要前缀_以Summary开头()
        {
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "X"))
            };
            var reducer = new LlmSummaryChatReducer(chat, keepLastN: 2);
            var messages = Enumerable.Range(1, 5).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            var reduced = (await reducer.ReduceAsync(messages)).ToList();

            // summary 是 reduced[0]
            Assert.StartsWith("[Summary]", reduced[0].Text);
            // 包含实际摘要内容
            Assert.Contains("X", reduced[0].Text);
        }

        // —— 5. 自定义 system prompt ——
        [Fact]
        public async Task ReduceAsync_自定义summaryPrompt_传给LLM()
        {
            var chat = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            };
            var customPrompt = "CUSTOM-PROMPT-XYZ";
            var reducer = new LlmSummaryChatReducer(chat, keepLastN: 2, summaryPrompt: customPrompt);
            var messages = Enumerable.Range(1, 5).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            await reducer.ReduceAsync(messages);

            Assert.Single(chat.Calls);
            Assert.Equal(customPrompt, chat.Calls[0].Messages[0].Text);
        }

        // —— 6. 取消语义:OperationCanceledException 不被吞,继续抛 ——
        [Fact]
        public async Task ReduceAsync_OperationCanceled_继续抛不吞()
        {
            var chat = new CancelingChatClient();
            var reducer = new LlmSummaryChatReducer(chat, keepLastN: 2);
            var messages = Enumerable.Range(1, 5).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => reducer.ReduceAsync(messages, CancellationToken.None));
        }

        // —— 7. keepLastN 边界校验 ——
        [Fact]
        public void 构造_keepLastN负数_抛()
        {
            var chat = new FakeChatClient();
            Assert.Throws<ArgumentOutOfRangeException>(() => new LlmSummaryChatReducer(chat, keepLastN: -1));
        }

        [Fact]
        public void 构造_ChatClient为null_抛()
        {
            Assert.Throws<ArgumentNullException>(() => new LlmSummaryChatReducer(null!, keepLastN: 6));
        }

        // 测试辅助:一个总抛的 IChatClient
        private sealed class ThrowingChatClient : IChatClient
        {
            public ChatClientMetadata Metadata => new(typeof(ThrowingChatClient).FullName!, null, null);
            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                throw new InvalidOperationException("simulated LLM failure");
            }
            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                throw new InvalidOperationException("simulated LLM failure");
            }
            public void Dispose() { }
        }

        // 测试辅助:一个总抛 OperationCanceledException 的 IChatClient
        private sealed class CancelingChatClient : IChatClient
        {
            public ChatClientMetadata Metadata => new(typeof(CancelingChatClient).FullName!, null, null);
            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                throw new OperationCanceledException("simulated cancel");
            }
            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                throw new OperationCanceledException("simulated cancel");
            }
            public void Dispose() { }
        }
    }
}
