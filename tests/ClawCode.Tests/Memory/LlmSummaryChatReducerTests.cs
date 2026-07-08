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
    /// <see cref="LlmSummaryChatReducer"/> 的契约测试。
    ///
    /// Phase 23 重写触发逻辑后,测试覆盖:
    ///   1) 消息数 &lt;= keepLastN + 1 -> 不压缩(走消息数兜底)
    ///   2) 消息数足够多 + maxTokens=null -> 调 LLM 返 [Summary] + preserved
    ///   3) LLM 抛异常 -> 返原 list(不破坏流程)
    ///   4) 摘要消息以 [Summary] 前缀开头
    ///   5) 自定义 summaryPrompt 透传
    ///   6) 取消语义不吞
    ///   7) 构造参数边界校验
    ///   8) maxTokens 非空 + LastTotalTokens 未超 -> 不压缩
    ///   9) maxTokens 非空 + LastTotalTokens 超 -> 调 LLM
    ///  10) maxTokens=null(默认)-> 走原 keepLastN 逻辑
    ///  11) maxTokens 非空 + 还没 Usage 数据(首次请求)-> 退化到 keepLastN+1 判断
    ///  12) BuildSummaryRequest 包含 FunctionCallContent 渲染
    ///  13) BuildSummaryRequest 包含 FunctionResultContent,超 1500 字符截断
    /// </summary>
    public class LlmSummaryChatReducerTests
    {
        // 构造一个 reducer + capturer + fake 的标准组合,方便各测试复用
        private static (LlmSummaryChatReducer reducer, UsageCapturingChatClient capturer, FakeChatClient fake) CreateReducer(
            int keepLastN = 6, int? maxTokens = null, string? summaryPrompt = null)
        {
            var fake = new FakeChatClient();
            var capturer = new UsageCapturingChatClient(fake);
            var reducer = new LlmSummaryChatReducer(capturer, capturer, keepLastN, summaryPrompt, maxTokens);
            return (reducer, capturer, fake);
        }

        // -- 1. 消息少 -> 不压缩 --
        [Fact]
        public async Task ReduceAsync_消息数小于等于keepLastN加1_不压缩_原样返回()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 6);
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
            Assert.Empty(fake.Calls);
        }

        [Fact]
        public async Task ReduceAsync_消息数刚好keepLastN_不压缩_原样返回()
        {
            // 边界:消息数 == keepLastN(没有 +1) -> 也不压缩
            var (reducer, _, fake) = CreateReducer(keepLastN: 6);
            var messages = Enumerable.Range(1, 6).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            var reduced = (await reducer.ReduceAsync(messages)).ToList();

            Assert.Equal(6, reduced.Count);
            Assert.Empty(fake.Calls);
        }

        // -- 2. 消息多 -> 调 LLM,返 [Summary] + preserved --
        [Fact]
        public async Task ReduceAsync_消息足够多_调LLM_返Summary加preserved()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 3);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "这是摘要内容: 用户问了文件操作,已完成 3 个 read"));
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
            Assert.Single(fake.Calls);
            // LLM 收到的 system message 包含中文 prompt
            var llmMessages = fake.Calls[0].Messages;
            Assert.Equal(ChatRole.System, llmMessages[0].Role);
            Assert.Contains("对话压缩", llmMessages[0].Text);
            // LLM 收到的 user message 包含待压缩的对话内容
            Assert.Equal(ChatRole.User, llmMessages[1].Role);
            Assert.Contains("m1", llmMessages[1].Text);
            Assert.Contains("m7", llmMessages[1].Text);
            // 注意:不包含 preserved 的 m8/m9/m10
            Assert.DoesNotContain("m8", llmMessages[1].Text);
        }

        // -- 3. LLM 抛异常 -> 返原 list(不破坏) --
        [Fact]
        public async Task ReduceAsync_LLM抛异常_返原list不破坏()
        {
            // 让 GetResponseAsync 抛 InvalidOperationException
            var throwingChat = new ThrowingChatClient();
            var capturer = new UsageCapturingChatClient(throwingChat);
            var reducer = new LlmSummaryChatReducer(capturer, capturer, keepLastN: 3);
            var messages = Enumerable.Range(1, 8).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();
            var before = messages.Count;

            var reduced = (await reducer.ReduceAsync(messages)).ToList();

            // 返原 list,消息数不变
            Assert.Equal(before, reduced.Count);
            Assert.Equal("m1", reduced[0].Text);
            Assert.Equal("m8", reduced[7].Text);
        }

        // -- 4. 摘要消息以 [Summary] 开头 --
        [Fact]
        public async Task ReduceAsync_摘要前缀_以Summary开头()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 2);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "X"));
            var messages = Enumerable.Range(1, 5).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            var reduced = (await reducer.ReduceAsync(messages)).ToList();

            // summary 是 reduced[0]
            Assert.StartsWith("[Summary]", reduced[0].Text);
            // 包含实际摘要内容
            Assert.Contains("X", reduced[0].Text);
        }

        // -- 5. 自定义 system prompt --
        [Fact]
        public async Task ReduceAsync_自定义summaryPrompt_传给LLM()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 2, summaryPrompt: "CUSTOM-PROMPT-XYZ");
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
            var messages = Enumerable.Range(1, 5).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            await reducer.ReduceAsync(messages);

            Assert.Single(fake.Calls);
            Assert.Equal("CUSTOM-PROMPT-XYZ", fake.Calls[0].Messages[0].Text);
        }

        // -- 6. 取消语义:OperationCanceledException 不被吞,继续抛 --
        [Fact]
        public async Task ReduceAsync_OperationCanceled_继续抛不吞()
        {
            var chat = new CancelingChatClient();
            var capturer = new UsageCapturingChatClient(chat);
            var reducer = new LlmSummaryChatReducer(capturer, capturer, keepLastN: 2);
            var messages = Enumerable.Range(1, 5).Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToList();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => reducer.ReduceAsync(messages, CancellationToken.None));
        }

        // -- 7. keepLastN 边界校验 --
        [Fact]
        public void 构造_keepLastN负数_抛()
        {
            var ( _, _, fake) = CreateReducer();
            var capturer = new UsageCapturingChatClient(fake);
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new LlmSummaryChatReducer(capturer, capturer, keepLastN: -1));
        }

        [Fact]
        public void 构造_ChatClient为null_抛()
        {
            var ( _, capturer, _) = CreateReducer();
            Assert.Throws<ArgumentNullException>(() =>
                new LlmSummaryChatReducer(null!, capturer, keepLastN: 6));
        }

        [Fact]
        public void 构造_UsageSource为null_抛()
        {
            var ( _, _, fake) = CreateReducer();
            Assert.Throws<ArgumentNullException>(() =>
                new LlmSummaryChatReducer(fake, null!, keepLastN: 6));
        }

        // -- 8. maxTokens 非空 + LastTotalTokens 未超阈值:不压缩,不调 LLM --
        [Fact]
        public async Task ReduceAsync_MaxTokens非空_TotalTokens未超_不压缩_原样返回()
        {
            var (reducer, capturer, fake) = CreateReducer(keepLastN: 2, maxTokens: 100000);
            // 模拟上次 LLM 响应 TotalTokenCount=5000,远低于阈值
            capturer.TestSetLastTotalTokens(5000);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary"));

            var messages = new List<ChatMessage>
            {
                new(ChatRole.User, "短消息 1"),
                new(ChatRole.Assistant, "短回复 1"),
                new(ChatRole.User, "短消息 2"),
            };

            var result = await reducer.ReduceAsync(messages, CancellationToken.None);

            Assert.Same(messages, result);  // 返原 list 引用
            Assert.Empty(fake.Calls);  // 没调 LLM
        }

        // -- 9. maxTokens 非空 + LastTotalTokens 超阈值:调 LLM,返回 [Summary] + preserved --
        [Fact]
        public async Task ReduceAsync_MaxTokens非空_TotalTokens超_调LLM_返Summary加Preserved()
        {
            var (reducer, capturer, fake) = CreateReducer(keepLastN: 2, maxTokens: 10000);
            // 模拟上次 LLM 响应 TotalTokenCount=35000,超阈值,触发压缩
            capturer.TestSetLastTotalTokens(35000);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "压缩摘要内容"));

            var messages = new List<ChatMessage>
            {
                new(ChatRole.User, "用户消息 1"),
                new(ChatRole.Assistant, "助手回复 1"),
                new(ChatRole.User, "最新用户消息"),
                new(ChatRole.Assistant, "最新助手回复"),
            };

            var result = await reducer.ReduceAsync(messages, CancellationToken.None);
            var resultList = result.ToList();

            Assert.Single(fake.Calls);  // 调了一次 LLM
            Assert.Equal("[Summary]\n压缩摘要内容", resultList[0].Text);
            // 最后 2 条(keepLastN=2)保留
            Assert.Contains(resultList, m => m.Text == "最新用户消息");
            Assert.Contains(resultList, m => m.Text == "最新助手回复");
        }

        // -- 10. maxTokens=null(默认):走原 keepLastN 逻辑,消息数不够不压缩 --
        [Fact]
        public async Task ReduceAsync_MaxTokens空_走KeepLastN逻辑_消息数不够不压缩()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 6);  // 不传 maxTokens

            var messages = new List<ChatMessage>
            {
                new(ChatRole.User, "消息 1"),
                new(ChatRole.Assistant, "回复 1"),
            };

            var result = await reducer.ReduceAsync(messages, CancellationToken.None);

            Assert.Same(messages, result);
            Assert.Empty(fake.Calls);
        }

        // -- 11. maxTokens 非空 + 还没 Usage 数据(首次请求 / 刚 /new):退化到 keepLastN+1 判断 --
        //   关键场景:/resume 加载大 history 时, capturer 还没捕获任何 usage,
        //   不能"没 usage 就跳过" -- 否则下一轮 context_length_exceeded,Usage 没返,死锁
        [Fact]
        public async Task ReduceAsync_MaxTokens非空_无Usage_退化到消息数判断()
        {
            var (reducer, capturer, fake) = CreateReducer(keepLastN: 2, maxTokens: 10000);
            // 不调 TestSetLastTotalTokens -> LastTotalTokens 是 null
            Assert.Null(capturer.LastTotalTokens);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary"));

            // 消息少(<= keepLastN+1=3) -> 不压缩
            var fewMessages = new List<ChatMessage>
            {
                new(ChatRole.User, "m1"),
                new(ChatRole.Assistant, "r1"),
            };
            var result = await reducer.ReduceAsync(fewMessages, CancellationToken.None);
            Assert.Same(fewMessages, result);
            Assert.Empty(fake.Calls);

            // 消息多(> keepLastN+1=3) -> 触发压缩(退化到消息数判断)
            var manyMessages = Enumerable.Range(1, 10)
                .Select(i => new ChatMessage(ChatRole.User, $"m{i}"))
                .ToList();
            var reduced = (await reducer.ReduceAsync(manyMessages, CancellationToken.None)).ToList();
            Assert.Single(fake.Calls);
            Assert.Equal(3, reduced.Count);  // 1 summary + 2 preserved
        }

        // -- 12. BuildSummaryRequest 包含 FunctionCallContent 渲染 --
        //   关键:之前只读 m.Text,工具调用 JSON 全丢;现在 BuildSummaryRequest 遍历 Contents
        //   把 FunctionCallContent 渲染成"[role/调用工具]: name(args)"
        [Fact]
        public async Task ReduceAsync_BuildSummaryRequest包含工具调用渲染()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 1);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary"));

            // 构造带 FunctionCallContent 的 assistant 消息
            var assistantMsg = new ChatMessage(ChatRole.Assistant, "");
            assistantMsg.Contents.Add(new FunctionCallContent(
                callId: "call-1",
                name: "read_file",
                arguments: new Dictionary<string, object?> { ["path"] = "foo.cs" }));

            var messages = new List<ChatMessage>
            {
                new(ChatRole.User, "读这个文件"),
                assistantMsg,
                new(ChatRole.Assistant, "已读取"),
                new(ChatRole.User, "继续"),  // 这条保留(keepLastN=1)
            };

            await reducer.ReduceAsync(messages, CancellationToken.None);

            // LLM 收到的 user 消息(摘要请求)应该包含工具调用渲染
            Assert.Single(fake.Calls);
            var summaryRequest = fake.Calls[0].Messages[1].Text;
            Assert.Contains("read_file", summaryRequest);  // 工具名
            Assert.Contains("foo.cs", summaryRequest);    // 参数值
            Assert.Contains("调用工具", summaryRequest);  // 渲染标记
        }

        // -- 13. BuildSummaryRequest 包含 FunctionResultContent,超 1500 字符截断 --
        //   关键:read_file 可能返回 5KB 代码,全喂摘要 LLM 撑爆它自己 context
        //   截到 1500 字符 + "...(截断)" 标记
        [Fact]
        public async Task ReduceAsync_BuildSummaryRequest工具结果超1500字符截断()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 1);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary"));

            // 构造带超长 FunctionResultContent 的 tool 消息
            var longResult = new string('x', 5000);  // 5000 字符,远超 1500
            var toolMsg = new ChatMessage(ChatRole.Tool, "");
            toolMsg.Contents.Add(new FunctionResultContent("call-1", longResult));

            var messages = new List<ChatMessage>
            {
                new(ChatRole.User, "读这个文件"),
                toolMsg,
                new(ChatRole.Assistant, "已读取"),
                new(ChatRole.User, "继续"),  // 这条保留(keepLastN=1)
            };

            await reducer.ReduceAsync(messages, CancellationToken.None);

            Assert.Single(fake.Calls);
            var summaryRequest = fake.Calls[0].Messages[1].Text;
            // 应该包含 "工具返回" 渲染标记
            Assert.Contains("工具返回", summaryRequest);
            // 不应该包含完整的 5000 字符 -- 截断后只有 1500 + 标记
            Assert.DoesNotContain(new string('x', 2000), summaryRequest);
            // 应该有截断标记
            Assert.Contains("...(截断)", summaryRequest);
        }

        // -- 14. 边界保护:朴素 split 把 FunctionCallContent / FunctionResultContent 切成两半时,
        //   必须把对应的 tool result 消息一起并进 toSummarize,不能留在 preserved 变孤儿 --
        //   场景:list = [..., assistant(fc=X), tool(fr=X), user, assistant]
        //     朴素 splitIdx 落在 assistant(fc=X) 后、tool(fr=X) 前 ->
        //     preserved 起点是 tool(fr=X),前面没有 matching 的 tool_call ->
        //     下次 SendAsync 发给 OpenAI -> HTTP 400 "tool result's tool id not found"
        //   修复后:splitIdx 向前推进,tool(fr=X) 并进 toSummarize,preserved 起点变成 user
        [Fact]
        public async Task ReduceAsync_SplitPoint落在ToolCall和ToolResult之间_把ToolResult并进ToSummarize()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 3);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "压缩摘要"));

            // 构造 assistant(fc=X) + tool(fr=X) 这对消息
            var assistantWithFc = new ChatMessage(ChatRole.Assistant, "");
            assistantWithFc.Contents.Add(new FunctionCallContent(
                callId: "call-XYZ",
                name: "read_file",
                arguments: new Dictionary<string, object?> { ["path"] = "foo.cs" }));

            var toolResultMsg = new ChatMessage(ChatRole.Tool, "");
            toolResultMsg.Contents.Add(new FunctionResultContent("call-XYZ", "file content here"));

            // 9 条消息:朴素 splitIdx = 9 - 3 = 6,正好落在 assistant(fc=X) 后、tool(fr=X) 前
            //   list[5] = assistant(fc=X),list[6] = tool(fr=X),list[7] = user,list[8] = assistant
            var messages = new List<ChatMessage>
            {
                new(ChatRole.User, "user1"),
                new(ChatRole.Assistant, "asst1"),
                new(ChatRole.User, "user2"),
                new(ChatRole.Assistant, "asst2"),
                new(ChatRole.User, "user3"),
                assistantWithFc,        // index 5
                toolResultMsg,         // index 6
                new(ChatRole.User, "user4"),
                new(ChatRole.Assistant, "asst4"),
            };

            var reduced = (await reducer.ReduceAsync(messages, CancellationToken.None)).ToList();

            // 调了 LLM
            Assert.Single(fake.Calls);
            // preserved 应该是最后 3 条(user4, asst4 + 1 条因为 splitIdx 推进)
            //   朴素 splitIdx=6 -> 推进到 7(tool(fr) 并进 toSummarize)
            //   preserved = [user4, asst4] -> 只有 2 条(因为 tool(fr) 被并进 toSummarize 了)
            //   加 [Summary] = 3 条
            Assert.Equal(3, reduced.Count);
            Assert.StartsWith("[Summary]", reduced[0].Text);
            // preserved 里不能有 tool(fr=X) -- 那是孤儿
            Assert.DoesNotContain(reduced, m => m.Role == ChatRole.Tool);
            // preserved 的第一条(user4)和第二条(asst4)验证
            Assert.Equal("user4", reduced[1].Text);
            Assert.Equal("asst4", reduced[2].Text);

            // LLM 收到的摘要请求应该包含 tool result(因为 tool(fr) 并进了 toSummarize)
            var summaryRequest = fake.Calls[0].Messages[1].Text;
            Assert.Contains("工具返回", summaryRequest);
            Assert.Contains("file content here", summaryRequest);
        }

        // -- 15. 边界保护:多个连续 tool result 都要一起并进 toSummarize --
        //   场景:assistant 一次调 3 个工具 -> 后面 3 条 tool result 消息
        //     朴素 splitIdx 落在 tool1 前 -> tool2 和 tool3 是孤儿(matching fc 在 toSummarize)
        //   修复后:splitIdx 连续推进,tool2 和 tool3 都并进 toSummarize
        [Fact]
        public async Task ReduceAsync_SplitPoint在多ToolCall前_把所有ToolResult并进ToSummarize()
        {
            var (reducer, _, fake) = CreateReducer(keepLastN: 4);
            fake.NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary"));

            var assistantWithMultiFc = new ChatMessage(ChatRole.Assistant, "");
            assistantWithMultiFc.Contents.Add(new FunctionCallContent(
                callId: "c1", name: "read_file",
                arguments: new Dictionary<string, object?> { ["path"] = "a.cs" }));
            assistantWithMultiFc.Contents.Add(new FunctionCallContent(
                callId: "c2", name: "read_file",
                arguments: new Dictionary<string, object?> { ["path"] = "b.cs" }));
            assistantWithMultiFc.Contents.Add(new FunctionCallContent(
                callId: "c3", name: "read_file",
                arguments: new Dictionary<string, object?> { ["path"] = "c.cs" }));

            var tool1 = new ChatMessage(ChatRole.Tool, "");
            tool1.Contents.Add(new FunctionResultContent("c1", "content-a"));
            var tool2 = new ChatMessage(ChatRole.Tool, "");
            tool2.Contents.Add(new FunctionResultContent("c2", "content-b"));
            var tool3 = new ChatMessage(ChatRole.Tool, "");
            tool3.Contents.Add(new FunctionResultContent("c3", "content-c"));

            // 10 条消息,keepLastN=4 -> 朴素 splitIdx = 10 - 4 = 6
            //   list[5] = tool1(已在 toSummarize),list[6] = tool2(孤儿),
            //   list[7] = tool3(孤儿),list[8,9] = u-last/a-last
            var messages = new List<ChatMessage>
            {
                new(ChatRole.User, "u1"),
                new(ChatRole.Assistant, "a1"),
                new(ChatRole.User, "u2"),
                new(ChatRole.Assistant, "a2"),
                assistantWithMultiFc,  // index 4
                tool1,                 // index 5(朴素 splitIdx=6,这条在 toSummarize)
                tool2,                 // index 6(孤儿 -> 推进)
                tool3,                 // index 7(孤儿 -> 推进)
                new(ChatRole.User, "u-last"),    // index 8(无 matching fr -> break)
                new(ChatRole.Assistant, "a-last"), // index 9
            };

            var reduced = (await reducer.ReduceAsync(messages, CancellationToken.None)).ToList();

            Assert.Single(fake.Calls);
            // 最终 splitIdx=8 -> toSummarize 8 条,preserved 2 条,加 [Summary] 共 3 条
            Assert.Equal(3, reduced.Count);
            Assert.StartsWith("[Summary]", reduced[0].Text);
            Assert.Equal("u-last", reduced[1].Text);
            Assert.Equal("a-last", reduced[2].Text);
            // preserved 里不能有 tool 消息
            Assert.DoesNotContain(reduced, m => m.Role == ChatRole.Tool);
            // LLM 收到的摘要请求应该包含 3 个 tool result(全并进 toSummarize 了)
            var summaryRequest = fake.Calls[0].Messages[1].Text;
            Assert.Contains("content-a", summaryRequest);
            Assert.Contains("content-b", summaryRequest);
            Assert.Contains("content-c", summaryRequest);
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
