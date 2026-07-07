using ClawCode.Agents;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Memory;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;
using ClawCode.TUI;
using ClawCode.TUI.Configuration;
using ClawCode.TUI.Persistence;
using ClawCode.TUI.Rendering;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Tui
{
    /// <summary>
    /// Phase 21:ChatLoop 端到端测试 —— 用 FakeChatClient 跑 RunAsync 完整流程,断言
    ///   1) 渲染层行为(CapturedChunks + RenderCalls)
    ///   2) 事件流顺序(FakeFrameworkTrace.Published)
    ///   3) Agent 副作用(FakeChatClient.Calls,SerializeSessionAsync 行为变化)
    ///   4) 资源释放(DisposeAsync 不抛)
    ///
    /// 跟 ChatLoopCommandTests 的区别:
    ///   - ChatLoopCommandTests 只测 ChatLoop 调用的 agent 方法(直接 ResetSessionAsync / CompactAsync)
    ///     避开 AnsiConsole + ChatDisplay 真实渲染
    ///   - 本文件测 ChatLoop.RunAsync 完整 while 循环:输入 → 分发 → 渲染 → 循环
    ///     借助 Phase 21 把 ChatDisplay 改成非 sealed + virtual,派生 TestChatDisplay 拦截渲染
    ///
    /// 不依赖外部 LLM、磁盘 IO(除 SessionStore 的临时目录)、Spectre.Console 真实 TTY
    /// </summary>
    public class ChatLoopTests
    {
        // 临时目录:每个测试一个,SessionStore 写 ~/.clawcode/sessions/<id>.json
        //   用完不主动删 —— OS 清理 temp,跨平台不会失败
        private static string NewTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "clawcode-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        // 共享构造: FakeChatClient + Fake trace/approval + 真实 AgentFactory
        //   AgentConfig.Workspace 不影响单测(无文件工具注册),Tools 空列表(测试 1/3/4/5)
        //   测试 2 单独用含 ReadFile 工具的 config
        private static (TestChatDisplay display, FakeChatClient chat, FakeFrameworkTrace trace,
                        AgentFactory factory, AgentConfig config, SessionStore sessionStore)
            BuildHarness(FakeChatClient chat, IReadOnlyList<AIFunction>? tools = null)
        {
            var display = new TestChatDisplay();
            var trace = new FakeFrameworkTrace();
            var approval = new FakeApprovalCallback();
            var factory = new AgentFactory(chat, trace, approval);
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "chatloop-test-agent",
                Tools = tools ?? Array.Empty<AIFunction>()
            };
            var sessionStore = new SessionStore(NewTempDir(), maxSaved: 5);
            return (display, chat, trace, factory, config, sessionStore);
        }

        // 跑一轮 ChatLoop.RunAsync + 兜底 DisposeAsync
        //   RunAsync 不会自己 throw /exit 以外的异常(被 catch 吞了 → RenderError)
        //   测试关注"循环退出 + DisposeAsync 干净完成"
        private static async Task RunAndDispose(
            ChatLoop loop, CancellationToken ct = default)
        {
            try
            {
                await loop.RunAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                await loop.DisposeAsync().ConfigureAwait(false);
            }
        }

        // =====================================================================
        // Test 1: 用户提问 → 普通回复
        // =====================================================================
        [Fact]
        public async Task ChatLoop_普通用户对话_正确流式输出()
        {
            // 1) 准备:FakeChatClient 给一条 TextContent 响应
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "你好,世界")
                }
            };
            var (display, _, trace, factory, config, sessionStore) = BuildHarness(chat);

            // 2) ChatLoop 装配
            var loop = new ChatLoop(
                factory, display, new TracePanel(), trace, config,
                new ToolsConfig(), sessionStore, new WelcomeInfo());

            // 3) 喂入 2 条:用户问"你好" → 助手回 → /exit 退出
            display.EnqueueInputs("你好", "/exit");

            await RunAndDispose(loop);

            // 4) 渲染层断言:StreamedChunks 至少有一个 Text chunk 含 "你好"
            Assert.NotEmpty(display.StreamedChunks);
            var allChunks = display.StreamedChunks.SelectMany(s => s).ToList();
            var texts = allChunks.OfType<AgentStreamChunk.Text>().ToList();
            Assert.NotEmpty(texts);
            Assert.Contains("你好,世界", texts[0].Content);
            // 末尾有 TurnComplete
            Assert.IsType<AgentStreamChunk.TurnComplete>(allChunks[^1]);

            // 5) 渲染调用顺序:RenderWelcome → RenderStreamingAsync → RenderGoodbye
            var methodSeq = display.RenderCalls.Select(c => c.Method).ToList();
            Assert.Equal("RenderWelcome", methodSeq[0]);
            Assert.Contains("RenderStreamingAsync", methodSeq);
            Assert.Equal("RenderGoodbye", methodSeq[^1]);

            // 6) Trace 事件:SessionStarted + TextEmitted 各至少 1 条
            //   SessionStarted 来自 ClawCode.SendAsync 首轮(Phase 8)
            //   TextEmitted 来自 ParseThinkSegments 拆出的正文段
            var events = trace.ReadAllPublished();
            Assert.Contains(events, e => e is FrameworkEvent.SessionStarted);
            Assert.Contains(events, e => e is FrameworkEvent.TextEmitted);

            // 7) FakeChatClient 至少被调一次(SendAsync 流式路径)
            Assert.NotEmpty(chat.Calls);
        }

        // =====================================================================
        // Test 2: 工具调用循环
        // =====================================================================
        [Fact]
        public async Task ChatLoop_工具调用_完成两轮()
        {
            // 注册一个真实工具(名为 ReadFile)—— MAF FunctionInvocation middleware 找得到它
            //   → 实际执行 → result "ok" → 自动注入 FunctionResultContent(callId="call-1")
            //   → MAF 重新调 LLM(走 streaming)→ Round 2 拿到 text
            //   这覆盖了 ClawCode.SendAsync 里 FunctionCallContent → ToolCall chunk、
            //   FunctionResultContent → ToolResult chunk(callMeta 配对)的完整路径
            AIFunction readFileTool = AIFunctionFactory.Create(
                (string path) => $"<<contents of {path}>>",
                "ReadFile",
                "Read a file's contents (test fake)");

            var chat = new FakeChatClient
            {
                // Round 1 streaming: LLM 决定调 ReadFile
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent(
                                "call-1",
                                "ReadFile",
                                new Dictionary<string, object?> { ["path"] = "/tmp/ROADMAP.md" })
                        })
                    },
                    // Round 2 streaming: MAF middleware 把 FunctionResultContent 塞回去后重调 LLM
                    //   收到 tool result 后 LLM 回正文
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "已读取文件内容")
                    }
                })
            };

            var (display, _, trace, factory, config, sessionStore) = BuildHarness(chat,
                tools: new[] { readFileTool });

            var loop = new ChatLoop(
                factory, display, new TracePanel(), trace, config,
                new ToolsConfig(), sessionStore, new WelcomeInfo());

            display.EnqueueInputs("帮我读 ROADMAP.md", "/exit");

            await RunAndDispose(loop);

            // 1) 流式 chunks:ToolCall(ReadFile) → ToolResult(ReadFile) → Text("已读取文件内容")
            var allChunks = display.StreamedChunks.SelectMany(s => s).ToList();
            var toolCalls = allChunks.OfType<AgentStreamChunk.ToolCall>().ToList();
            var toolResults = allChunks.OfType<AgentStreamChunk.ToolResult>().ToList();
            var texts = allChunks.OfType<AgentStreamChunk.Text>().ToList();

            Assert.NotEmpty(toolCalls);
            Assert.Equal("ReadFile", toolCalls[0].ToolName);
            Assert.Contains("/tmp/ROADMAP.md", toolCalls[0].ArgumentsJson);

            // 真实工具被调用 → ToolResult 配对(callMeta callId="call-1" 命中)
            //   IsSuccess 看 fr.Exception 状态:有真实工具 + 成功调用 → 通常 IsSuccess=true
            Assert.NotEmpty(toolResults);
            Assert.Equal("ReadFile", toolResults[0].ToolName);
            Assert.Contains("ROADMAP", toolResults[0].ResultText);   // 真实结果里含 "ROADMAP"

            // 第二轮文本
            Assert.NotEmpty(texts);
            Assert.Contains("已读取文件内容", texts[0].Content);

            // 2) Trace 事件:ToolInvoking + ToolCompleted 都发了,顺序对(Invoking 早于 Completed)
            var events = trace.ReadAllPublished();
            var invokingIdx = events.FindIndex(e => e is FrameworkEvent.ToolInvoking ti && ti.ToolName == "ReadFile");
            var completedIdx = events.FindIndex(e => e is FrameworkEvent.ToolCompleted tc && tc.ToolName == "ReadFile");
            Assert.True(invokingIdx >= 0, "期望 ToolInvoking 事件被 publish");
            Assert.True(completedIdx >= 0, "期望 ToolCompleted 事件被 publish");
            Assert.True(invokingIdx < completedIdx,
                $"ToolInvoking 应早于 ToolCompleted(实际 invoking={invokingIdx} completed={completedIdx})");

            // 3) DecisionRecorded 也应有 tool.invoke + tool.completed 两条
            var decisions = events.OfType<FrameworkEvent.DecisionRecorded>().ToList();
            Assert.Contains(decisions, d => d.Decision == "tool.invoke" && d.Outcome == "called");
            Assert.Contains(decisions, d => d.Decision == "tool.completed" && d.Outcome == "success");

            // 4) FakeChatClient 至少 2 次调用:Round 1 streaming + Round 2 streaming(tool 后 retry)
            Assert.True(chat.Calls.Count >= 2,
                $"期望至少 2 次调用(原始 + retry),实际 {chat.Calls.Count}");
        }

        // =====================================================================
        // Test 3: /reset 命令
        // =====================================================================
        [Fact]
        public async Task ChatLoop_Reset命令_清空会话()
        {
            // 三轮:① 用户问"记一下我的名字叫小张" + 助手回应 ② /reset ③ 用户问"你还记得我名字吗" → 应是全新 session
            var chat = new FakeChatClient
            {
                // Round 1 streaming 响应
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "好的记住了")
                },
                NonStreamingResponses = new Queue<ChatResponse>(new[]
                {
                    // Round 2 streaming 响应(/reset 后新 session,新第一轮)
                    new ChatResponse(new ChatMessage(ChatRole.Assistant, "刚启动,不记得"))
                })
            };
            var (display, _, _, factory, config, sessionStore) = BuildHarness(chat);

            var loop = new ChatLoop(
                factory, display, new TracePanel(), new FakeFrameworkTrace(), config,
                new ToolsConfig(), sessionStore, new WelcomeInfo());

            display.EnqueueInputs(
                "我的名字叫小张",   // round 1: 写进 session
                "/new",              // /new == /reset:释放 agent + 重建,_session=null
                "你还记得我名字吗",  // round 2: 全新 session,看不到 round 1
                "/exit");

            await RunAndDispose(loop);

            // 断言 1:FakeChatClient 被调了 2 次(round 1 streaming + round 2 streaming)
            Assert.Equal(2, chat.Calls.Count);

            // 断言 2:第二次调用的 messages 不应含"小张"(/new 后 _session 重建,round 1 的 user message 消失)
            //   Calls[0].Messages 是 round 1 LLM 看到的历史(只有 user 一条)
            //   Calls[1].Messages 是 round 2 LLM 看到的历史(只有 user 一条,无 round 1 user)
            var round2Messages = chat.Calls[1].Messages;
            var round2UserTexts = round2Messages
                .Where(m => m.Role == ChatRole.User)
                .Select(m => m.Text ?? string.Empty)
                .ToList();
            Assert.DoesNotContain(round2UserTexts, t => t.Contains("小张"));
            Assert.Contains(round2UserTexts, t => t.Contains("你还记得"));

            // 断言 3:RenderSystemInfo 被调用过 —— /new 命令走 _display.RenderSystemInfo 输出 "已开新会话"
            Assert.Contains(display.RenderCalls, c => c.Method == "RenderSystemInfo");
        }

        // =====================================================================
        // Test 4: /compact 命令
        // =====================================================================
        [Fact]
        public async Task ChatLoop_Compact命令_触发压缩并报告结果()
        {
            // 1) SummarizationMode.Off —— ChatLoop 调 agent.CompactAsync
            //   reducer==null → 返 (n, n, "off") → ChatLoop 打 "[[压缩已禁用...]]"
            //   我们用 Off 是因为 FakeChatClient 没配 LLM 摘要(若 Llm 模式会再调一次 LLM,
            //   没排好的话会卡住 round 1 的 GetResponseAsync 返 null)
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var (display, _, trace, factory, config, sessionStore) = BuildHarness(chat);

            // 注入 Trace 进 harness(我们 BuildHarness 返回的 trace 字段)
            // 重新构造 loop 时直接传 trace 即可

            var loop = new ChatLoop(
                factory, display, new TracePanel(), trace, config,
                new ToolsConfig(), sessionStore, new WelcomeInfo(),
                memory: null, checkpointStore: null,
                summarization: SummarizationMode.Off);

            // 2) 喂 3 条:① 触发 session 创建 ② /compact ③ /exit
            display.EnqueueInputs("hello", "/compact", "/exit");

            // 3) 抓 stdout:HandleCompactAsync 走 AnsiConsole.MarkupLine 直接打印(不走 _display)
            //   /compact 的语义是 ChatLoop 直接打一行文本,不是 render 方法 —— 必须 redirect Console.Out
            var origOut = Console.Out;
            var sb = new System.Text.StringBuilder();
            using var sw = new StringWriter(sb);
            Console.SetOut(sw);
            try
            {
                await RunAndDispose(loop);
            }
            finally
            {
                Console.SetOut(origOut);
            }
            var capturedOut = sb.ToString();

            // 4) 断言:SessionStarted 发了 + /compact 打了 "off" 提示
            //   Off 模式: "[[压缩已禁用(summarization=off)—— 编辑 appsettings.json 改 summarization 字段启用]]"
            var events = trace.ReadAllPublished();
            Assert.Contains(events, e => e is FrameworkEvent.SessionStarted);

            // ChatLoop 直接 AnsiConsole 输出,转义后含 "压缩已禁用" / "summarization=off"
            //   (Markup.Escape 把 [.../] 当字面量输出)
            Assert.Contains("压缩已禁用", capturedOut);
            Assert.Contains("summarization=off", capturedOut);

            // 5) SendAsync 一次 → 至少 1 个 chat.Calls
            Assert.NotEmpty(chat.Calls);

            // 6) 完整退出:RenderGoodbye 出现
            Assert.Contains(display.RenderCalls, c => c.Method == "RenderGoodbye");
        }

        // =====================================================================
        // Test 5: /exit 命令
        // =====================================================================
        [Fact]
        public async Task ChatLoop_Exit命令_优雅退出()
        {
            var chat = new FakeChatClient();
            var (display, _, _, factory, config, sessionStore) = BuildHarness(chat);

            var loop = new ChatLoop(
                factory, display, new TracePanel(), new FakeFrameworkTrace(), config,
                new ToolsConfig(), sessionStore, new WelcomeInfo());

            // 只喂 /exit —— ChatLoop.RunAsync 第一轮就退出
            display.EnqueueInputs("/exit");

            // RunAsync 应在合理时间内返回(< 10s 兜底防 hang)
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await RunAndDispose(loop, cts.Token);

            // 1) 关键断言:RunAsync 正常返回 + 退出前打了 goodbye
            Assert.Contains(display.RenderCalls, c => c.Method == "RenderGoodbye");
            // Welcome 也打了
            Assert.Contains(display.RenderCalls, c => c.Method == "RenderWelcome");

            // 2) 队列里 /exit 那条已被消费
            Assert.Empty(display.Inputs);

            // 3) 没有任何 SendAsync 触发(只输入了 /exit)→ FakeChatClient 0 调用
            Assert.Empty(chat.Calls);

            // 4) 二次 DisposeAsync 应是 no-op(不抛)—— 验证 _disposed 守卫
            await loop.DisposeAsync();
        }
    }
}
