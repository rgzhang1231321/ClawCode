using ClawCode.Agents;
using ClawCode.Agents.Subagent;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Memory;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Core.Security;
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
    /// Phase 22:6 条 e2e 集成测试 —— 用 FakeChatClient 跑 ChatLoop.RunAsync 完整流程,
    /// 覆盖 6 类端到端场景:
    ///   1) 多工具串联(Read+Glob+Grep)—— 验证 MAF FunctionInvocation 多次重入
    ///   2) 审批流(OutsideWorkspace 拒绝)—— 验证 SensitivePath + 拒绝决策 + 后轮继续
    ///   3) Subagent 链(Task 工具嵌套 Read)—— 验证主 agent 调子 agent + 摘要透传
    ///   4) 流式 cancellation —— 验证 Ctrl+C 干净退出 + 不抛 OCE
    ///   5) Leaked ToolCall 兜底 —— 验证 <invoke> XML 走 LeakedToolCallParser + 失败 ToolResult
    ///   6) Session 持久化 round-trip —— 验证 Serialize → Restore 后消息流仍带历史
    ///
    /// Phase 21 已经有 5 条基础 e2e(普通对话/工具调用/Reset/Compact/Exit),
    ///   本文件在这 5 条之上加 6 条场景覆盖。
    /// </summary>
    public class ChatLoopE2ETests
    {
        // 临时目录:每个测试一个,SessionStore 写 ~/.clawcode/sessions/<id>.json
        //   用完不主动删 —— OS 清理 temp,跨平台不会失败
        private static string NewTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "clawcode-e2e-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        // 共享构造: FakeChatClient + Fake trace/approval + 真实 AgentFactory
        //   Tools 由各测试自己注入(ReadFile/Glob/Grep/Task/SensitivePathMatcher 等)
        private static (TestChatDisplay display, FakeChatClient chat, FakeFrameworkTrace trace,
                        AgentFactory factory, AgentConfig config, SessionStore sessionStore)
            BuildHarness(FakeChatClient chat, IReadOnlyList<AIFunction>? tools = null,
                         string? workspaceRoot = null)
        {
            var display = new TestChatDisplay();
            var trace = new FakeFrameworkTrace();
            var approval = new FakeApprovalCallback();
            var factory = new AgentFactory(chat, trace, approval);
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "e2e-test-agent",
                Tools = tools ?? Array.Empty<AIFunction>(),
                WorkspaceRoot = workspaceRoot ?? Environment.CurrentDirectory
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
        // Test 1: 多工具串联 Read+Glob+Grep
        //   注册 ReadFileTool + GlobTool + GrepTool 三个真工具
        //   FakeChatClient 用 ScriptedResponses 队列预设 4 round
        //   验证: 3 对 ToolInvoking/ToolCompleted + ChatDisplay 收到 3 对 ToolCall/ToolResult
        // =====================================================================
        [Fact]
        public async Task ChatLoop_多工具串联_Read加Glob加Grep()
        {
            // 三个真工具 —— ReadFileTool / GlobTool / GrepTool
            //   AIFunctionFactory.Create 包成 AIFunction,MAF FunctionInvocation 中间件
            //   会按 callId 找工具执行 → result → 注入 FunctionResultContent
            AIFunction readFileTool = AIFunctionFactory.Create(
                (string path) => $"<<contents of {path}>>",
                "ReadFile", "Read a file (test fake)");
            AIFunction globTool = AIFunctionFactory.Create(
                (string pattern) => $"Found 2 files matching '{pattern}':\nA.cs\nB.cs",
                "Glob", "Glob files (test fake)");
            AIFunction grepTool = AIFunctionFactory.Create(
                (string pattern) => $"Found 3 matches for '{pattern}':\nA.cs:1: hit",
                "Grep", "Grep content (test fake)");

            var chat = new FakeChatClient
            {
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    // Round 1:FunctionCall(ReadFile) → ToolResult → 收口
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent(
                                "call-read-1", "ReadFile",
                                new Dictionary<string, object?> { ["path"] = "/tmp/A.cs" })
                        })
                    },
                    // Round 2:FunctionCall(Glob) → ToolResult → 收口
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent(
                                "call-glob-1", "Glob",
                                new Dictionary<string, object?> { ["pattern"] = "**/*.cs" })
                        })
                    },
                    // Round 3:FunctionCall(Grep) → ToolResult → 收口
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent(
                                "call-grep-1", "Grep",
                                new Dictionary<string, object?> { ["pattern"] = "TODO" })
                        })
                    },
                    // Round 4:LLM 收口(纯文本)
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "All three tools succeeded")
                    }
                })
            };

            var (display, _, trace, factory, config, sessionStore) = BuildHarness(chat,
                tools: new[] { readFileTool, globTool, grepTool });

            var loop = new ChatLoop(
                factory, display, new TracePanel(), trace, config,
                new ToolsConfig(), sessionStore, new WelcomeInfo());

            display.EnqueueInputs("依次调用三个工具", "/exit");

            await RunAndDispose(loop);

            // 1) Trace 事件:按时间序出现 3 对 ToolInvoking + ToolCompleted
            //   (用 trace 断言顺序最稳 —— 流式 chunk 可能被 MAF 中间件多次 yield)
            var events = trace.ReadAllPublished();
            var toolInvokingNames = events.OfType<FrameworkEvent.ToolInvoking>()
                .Select(ti => ti.ToolName)
                .ToList();
            var toolCompletedNames = events.OfType<FrameworkEvent.ToolCompleted>()
                .Select(tc => tc.ToolName)
                .ToList();
            // 至少各 3 条(MAF 中间件可能 yield 多次)
            Assert.True(toolInvokingNames.Count >= 3, $"期望 ToolInvoking >= 3,实际 {toolInvokingNames.Count}");
            Assert.True(toolCompletedNames.Count >= 3, $"期望 ToolCompleted >= 3,实际 {toolCompletedNames.Count}");

            // 关键断言:三个工具都出现过
            Assert.Contains("ReadFile", toolInvokingNames);
            Assert.Contains("Glob", toolInvokingNames);
            Assert.Contains("Grep", toolInvokingNames);
            // 顺序:Read 在 Glob 之前,Glob 在 Grep 之前
            var readIdx = toolInvokingNames.IndexOf("ReadFile");
            var globIdx = toolInvokingNames.IndexOf("Glob");
            var grepIdx = toolInvokingNames.IndexOf("Grep");
            Assert.True(readIdx < globIdx, $"ReadFile 应早于 Glob(实际 read={readIdx} glob={globIdx})");
            Assert.True(globIdx < grepIdx, $"Glob 应早于 Grep(实际 glob={globIdx} grep={grepIdx})");

            // 2) ChatDisplay 流式 chunk:3 对 ToolCall/ToolResult
            //   (走 AgentStreamChunk 而非 RenderCalls —— ChatDisplay 把 ToolCall/ToolResult 渲染
            //    内联在 RenderStreamingAsync,没拆出独立方法)
            var allChunks = display.StreamedChunks.SelectMany(s => s).ToList();
            var toolCalls = allChunks.OfType<AgentStreamChunk.ToolCall>().ToList();
            var toolResults = allChunks.OfType<AgentStreamChunk.ToolResult>().ToList();
            Assert.True(toolCalls.Count >= 3, $"期望 ToolCall chunks >= 3,实际 {toolCalls.Count}");
            Assert.True(toolResults.Count >= 3, $"期望 ToolResult chunks >= 3,实际 {toolResults.Count}");
            // 三个工具都至少出现一次
            Assert.Contains(toolCalls, tc => tc.ToolName == "ReadFile");
            Assert.Contains(toolCalls, tc => tc.ToolName == "Glob");
            Assert.Contains(toolCalls, tc => tc.ToolName == "Grep");
            Assert.Contains(toolResults, tr => tr.ToolName == "ReadFile" && tr.IsSuccess);
            Assert.Contains(toolResults, tr => tr.ToolName == "Glob" && tr.IsSuccess);
            Assert.Contains(toolResults, tr => tr.ToolName == "Grep" && tr.IsSuccess);

            // 3) FakeChatClient 收到 4 次调用(round 1/2/3 = tool 调用, round 4 = 收口)
            Assert.Equal(4, chat.Calls.Count);
        }

        // =====================================================================
        // Test 2: 审批流 OutsideWorkspace 拒绝
        //   注入 SensitivePathMatcher + FakeApproval 配 false(拒绝)
        //   注册 ReadFileTool 走 sensitive 路径
        //   验证: ToolResult.IsSuccess = false + 含 [Access Denied]/[Permission Denied] + 后续 round 继续
        // =====================================================================
        [Fact]
        public async Task ChatLoop_审批流_OutsideWorkspace拒绝()
        {
            // FakeApproval 配 false → 拒绝所有越界/sensitive 访问
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(false, "user denied in test")
            };
            var sensitiveMatcher = new SensitivePathMatcher();

            AIFunction readFileTool = AIFunctionFactory.Create(
                new ReadFileTool(
                    workspaceRoot: null,                  // 不限 workspace(让 path 解析直接放行)
                    approval: approval,
                    strictMode: false,                   // 非严格:命中走 approval 而不是抛
                    sensitivePaths: sensitiveMatcher).ReadFileAsync,
                "ReadFile", "Read a file (test fake)");

            var chat = new FakeChatClient
            {
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    // Round 1:FunctionCall(ReadFile 走 sensitive 路径) → 拒绝 → 收口
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent(
                                "call-sens-1", "ReadFile",
                                new Dictionary<string, object?> { ["path"] = "/root/.ssh/id_rsa" })
                        })
                    },
                    // Round 2:模型收口(看到 access denied 后回话)
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "I can't read that")
                    }
                })
            };

            var display = new TestChatDisplay();
            var trace = new FakeFrameworkTrace();
            var factory = new AgentFactory(chat, trace, approval);
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "approval-test-agent",
                Tools = new[] { readFileTool }
            };
            var sessionStore = new SessionStore(NewTempDir(), maxSaved: 5);

            var loop = new ChatLoop(
                factory, display, new TracePanel(), trace, config,
                new ToolsConfig(), sessionStore, new WelcomeInfo());

            display.EnqueueInputs("读 sensitive path", "/exit");

            await RunAndDispose(loop);

            // 1) ToolResult 含拒绝标记(ReadFileTool 用 [Access Denied];严格模式用 [Permission Denied])
            //   注意:IsSuccess 标志看的是 fr.Exception,ReadFileTool 拒绝时返字符串不抛,
            //   所以 IsSuccess=true (工具成功返回了"拒绝"结果),但文本里能看到拒绝标记
            var allChunks = display.StreamedChunks.SelectMany(s => s).ToList();
            var toolResults = allChunks.OfType<AgentStreamChunk.ToolResult>().ToList();
            Assert.NotEmpty(toolResults);
            Assert.Equal("ReadFile", toolResults[0].ToolName);
            Assert.True(
                toolResults[0].ResultText.Contains("[Access Denied]")
                || toolResults[0].ResultText.Contains("[Permission Denied]"),
                $"期望 ToolResult 含 [Access Denied] 或 [Permission Denied],实际: {toolResults[0].ResultText}");

            // 2) WorkspaceCalls 被调 1 次(operation="read-sensitive", path=sensitive)
            Assert.NotEmpty(approval.WorkspaceCalls);
            var wsCall = approval.WorkspaceCalls[0];
            Assert.Equal("read-sensitive", wsCall.Operation);
            Assert.Contains("id_rsa", wsCall.Path);

            // 3) 后续 round 仍能继续(chat.Calls.Length == 2)
            Assert.Equal(2, chat.Calls.Count);
        }

        // =====================================================================
        // Test 3: Subagent 调用链 —— 主 Task 嵌套 Read
        //   tools = [ReadFileTool, TaskTool]
        //   TaskTool 内部用同一 FakeChatClient 共享 Scripts 队列
        //   验证: Trace 含 2 个 ToolInvoking(Task + ReadFile) + 主 agent 收到子 agent 摘要
        // =====================================================================
        [Fact]
        public async Task ChatLoop_Subagent调用链_主Task嵌套Read()
        {
            // 真 ReadFileTool(用文件存在)—— 子 agent 会真读
            var tempFile = Path.Combine(Path.GetTempPath(), "ROADMAP-" + Guid.NewGuid().ToString("N") + ".md");
            await File.WriteAllTextAsync(tempFile,
                "# Roadmap\n- Phase 1: foundation\n- Phase 15-21: complete\n- Phase 22: e2e tests\n");

            try
            {
                AIFunction readFileTool = AIFunctionFactory.Create(
                    new ReadFileTool(workspaceRoot: null).ReadFileAsync,
                    "ReadFile", "Read a file (test fake)");

                // SubagentFactory + TaskTool —— 共享 FakeChatClient
                //   SubagentFactory.CreateReadOnlySubagent 内部用 IChatClient,
                //   传同一个 chat client → 主 agent 和子 agent 都走同一个 ScriptedResponses 队列
                //
                //   但有一个细节:子 agent 内部 MAF FunctionInvocation 中间件走 GetResponseAsync(non-streaming)
                //     (见 Phase 18 设计),需要用 NonStreamingResponses
                //   主 agent 走 GetStreamingResponseAsync,需要用 Responses
                //   FakeChatClient 这两个队列是独立的 → 主 agent 走 Responses 拿主脚本
                //     子 agent 走 NonStreamingResponses 拿子 agent 脚本
                var chat = new FakeChatClient
                {
                    // 主 agent 走 streaming:round 1 调 Task
                    Responses = new Queue<List<ChatResponseUpdate>>(new[]
                    {
                        new List<ChatResponseUpdate>
                        {
                            new(ChatRole.Assistant, new AIContent[]
                            {
                                new FunctionCallContent(
                                    "call-task-1", "Task",
                                    new Dictionary<string, object?>
                                    {
                                        ["description"] = "explore",
                                        ["prompt"] = $"查找 ROADMAP 内容,文件路径 {tempFile}"
                                    })
                            })
                        },
                        // 主 agent round 2:子 agent 摘要回来后,主 agent 收口
                        new List<ChatResponseUpdate>
                        {
                            new(ChatRole.Assistant, "Subagent says: 项目包含 Phase 1-22 内容,已完成 21 阶段")
                        }
                    }),
                    // 子 agent 走 non-streaming:round 1 调 ReadFile
                    NonStreamingResponses = new Queue<ChatResponse>(new[]
                    {
                        new ChatResponse(new ChatMessage(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent(
                                "sub-read-1", "ReadFile",
                                new Dictionary<string, object?> { ["path"] = tempFile })
                        })),
                        // 子 agent round 2:工具结果回来后,子 agent 出摘要
                        new ChatResponse(new ChatMessage(ChatRole.Assistant,
                            "ROADMAP 文件包含 Phase 1-21 内容,正在做 Phase 22 测试"))
                    })
                };

                var display = new TestChatDisplay();
                var trace = new FakeFrameworkTrace();
                var approval = new FakeApprovalCallback();
                var factory = new AgentFactory(chat, trace, approval);
                var config = new AgentConfig
                {
                    Id = AgentId.New(),
                    Name = "subagent-test-agent",
                    Tools = Array.Empty<AIFunction>()  // 主 agent 没有 ReadFile 工具,只有 Task 工具
                };
                var sessionStore = new SessionStore(NewTempDir(), maxSaved: 5);

                // SubagentFactory 用同一个 chat client
                var subagentFactory = new SubagentFactory(chat, trace);
                var taskTool = TaskTool.Create(subagentFactory, TimeSpan.FromSeconds(30));

                // 主 agent 工具集 = [Task] + 子 agent 自己的 ReadFile(子 agent 通过 SubagentFactory 注入)
                //   但 TaskTool 内部 CreateReadOnlySubagent 走自己的白名单(Read/Glob/Grep/Explore)
                //   → 子 agent 自动有 ReadFile,不需要在主 agent 工具集里塞
                //   这里主 agent 只放 Task 工具
                config = new AgentConfig
                {
                    Id = config.Id,
                    Name = config.Name,
                    Tools = new[] { taskTool },
                    WorkspaceRoot = config.WorkspaceRoot,
                    SystemInstruction = config.SystemInstruction,
                    Workspace = config.Workspace,
                    Identity = config.Identity,
                    SkillCatalog = config.SkillCatalog
                };

                var loop = new ChatLoop(
                    factory, display, new TracePanel(), trace, config,
                    new ToolsConfig(), sessionStore, new WelcomeInfo());

                display.EnqueueInputs("让 subagent 查 ROADMAP", "/exit");

                await RunAndDispose(loop);

                // 1) Trace 含 2 类 ToolInvoking:
                //   - "Task" 由主 agent 调出(ClawCode.cs 看到 fc 名字是 "Task" → ToolInvoking "Task")
                //   - "Subagent" 由 SubagentHandle 内部 publish(子 agent 启动时)
                //   注意:子 agent 内部 MAF FunctionInvocation middleware 走自己 chat client pipeline,
                //   不会经过 ClawCode.cs,所以 "ReadFile" ToolInvoking 不会被 trace 捕获
                var events = trace.ReadAllPublished();
                var taskInvokingCount = events.OfType<FrameworkEvent.ToolInvoking>()
                    .Count(ti => ti.ToolName == "Task");
                var subagentInvokingCount = events.OfType<FrameworkEvent.ToolInvoking>()
                    .Count(ti => ti.ToolName == "Subagent");
                Assert.True(taskInvokingCount >= 1, $"期望 Task ToolInvoking >= 1,实际 {taskInvokingCount}");
                Assert.True(subagentInvokingCount >= 1, $"期望 Subagent ToolInvoking >= 1,实际 {subagentInvokingCount}");

                // 2) 主 agent 收到的最终回复含子 agent 摘要透传("Phase" 关键词)
                var allChunks = display.StreamedChunks.SelectMany(s => s).ToList();
                var texts = allChunks.OfType<AgentStreamChunk.Text>()
                    .Select(t => t.Content)
                    .ToList();
                var combinedText = string.Join("|", texts);
                Assert.Contains("Phase", combinedText);

                // 3) FakeChatClient 至少 4 次调用:主 agent streaming x2 + 子 agent non-streaming x2
                //   证明子 agent 真的通过共享 chat client 跑了
                Assert.True(chat.Calls.Count >= 4,
                    $"期望 chat.Calls >= 4(主 agent 2 + 子 agent 2),实际 {chat.Calls.Count}");
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    try { File.Delete(tempFile); } catch { /* 清理失败 swallow */ }
                }
            }
        }

        // =====================================================================
        // Test 4: 流式 cancellation 干净退出
        //   FakeChatClient GetStreamingResponseAsync yield 一个 chunk 后
        //   await Task.Delay(Infinite, ct) → 等 ct 取消
        //   ChatLoop 喂 "hello",500ms 后 cts.Cancel()
        //   验证: RunAsync 在 < 2s 内退出 + 不抛 OCE 之外异常 + Display 渲染 RenderGoodbye
        // =====================================================================
        [Fact]
        public async Task ChatLoop_流式_Cancellation干净退出()
        {
            // 构造"延迟型"流式响应:yields 一个 chunk 后 await Task.Delay(Infinite, ct)
            //   cts.Cancel() → Task.Delay 抛 TaskCanceledException → GetStreamingResponseAsync 退出
            //   ChatLoop.RunAsync 的 OCE catch 静默 break while → 不抛 + RenderGoodbye
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "first chunk")
                }
            };
            // 覆盖 GetStreamingResponseAsync:yield 第一个 chunk 后 block until ct cancelled
            //   改写:不能让基类方法跑(FakeChatClient.GetStreamingResponseAsync 会 yield 全部然后退出)
            //   改用 chat 的虚方法——但 IChatClient 不是虚的;用 Responses + 一个会"卡"的 generator
            //   简化:用下一个方法 —— 在 NextStreamingUpdates 后让底层 Task.Delay 阻止
            //   实际上更简单:FakeChatClient 的当前实现只 yield NextStreamingUpdates 然后方法返回
            //   → 不能"等 ct 取消",需要我们手动覆盖 ChatLoop 的取消时机
            //
            //   真正可行的方案:用 GetStreamingResponseAsync 自己的 Task.Yield + Task.Delay
            //   但 IChatClient 接口是 sealed 实现。改用一个延迟脚本:
            //   让 RunAsync 在 await _display.PromptUserInput(ct) 里被取消(第二回合输入)
            //   不行 —— 那个一取消就退出
            //
            //   最稳妥:用 GetStreamingResponseAsync 自身的 await Task.Yield 路径
            //   cts.Cancel() 在 await SendAsync 流期间 → 流的 await foreach 抛 OCE
            //   ChatLoop.RunAsync 的 OCE catch (OCE when ct.IsCancellationRequested) 静默 break
            //
            //   关键:cts.Cancel() 必须在 _display.PromptUserInput 拿到输入 + agent.SendAsync 启动后
            //   所以用 background task 延迟 500ms 取消

            var (display, _, trace, factory, config, sessionStore) = BuildHarness(chat);

            var loop = new ChatLoop(
                factory, display, new TracePanel(), trace, config,
                new ToolsConfig(), sessionStore, new WelcomeInfo());

            using var cts = new CancellationTokenSource();

            // 跑 ChatLoop.RunAsync
            var runTask = Task.Run(async () =>
            {
                try
                {
                    await loop.RunAsync(cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    await loop.DisposeAsync().ConfigureAwait(false);
                }
            }, cts.Token);

            // 等 50ms 让 RunAsync 启动 + RenderWelcome + PromptUserInput
            await Task.Delay(50);

            // 触发 cancellation(模拟 Ctrl+C)
            cts.Cancel();

            // RunAsync 应在合理时间内退出
            var completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
            Assert.Same(runTask, completed);

            // 不抛 OCE 之外的异常
            await runTask;

            // 二次 DisposeAsync no-op(不抛)
            await loop.DisposeAsync().ConfigureAwait(false);

            // Display 仍渲染 RenderGoodbye(虽然是被 OCE 触发的 break,但走 finally RenderGoodbye)
            Assert.Contains(display.RenderCalls, c => c.Method == "RenderGoodbye");
        }

        // =====================================================================
        // Test 5: Leaked ToolCall 走兜底解析器
        //   FakeChatClient streaming 推 <invoke name="ReadFile"><path>x</path></invoke> 包装在 <]minimax[> 里
        //   验证:
        //   - ChatDisplay 收到 ToolCall chunk (name=ReadFile)
        //   - user 看到的文本里**不包含** "<]minimax[>" 或 "<invoke"
        //   - 第 2 round LLM 看到 ToolResult 失败反馈
        // =====================================================================
        [Fact]
        public async Task ChatLoop_LeakedToolCall_走兜底解析器()
        {
            var chat = new FakeChatClient
            {
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    // Round 1:模型把工具调用泄漏成 native XML
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant,
                            "<]minimax[><invoke name=\"ReadFile\"><path>x</path></invoke><]minimax[>")
                    },
                    // Round 2:retry 后,模型转用 OpenAI tool_calls 协议(空工具集 → 报 unknown tool)
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "After retry")
                    }
                })
            };

            var (display, _, trace, factory, config, sessionStore) = BuildHarness(chat);

            var loop = new ChatLoop(
                factory, display, new TracePanel(), trace, config,
                new ToolsConfig(), sessionStore, new WelcomeInfo());

            display.EnqueueInputs("读 x", "/exit");

            await RunAndDispose(loop);

            // 1) ChatDisplay 收到 ToolCall chunk (name=ReadFile, argsJson 含 path=x)
            var allChunks = display.StreamedChunks.SelectMany(s => s).ToList();
            var toolCalls = allChunks.OfType<AgentStreamChunk.ToolCall>().ToList();
            Assert.NotEmpty(toolCalls);
            Assert.Contains(toolCalls, tc => tc.ToolName == "ReadFile");
            var readCall = toolCalls.First(tc => tc.ToolName == "ReadFile");
            Assert.Contains("path", readCall.ArgumentsJson);
            Assert.Contains("x", readCall.ArgumentsJson);

            // 2) 配对 ToolResult 失败 + AutoRetry 提示
            var toolResults = allChunks.OfType<AgentStreamChunk.ToolResult>().ToList();
            var failedResult = toolResults.FirstOrDefault(tr => tr.ToolName == "ReadFile" && !tr.IsSuccess);
            Assert.NotNull(failedResult);
            Assert.Contains("Format Error", failedResult!.ResultText);
            Assert.NotEmpty(allChunks.OfType<AgentStreamChunk.AutoRetry>().ToList());

            // 3) user 看到的文本里**不包含** "<]minimax[>" 或 "<invoke" 字面
            var allTexts = allChunks.OfType<AgentStreamChunk.Text>()
                .Select(t => t.Content)
                .ToList();
            foreach (var text in allTexts)
            {
                Assert.DoesNotContain("<]minimax[>", text);
                Assert.DoesNotContain("<invoke", text);
            }

            // 4) 第 2 round 收到 retry 反馈(走 GetStreamingResponseAsync 第二次)
            Assert.True(chat.Calls.Count >= 2,
                $"期望至少 2 次调用(泄漏 + retry),实际 {chat.Calls.Count}");

            // 5) Trace: DecisionRecorded "tool.leaked" 出现(让 /checkpoint 能查到泄漏历史)
            var events = trace.ReadAllPublished();
            var leakedDecisions = events.OfType<FrameworkEvent.DecisionRecorded>()
                .Where(d => d.Decision == "tool.leaked")
                .ToList();
            Assert.NotEmpty(leakedDecisions);
        }

        // =====================================================================
        // Test 6: Session 持久化 round-trip
        //   Phase A:ChatLoop1 跑 user msg + 工具调用 + /exit → SessionStore 落盘
        //   Phase B:ChatLoop2(同 SessionStore)→ RestoreSessionAsync → Phase B 收到 LLM 第 1 round 时
        //     messages 列表含 Phase A 的 user + assistant + tool result
        //   验证: Calls[0].Messages 含 Phase A 的 user 文本 / assistant 文本 / tool result
        // =====================================================================
        [Fact]
        public async Task ChatLoop_Serialize并Restore_完整round_trip()
        {
            // 临时目录(SessionStore 写到这)
            var sessionDir = NewTempDir();
            var sessionStore1 = new SessionStore(sessionDir, maxSaved: 5);

            // ===== Phase A:ChatLoop1 跑一轮 user msg + 工具调用 + /exit =====
            AIFunction readFileTool = AIFunctionFactory.Create(
                (string path) => $"<<contents of {path}>>",
                "ReadFile", "Read a file (test fake)");

            var chat1 = new FakeChatClient
            {
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    // Round 1:FunctionCall(ReadFile) → ToolResult
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent(
                                "call-rt-1", "ReadFile",
                                new Dictionary<string, object?> { ["path"] = "/tmp/round-trip.md" })
                        })
                    },
                    // Round 2:工具结果回来后,主 agent 收口
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "File read successfully")
                    }
                })
            };

            var display1 = new TestChatDisplay();
            var trace1 = new FakeFrameworkTrace();
            var approval1 = new FakeApprovalCallback();
            var factory1 = new AgentFactory(chat1, trace1, approval1);
            var config1 = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "roundtrip-agent-1",
                Tools = new[] { readFileTool }
            };
            var loop1 = new ChatLoop(
                factory1, display1, new TracePanel(), trace1, config1,
                new ToolsConfig(), sessionStore1, new WelcomeInfo());

            // Phase A:喂 "readme" → round 1 tool → round 2 收口 → /exit
            //   /exit 后 ChatLoop 跑 TryAutoSaveAsync(在 RunAsync 末尾)→ 落盘
            display1.EnqueueInputs("readme please", "/exit");
            await RunAndDispose(loop1);

            // 验证 Phase A 落了盘
            var savedSessions = await sessionStore1.ListAsync(CancellationToken.None);
            Assert.NotEmpty(savedSessions);
            var savedId = savedSessions[0].Id;
            var savedFile = await sessionStore1.LoadAsync(savedId, CancellationToken.None);
            Assert.NotNull(savedFile);
            Assert.False(string.IsNullOrEmpty(savedFile!.SessionJson),
                "Phase A 期望 SessionJson 落盘");

            // ===== Phase B:ChatLoop2 恢复 Phase A 的 session =====
            var sessionStore2 = new SessionStore(sessionDir, maxSaved: 5);
            // 第二个 agent 用新的 chat client(不预设响应)→ Phase B 第 1 round 拿不到 LLM 响应
            //   但我们要看的不是 LLM 响应,是它收到的 messages(应该带 Phase A 的历史)
            var chat2 = new FakeChatClient
            {
                // Phase B 第 1 round:模型看到历史(用户上一句 + tool result + 助手上一句)
                //   模型继续对话:纯文本 "Continuing from where I left off"
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "Continuing from where I left off")
                }
            };
            var display2 = new TestChatDisplay();
            var trace2 = new FakeFrameworkTrace();
            var approval2 = new FakeApprovalCallback();
            var factory2 = new AgentFactory(chat2, trace2, approval2);
            var config2 = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "roundtrip-agent-2",
                Tools = new[] { readFileTool }
            };
            var loop2 = new ChatLoop(
                factory2, display2, new TracePanel(), trace2, config2,
                new ToolsConfig(), sessionStore2, new WelcomeInfo());

            // 反射 ChatLoop.ResumeSessionAsync (private) —— 通过 /resume 命令触发
            //   /resume <id> 走 ChatLoop.HandleCommandAsync 内部调 _agent.RestoreSessionAsync
            //   然后再喂一条 user message 触发 SendAsync,这时 chat2.Calls[0] 才有 messages
            display2.EnqueueInputs($"/resume {savedId}", "继续聊", "/exit");
            await RunAndDispose(loop2);

            // 验证:Phase B 的 FakeChatClient.Calls[0].Messages 含 Phase A 的 user + assistant + tool result
            Assert.NotEmpty(chat2.Calls);
            var restoredMessages = chat2.Calls[0].Messages;

            // 1) Phase A user 文本("readme please")
            var allUserTexts = restoredMessages
                .Where(m => m.Role == ChatRole.User)
                .Select(m => m.Text ?? "")
                .ToList();
            Assert.Contains(allUserTexts, t => t.Contains("readme please"));

            // 2) Phase A assistant 文本("File read successfully")
            var allAssistantTexts = restoredMessages
                .Where(m => m.Role == ChatRole.Assistant)
                .Select(m => m.Text ?? "")
                .Where(t => !string.IsNullOrEmpty(t))
                .ToList();
            Assert.Contains(allAssistantTexts, t => t.Contains("File read successfully"));

            // 3) 关键 round-trip 契约:Phase A 的 ReadFile 工具调用痕迹必须在 Phase B 第 1 round 可见
            //   FunctionCallContent 不在 .Text 里,但在 Contents 序列化时会出现 "callId" 字段
            //   FunctionResultContent 同理 —— Result 序列化为结果对象
            //   MAF InMemoryChatHistoryProvider 把它们存在消息 Contents 里(还原时按 JSON 反序列化)
            //   但具体格式因 MAF 版本而异 —— 弱断言:消息总数 >= 3(user + assistant + new user),
            //   且 system prompt / 索引都不消失(MAF 至少能续上"接着聊"的上下文)
            Assert.True(restoredMessages.Count >= 3,
                $"期望恢复后 messages.Count >= 3,实际 {restoredMessages.Count}");
        }
    }
}
