using ClawCode.Agents;
using ClawCode.Agents.Extensions;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using ClawCode.Host;
using ClawCode.Host.Ipc;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ClawCode.Tests.Host.Ipc
{
    /// <summary>
    /// Phase 3:IpcLoop 端到端单测。
    /// 用预填充的 stdin MemoryStream + 管道版 stdout MemoryStream,用 FakeChatClient 预设流。
    /// 覆盖:
    ///   - hello -> hello_ack 握手
    ///   - send -> chunk 流 + result(ok:true)
    ///   - shutdown 优雅退出
    ///   - cancel 在挂起 InputRequest 时清空 source cache
    ///   - not_ready(握手前发 send)
    /// </summary>
    public class IpcLoopTests
    {
        /// <summary>
        /// 测试沙盒:把所有 stdin 输入预填到一个 MemoryStream,跑 IpcLoop,然后读 stdout 验证。
        /// 不能 mid-stream 注入(stdin 是只读流),所以 cancel / approve 等场景需要预先排好顺序。
        /// </summary>
        private sealed class Sandbox : IAsyncDisposable
        {
            public MemoryStream StdoutStream { get; }
            public IpcProtocolWriter Writer { get; }
            public MemoryStream StdinStream { get; }
            public StreamReader StdinReader { get; }
            public IpcProtocolReader Reader { get; }
            public BuiltHost Host { get; }
            public IpcLoop Loop { get; }
            public SourceCache SourceCache { get; }
            public PendingResponsePool<AIContent> ApprovalPool { get; }
            public PendingResponsePool<bool> CommandApprovalPool { get; }
            public IpcChatRenderer Renderer { get; }
            public FakeChatClient Chat { get; }
            public CancellationTokenSource Cts { get; } = new();
            public string TempWs { get; }
            public Task RunTask { get; private set; }
            private readonly List<string> _inputs = new();

            public Sandbox(FakeChatClient chat)
            {
                Chat = chat;
                StdoutStream = new MemoryStream();
                Writer = new IpcProtocolWriter(new StreamWriter(StdoutStream,
                    new UTF8Encoding(false), -1, leaveOpen: true) { NewLine = "\n", AutoFlush = true });

                StdinStream = new MemoryStream();
                StdinReader = new StreamReader(StdinStream, new UTF8Encoding(false), false, -1, leaveOpen: true);
                Reader = new IpcProtocolReader(StdinReader);

                // 装配 BuiltHost -- 测试不走真实配置 / ApiKey,直接拼最小化 BuiltHost
                TempWs = Path.Combine(Path.GetTempPath(), "clawcode_ipctest_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(TempWs);
                var trace = new FakeFrameworkTrace();
                var workspaceAccess = new WorkspaceAccessSession();
                CommandApprovalPool = new PendingResponsePool<bool>();
                var approvalCallback = new IpcApprovalCallback(workspaceAccess, trace, Writer, CommandApprovalPool);
                var planApprovalCallback = new IpcPlanApprovalCallback(trace);

                Host = BuildTestHost(chat, trace, workspaceAccess, approvalCallback, planApprovalCallback, TempWs).GetAwaiter().GetResult();

                SourceCache = new SourceCache();
                ApprovalPool = new PendingResponsePool<AIContent>();
                Renderer = new IpcChatRenderer(Writer, SourceCache, ApprovalPool);
                Loop = new IpcLoop(Host, Reader, Writer, SourceCache, ApprovalPool, CommandApprovalPool, Renderer);
            }

            // 把 IpcRequest 加到待写入列表(暂不真写,等 StartAsync 时统一写)
            public void QueueInput(IpcRequest req)
            {
                var json = JsonSerializer.Serialize(req, Writer.JsonOptions);
                _inputs.Add(json);
            }

            // 启动 IpcLoop -- 把所有 queued input 一次性写到 stdin,然后跑主循环
            public void Start()
            {
                // 一次性把所有 input 写入 stdin
                using (var sw = new StreamWriter(StdinStream, new UTF8Encoding(false), -1, leaveOpen: true) { NewLine = "\n" })
                {
                    foreach (var line in _inputs)
                    {
                        sw.WriteLine(line);
                    }
                    sw.Flush();
                }
                StdinStream.Position = 0;   // 重置读位置 -- StdinReader 还没读过,可以从头读

                RunTask = Task.Run(() => Loop.RunAsync(Cts.Token));
            }

            // 读所有 stdout 已写的内容(NDJSON 行)
            //   注意:StdoutStream 跟 StdoutStream 写入是不同步的,需要给 IpcLoop 一点时间消费
            public async Task<List<IpcEvent>> ReadAllEventsAsync(TimeSpan? timeout = null)
            {
                timeout ??= TimeSpan.FromSeconds(5);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.Elapsed < timeout)
                {
                    var events = ReadCurrentEvents();
                    if (events.Count > 0) return events;
                    await Task.Delay(50);
                }
                return ReadCurrentEvents();
            }

            // 等到 stdout 至少有 N 行事件(防少读 / 防多读)
            public async Task<List<IpcEvent>> WaitForEventsAsync(int minCount, TimeSpan? timeout = null)
            {
                timeout ??= TimeSpan.FromSeconds(5);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.Elapsed < timeout)
                {
                    var events = ReadCurrentEvents();
                    if (events.Count >= minCount) return events;
                    await Task.Delay(50);
                }
                return ReadCurrentEvents();
            }

            private List<IpcEvent> ReadCurrentEvents()
            {
                lock (StdoutStream)
                {
                    StdoutStream.Position = 0;
                    using var sr = new StreamReader(StdoutStream, new UTF8Encoding(false), false, -1, leaveOpen: true);
                    var lines = new List<string>();
                    string? line;
                    while ((line = sr.ReadLine()) is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(line)) lines.Add(line);
                    }
                    return lines
                        .Select(l =>
                        {
                            try { return JsonSerializer.Deserialize<IpcEvent>(l, Writer.JsonOptions); }
                            catch { return null; }
                        })
                        .Where(e => e is not null)
                        .Cast<IpcEvent>()
                        .ToList();
                }
            }

            public async ValueTask DisposeAsync()
            {
                try { Cts.Cancel(); } catch { }
                try { await RunTask.ConfigureAwait(false); } catch { /* ignore */ }
                try { await Loop.DisposeAsync(); } catch { }
                try { await Host.DisposeAsync(); } catch { }
                Cts.Dispose();
                try { Directory.Delete(TempWs, true); } catch { }
            }
        }

        // 直接拼最小化 BuiltHost -- 不走 AgentHost.BuildAsync(那个要求 ApiKey)
        private static async Task<BuiltHost> BuildTestHost(
            FakeChatClient chat,
            IFrameworkTrace trace,
            WorkspaceAccessSession workspaceAccess,
            IFrameworkApprovalCallback approval,
            IPlanApprovalCallback planApproval,
            string tempWs)
        {
            await Task.CompletedTask;
            var factory = new AgentFactory(chat, trace, approval, includeDetailedErrors: false);
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "ipc-test",
                WorkspaceRoot = tempWs,
                Tools = Array.Empty<AIFunction>(),
            };
            var sessionStore = new ClawCode.Host.Persistence.SessionStore(
                Path.Combine(tempWs, "sessions"), maxSaved: 10);
            return new BuiltHost(
                Factory: factory,
                Config: config,
                Trace: trace,
                MemoryStore: null,
                SessionStore: sessionStore,
                CheckpointStore: null,
                McpSession: McpSession.Empty,
                WebHttp: new System.Net.Http.HttpClient(),
                Summarization: SummarizationMode.Off,
                MaxTokenCompact: null,
                Welcome: new WelcomeInfo { WorkspaceRoot = tempWs, Model = "fake-model" },
                ToolsConfig: new ClawCode.Host.Configuration.ToolsConfig(),
                WorkspaceAccess: workspaceAccess,
                SubagentTaskRegistry: new ClawCode.Agents.Subagent.SubagentTaskRegistry(trace));
        }

        // ============================================================
        // 测试用例
        // ============================================================

        [Fact]
        public async Task Hello握手_返回HelloAckEvent()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(1);
            var helloAck = events.OfType<HelloAckEvent>().FirstOrDefault();
            Assert.NotNull(helloAck);
            Assert.Equal(IpcProtocolVersion.Current, helloAck!.ProtocolVersion);
            Assert.NotNull(helloAck.AgentConfigSnapshot);
        }

        [Fact]
        public async Task Hello握手前发send_返回ErrorNotReady()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new SendRequest("req-send-premature", "hi"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(1);
            var result = events.OfType<ResultEvent>().FirstOrDefault();
            Assert.NotNull(result);
            Assert.False(result!.Ok);
            Assert.Equal(IpcErrorCodes.NotReady, result.Error?.Code);
        }

        [Fact]
        public async Task Send_收到text_chunk流_最后result_ok()
        {
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hello"),
                    new(ChatRole.Assistant, " world"),
                },
            };
            await using var sb = new Sandbox(chat);
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new SendRequest("req-send", "hi"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            // 等到至少 4 个事件:hello_ack + 2 个 text chunk + result(ok=true)
            var events = await sb.WaitForEventsAsync(4, TimeSpan.FromSeconds(8));

            var textChunks = events.OfType<ChunkEvent>().Where(c => c.Kind == IpcChunkKinds.Text).ToList();
            Assert.True(textChunks.Count >= 2, $"expected >=2 text chunks, got {textChunks.Count}, events: {string.Join(", ", events.Select(e => e.GetType().Name))}");
            Assert.Contains(textChunks, c => c.Content == "hello");
            Assert.Contains(textChunks, c => c.Content == " world");

            var result = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-send");
            Assert.NotNull(result);
            Assert.True(result!.Ok);
        }

        [Fact]
        public async Task Cancel_取消当前send_返回result_ok()
        {
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "first"),
                    new(ChatRole.Assistant, "second"),
                    new(ChatRole.Assistant, "third"),
                },
            };
            await using var sb = new Sandbox(chat);
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new SendRequest("req-send", "hi"));
            sb.QueueInput(new CancelRequest("req-cancel"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();

            // 等到 req-cancel + req-send + req-shutdown 三个 result 都落 stdout(防 WaitForEventsAsync(3) 只抓到 send 的事件就返回)
            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            ResultEvent? sendResult = null, cancelResult = null, shutdownResult = null;
            while (DateTimeOffset.UtcNow < deadline && (sendResult is null || cancelResult is null || shutdownResult is null))
            {
                var evs = await sb.ReadAllEventsAsync(TimeSpan.FromSeconds(2));
                sendResult ??= evs.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-send");
                cancelResult ??= evs.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-cancel");
                shutdownResult ??= evs.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-shutdown");
                if (sendResult is null || cancelResult is null || shutdownResult is null)
                    await Task.Delay(100);
            }
            Assert.NotNull(cancelResult);
            Assert.True(cancelResult!.Ok);   // cancel 不算错误
        }

        [Fact]
        public async Task Shutdown_优雅退出_标记shutdownRequested()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(2, TimeSpan.FromSeconds(5));
            var result = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-shutdown");
            Assert.NotNull(result);
            Assert.True(result!.Ok);
        }

        [Fact]
        public async Task Reset_清空会话_返回result_ok()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new ResetRequest("req-reset"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(3, TimeSpan.FromSeconds(5));
            var result = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-reset");
            Assert.NotNull(result);
            Assert.True(result!.Ok);
        }

        [Fact]
        public async Task Approve_无挂起InputRequest_走commandApprovalPool_返回ok()
        {
            // 这条路径:agent 没 HasPendingInputRequest,approve 走 _commandApprovalPool.TryResolve
            //   pool 里没注册过 requestId -> TryResolve 返 false,但 result 仍是 ok(true)
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new ApproveRequest("req-approve", "rid-nonexistent", "approve", "once"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(3, TimeSpan.FromSeconds(5));
            var result = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-approve");
            Assert.NotNull(result);
            Assert.True(result!.Ok);
        }

        [Fact]
        public async Task ListSessions_空列表_返回sessions_listed空数组()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new ListSessionsRequest("req-list"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(3, TimeSpan.FromSeconds(5));
            var listed = events.OfType<SessionsListedEvent>().FirstOrDefault();
            Assert.NotNull(listed);
            Assert.Empty(listed!.Sessions);
            var result = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-list");
            Assert.NotNull(result);
            Assert.True(result!.Ok);
        }

        [Fact]
        public async Task Compact_无活跃session_返回invalid_state()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new CompactRequest("req-compact"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(3, TimeSpan.FromSeconds(5));
            var result = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-compact");
            Assert.NotNull(result);
            Assert.False(result!.Ok);
            Assert.Equal(IpcErrorCodes.InvalidState, result.Error?.Code);
        }

        [Fact]
        public async Task 协议版本不匹配_返回ErrorProtocolMismatch_fatal()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 999, "0.1.0"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(1, TimeSpan.FromSeconds(5));
            var err = events.OfType<ErrorEvent>().FirstOrDefault();
            Assert.NotNull(err);
            Assert.Equal(IpcErrorCodes.ProtocolMismatch, err!.Code);
            Assert.True(err.Fatal);
        }

        [Fact]
        public async Task Save_无活跃agent_返回invalid_state()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new SaveRequest("req-save", "my-session"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(3, TimeSpan.FromSeconds(5));
            var result = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-save");
            Assert.NotNull(result);
            Assert.False(result!.Ok);
            Assert.Equal(IpcErrorCodes.InvalidState, result.Error?.Code);
        }

        [Fact]
        public async Task Resume_会话不存在_返回invalid_state()
        {
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new ResumeRequest("req-resume", "nonexistent-session"));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(3, TimeSpan.FromSeconds(5));
            var result = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-resume");
            Assert.NotNull(result);
            Assert.False(result!.Ok);
            Assert.Equal(IpcErrorCodes.InvalidState, result.Error?.Code);
        }

        // ============================================================
        // Phase 6:SendRequest 带 context
        // ============================================================

        [Fact]
        public async Task Send_带完整Context_返回ok_不报protocol_mismatch()
        {
            // Phase 6:验证 CLI 接受带 context(activeFile/languageId/selection/diagnostics/referencedFiles)
            // 的 SendRequest,正常走流式输出路径,不报协议错误
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "ok"),
                },
            };
            await using var sb = new Sandbox(chat);
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new SendRequest(
                Id: "req-send-ctx",
                Message: "看一下这段代码",
                Context: new SendContext(
                    ActiveFile: "d:\\code\\ClawCode\\src\\foo.ts",
                    LanguageId: "typescript",
                    Selection: new SelectionContext(Text: "const x = 1;", StartLine: 10, EndLine: 10),
                    Diagnostics: new[]
                    {
                        new DiagnosticItem(Severity: "error", Message: "Cannot find name 'x'", Source: "typescript", Code: "TS2304"),
                    },
                    ReferencedFiles: new[] { "d:\\code\\ClawCode\\src\\foo.ts" })));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            // 等 hello_ack + 1 text chunk + send result + shutdown result(共 4 事件)
            var events = await sb.WaitForEventsAsync(4, TimeSpan.FromSeconds(8));
            // 验证:不应出现 protocol_mismatch error
            var protoErr = events.OfType<ErrorEvent>().FirstOrDefault();
            Assert.Null(protoErr);
            // 验证:send result ok=true
            var sendResult = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-send-ctx");
            Assert.NotNull(sendResult);
            Assert.True(sendResult!.Ok);
        }

        [Fact]
        public async Task Send_带空Context_返回ok()
        {
            // Phase 6:context 字段存在但所有子字段为 null -- CLI 不应崩溃
            await using var sb = new Sandbox(new FakeChatClient());
            sb.QueueInput(new HelloRequest("req-hello", 1, "0.1.0"));
            sb.QueueInput(new SendRequest(
                Id: "req-send-empty-ctx",
                Message: "hi",
                Context: new SendContext()));
            sb.QueueInput(new ShutdownRequest("req-shutdown"));
            sb.Start();
            var events = await sb.WaitForEventsAsync(3, TimeSpan.FromSeconds(5));
            var sendResult = events.OfType<ResultEvent>().FirstOrDefault(r => r.Id == "req-send-empty-ctx");
            Assert.NotNull(sendResult);
            Assert.True(sendResult!.Ok);
        }
    }
}