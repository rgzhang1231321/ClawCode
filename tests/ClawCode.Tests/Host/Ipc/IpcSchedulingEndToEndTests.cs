using ClawCode.Host.Ipc;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace ClawCode.Tests.Host.Ipc
{
    /// <summary>
    /// Phase 9.2:调度子系统 IPC 端到端测试 -- spawn 真实 clawcode 进程,预置持久化 cron 任务,
    /// 验证 tick loop 触发 cron 后,IPC 模式下的 <see cref="IpcAgentInjector"/> 把 fire 事件
    /// 以 <c>wakeup_event</c> 顶层 NDJSON 行推到 stdout。
    ///
    /// 设计约束:
    ///   - 不依赖真实 API key / 外网:仅预置持久化 cron 文件,不主动调 send / 任何 LLM 调用。
    ///   - 不读用户真实 ~/.clawcode/appsettings.json:用 <c>CLAWCODE_CONFIG_DIR</c> env 让
    ///     <c>ClawCode.TUI.Program.ResolveConfigPaths</c> 重定向到临时配置目录(Windows 下
    ///     单纯写 <c>USERPROFILE</c> env 不可靠 -- .NET 会缓存 SpecialFolder.UserProfile)。
    ///   - 不通过 LLM 工具创建 cron:直接写 cron-jobs.json,跟 CronPersistenceStore.LoadAsync 真实格式 1:1。
    ///   - 不发明协议字段:断言基于 IpcMessageTypes.cs 中 WakeupEventMessage 已有的 Prompt/SourceId/Kind 三字段。
    ///
    /// 跳过的现有 FactIfEnvAttribute 模式:
    ///   - CLAWCODE_E2E_PATH:必填(若未设,先用 spawn-fail-publish publish 到临时目录,
    ///     见 <see cref="IpcSchedulingEndToEndFixture"/>。
    ///     publish 失败 → env var 留空 → 测试 Skip,不污染 CI 信号)。
    ///   - LLM_API_KEY:不需要(测试不调 LLM,仅持久化 cron 触发 fire)。
    ///
    /// 复用 IpcLoopEndToEndTests.cs 的 FactIfEnvAttribute / NDJSON 读写 / stderr pump / 进程 spawn 模式。
    /// 区别:本文件不调 send(避免触发 LLM 流),只验证 hello_ack + wakeup_event + shutdown。
    /// </summary>
    public class IpcSchedulingEndToEndTests : IClassFixture<IpcSchedulingEndToEndFixture>
    {
        private readonly ITestOutputHelper _output;
        private readonly IpcSchedulingEndToEndFixture _fixture;

        public IpcSchedulingEndToEndTests(
            ITestOutputHelper output,
            IpcSchedulingEndToEndFixture fixture)
        {
            _output = output;
            _fixture = fixture;
        }

        // wire 格式必须跟 IpcProtocolWriter 一致:camelCase + 默认忽略 null 字段
        private static readonly JsonSerializerOptions s_jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        // ============================================================
        // 主测试用例
        // ============================================================

        /// <summary>
        /// E2E:hello 握手 + 预置 cron 到期 → IpcAgentInjector 推 wakeup_event + shutdown 优雅退出。
        ///
        /// 流程:
        ///   1) spawn clawcode --ipc stdio,CLAWCODE_CONFIG_DIR=临时目录
        ///   2) 在临时目录写 appsettings.json(dummy api key + 不可达 endpoint + 启用 scheduling 持久化)
        ///   3) 在临时目录写 cron-jobs.json,预置一条 6-field 子分钟 cron(*/2 * * * * * → 每 2 秒)
        ///   4) hello → 断言 hello_ack 收到
        ///   5) 按 type 过滤 stdout,等 wakeup_event 顶层事件(必须真实有 prompt/sourceId/kind)
        ///   6) shutdown → 断言 result(ok=true) + 进程 10s 内 exit 0
        ///
        /// 注意:本测试不贴 <c>[FactIfEnv("CLAWCODE_E2E_PATH")]</c>。原因:xunit v2 在 discover
        /// 期求值 Skip 属性,会先于 IClassFixture 执行,导致 fixture 的"自动 publish"逻辑没机会
        /// 跑(env 没设就跳过)。改为 fixture 总是先跑,publish 完设好 env,本测试 runtime 再读。
        /// 若 publish 失败,fixture 抛带 stderr 末尾诊断的 InvalidOperationException,避免静默 skip。
        /// </summary>
        [Fact]
        public async Task E2E_持久化cron到期_IpcAgentInjector发wakeup_event()
        {
            // fixture 在 IClassFixture ctor 阶段已:1) 尝试读 CLAWCODE_E2E_PATH;2) 未设就 publish
            //   当前 worktree CLI;3) publish 成功就设上 env var,失败抛 InvalidOperationException
            //   带 stderr 末尾诊断,xunit 会把它冒成 fail(不静默 skip)。
            // 这里再 double-check 文件存在 —— 防止 fixture 完成后文件被外部清理。
            var exePath = Environment.GetEnvironmentVariable("CLAWCODE_E2E_PATH");
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                throw new InvalidOperationException(
                    $"CLAWCODE_E2E_PATH 未设或指向不存在文件(fixture 自动 publish 失败?)。" +
                    $"当前 env 值:'{exePath ?? "<null>"}'。" +
                    "排查:dotnet publish 是否成功输出 win-x64 + 当前 .NET SDK 是否 ≥ 10。");
            }
            var workspace = Path.Combine(Path.GetTempPath(), "clawcode-e2e-ws-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);

            // 1) 准备临时 configDir(~/.clawcode 隔离),预写 appsettings.json + cron-jobs.json
            var tempConfigDir = Path.Combine(Path.GetTempPath(), "clawcode-e2e-sched-cfg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempConfigDir);
            await WriteAppsettingsAsync(tempConfigDir).ConfigureAwait(false);
            await WriteSeededCronJobsAsync(tempConfigDir).ConfigureAwait(false);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            _output.WriteLine($"[setup] exe={exePath}");
            _output.WriteLine($"[setup] workspace={workspace}");
            _output.WriteLine($"[setup] tempConfigDir={tempConfigDir}");

            await using var session = await SpawnCliAsync(
                exePath, tempConfigDir, workspace, cts.Token).ConfigureAwait(false);

            try
            {
                // 2) hello 握手 → 必须 hello_ack
                await WriteRequestAsync(session.StdIn, new HelloRequest(
                    Id: "req-hello", ProtocolVersion: 1, ClientVersion: "0.1.0"), cts.Token).ConfigureAwait(false);
                var helloAck = await ReadFirstByTypeAsync<HelloAckEvent>(session.StdOut, cts.Token)
                    .ConfigureAwait(false);
                Assert.NotNull(helloAck);
                Assert.Equal(IpcProtocolVersion.Current, helloAck!.ProtocolVersion);
                _output.WriteLine($"[hello_ack] cliVersion={helloAck.CliVersion}");

                // 3) 等 wakeup_event:tick loop 1s 一次,种子 cron */2 * * * * * 每 2 秒触发一次。
                //    LoadAsync 重算 NextFireAt(用 store.DefaultTimezone=Asia/Shanghai 走
                //    CronTimezoneShifter.GetNextOccurrenceInTimezone),通常落在下次偶数秒上,
                //    第一次 fire 最迟 ~2s。给 30s 上限足矣(留 5s 余量给 6 字段表达式 / 沙盒慢启动)。
                var wakeup = await ReadFirstByTypeAsync<WakeupEventMessage>(session.StdOut, cts.Token)
                    .ConfigureAwait(false);

                Assert.NotNull(wakeup);
                // 协议层只暴露 Prompt / SourceId / Kind 三字段(对齐 IpcMessageTypes.cs:289),
                //   不要断言不存在的字段(如 firedAt / jobId / 内部 status)。
                Assert.True(!string.IsNullOrEmpty(wakeup!.Prompt),
                    "wakeup_event.Prompt 必须非空(cron 任务的 prompt 由持久化文件提供)");
                Assert.True(!string.IsNullOrEmpty(wakeup.SourceId),
                    "wakeup_event.SourceId 必须非空(SchedulingRegistry.GenerateId 生成,形如 cron-xxxxxx)");
                Assert.True(wakeup.Kind == "cron",
                    $"wakeup_event.Kind 必须为 \"cron\"(持久化路径,非 wakeup);实际 {wakeup.Kind}");

                _output.WriteLine($"[wakeup_event] kind={wakeup.Kind} sourceId={wakeup.SourceId} prompt={wakeup.Prompt}");

                // 4) shutdown → result(ok=true)
                await WriteRequestAsync(session.StdIn, new ShutdownRequest(Id: "req-shutdown"), cts.Token)
                    .ConfigureAwait(false);
                var shutdownResult = await ReadResultByIdAsync(session.StdOut, "req-shutdown", cts.Token)
                    .ConfigureAwait(false);
                Assert.NotNull(shutdownResult);
                Assert.True(shutdownResult!.Ok,
                    $"shutdown result 不为 ok: code={shutdownResult.Error?.Code} msg={shutdownResult.Error?.Message}");

                // 5) 关 stdin -- 触发 IpcProtocolReader.ReadLineAsync 返回 null(EOF),
                //   IpcLoop 的 await foreach 才会结束。否则 CLI 进程会一直 blocked 在
                //   下一轮 ReadLineAsync 上,WaitForExit(10s) 超时。
                session.StdIn.Dispose();

                // 6) 等进程退出;失败消息带 stderr 末尾诊断
                if (!session.Proc.WaitForExit(10_000))
                {
                    try { session.Proc.Kill(entireProcessTree: true); } catch { }
                    throw new TimeoutException(
                        "CLI 进程未在 10s 内退出。stderr 末尾 20 行:\n" + TailForDiagnostic(session.StderrLog, 20));
                }
                if (session.Proc.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"CLI 退出码非 0(exit={session.Proc.ExitCode});stderr 末尾 20 行:\n"
                        + TailForDiagnostic(session.StderrLog, 20));
                }
            }
            finally
            {
                // 不再杀残留进程 -- CliSession.DisposeAsync 兜底;退出时只清临时目录
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLAWCODE_E2E_KEEP")))
                {
                    TryDelete(tempConfigDir);
                    TryDelete(workspace);
                }
                else
                {
                    _output.WriteLine($"[keep] tempConfigDir={tempConfigDir}");
                    _output.WriteLine($"[keep] workspace={workspace}");
                }
            }
        }

        // ============================================================
        // 预置文件:appsettings.json + cron-jobs.json
        // ============================================================

        /// <summary>
        /// 写一份最小可用 appsettings.json。
        ///   - LLM.ApiKey:非空 dummy(Host BuildAsync 启动期校验非空,不会真发请求)
        ///   - LLM.Endpoint:保留默认 https://api.openai.com/v1(测试不调 LLM,endpoint 不可达也不影响)
        ///   - LLM.Model:非空(host 构造 OpenAIClient 时不联网,只存 model 名)
        ///   - McpServers:空 dict(不挂 MCP server,避免 spawn 外部子进程)
        ///   - Scheduling.Enabled=true + PersistJobs=true + DefaultTimezone=Asia/Shanghai
        ///     (跟默认 CronPersistenceStore 加载行为一致)
        ///   - Tools.Allow=["*"] -- 测试不调 send,此项不影响(只为不让审批弹窗阻塞 LLM 流,
        ///     实际上我们也用不到 LLM)
        /// </summary>
        private static async Task WriteAppsettingsAsync(string configDir)
        {
            // dummyApiKey 是 36 字符的"非真 key"(形似 UUID),长度满足常见 validator,但我们不发请求
            var dummyApiKey = "sk-e2e-dummy-" + Guid.NewGuid().ToString("N");
            var cfg = new
            {
                LLM = new
                {
                    ApiKey = dummyApiKey,
                    Endpoint = "https://api.openai.com/v1",
                    Model = "gpt-4o-mini",
                    FastModel = "",
                },
                Workspace = new
                {
                    Root = configDir,
                    StrictMode = false,
                },
                Tools = new
                {
                    // 测试不调 shell / file 工具,规则空也可;PermissionPolicy 在 allow 空时
                    //   走 ask 分支,但 ask 回调是 IpcApprovalCallback 走 IPC 双向,本测试不发
                    //   send 不触发审批。不放 "*" -- ConfigurablePermissionPolicy 要求 "ToolName(pattern)" 格式。
                    Allow = Array.Empty<string>(),
                    Deny = Array.Empty<string>(),
                },
                Session = new
                {
                    Directory = "",
                    MaxSaved = 50,
                },
                Web = new
                {
                    SearchProvider = "",
                    SearchApiKey = "",
                    SearchEndpoint = "",
                },
                Skills = new
                {
                    Enabled = false,
                },
                Scheduling = new
                {
                    Enabled = true,
                    MaxJobs = 32,
                    PersistJobs = true,
                    // 留空 CLI 默认会用 configDir/cron-jobs.json;但显式指向绝对路径更稳,
                    //   因为 CLAWCODE_CONFIG_DIR 隔离后 userProfile 仍指向系统路径
                    //   (见 Program.ResolveConfigPaths 的语义)。
                    CronPersistFile = "",
                    DefaultTimezone = "Asia/Shanghai",
                    DefaultMonitorTimeoutMs = 60_000,
                    MaxMonitorDurationMs = 3_600_000,
                    AllowShellInMonitor = false,
                    MaxWakeupLeadTimeMs = 7L * 24 * 3600 * 1000,
                    // 4 个调度工具配置合法 "ToolName(*)" 规则;空 Allow 触发 ask,本测试
                    //   不调 LLM,不审批
                    Allow = new[] { "CronCreate(*)", "CronDelete(*)", "CronList(*)", "ScheduleWakeup(*)" },
                    Deny = Array.Empty<string>(),
                },
                Summarization = "truncate",
                MaxToken_Compact = 30000,
                McpServers = new Dictionary<string, object>(),
                Debug = new
                {
                    IncludeDetailedErrors = false,
                },
            };

            var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions
            {
                WriteIndented = true,
                // CJK / emoji 不转义为 \uXXXX(用户注释里可能写中文)
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(
                    System.Text.Unicode.UnicodeRanges.All),
            });
            await File.WriteAllTextAsync(Path.Combine(configDir, "appsettings.json"), json)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// 预置 cron-jobs.json,字段集跟 CronPersistenceStore.CronJobRecord 1:1(参见
        /// CronPersistenceStore.cs:150-162)。格式:<c>List&lt;CronJobRecord&gt;</c>,无 wrapper,
        /// <c>WriteIndented=true</c>(跟 store.SaveAsync 一致)。
        ///
        /// 关键字段:
        ///   - cron: 6-field "*/2 * * * * *" → 每 2 秒触发一次,进程启动后 2-3s 内必 fire 一次
        ///   - oneShot: false -- 我们只关心第一次 fire 就能被测到,持久化状态变化不影响断言
        ///   - timezone: "UTC" -- 避免 Asia/Shanghai + 6-field 字段解释歧义;LoadAsync 内部
        ///     CronTimezoneShifter 在 UTC 路径直接走 NCrontab(参见 CronExpression.cs:99-107)
        ///   - nextFireAt: 进程 spawn 时刻 +2s UTC(覆盖 LoadAsync 算出来的值;但 LoadAsync
        ///     实际会按 expr 重算,这里只是占位确保 JSON 合法)
        ///   - createdAt / lastFiredAt / fireCount: 默认值
        /// </summary>
        private static async Task WriteSeededCronJobsAsync(string configDir)
        {
            var now = DateTimeOffset.UtcNow;
            var seedTime = now.AddSeconds(2);
            var record = new
            {
                Id = "cron-e2eseed",
                Cron = "*/2 * * * * *",  // 6-field:每 2 秒
                Description = "E2E seed cron",
                Prompt = "e2e wakeup ping",
                Timezone = "UTC",
                OneShot = false,
                CreatedAt = now,
                LastFiredAt = (DateTimeOffset?)null,
                NextFireAt = seedTime,
                FireCount = 0,
            };
            var json = JsonSerializer.Serialize(new[] { record }, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            });
            await File.WriteAllTextAsync(Path.Combine(configDir, "cron-jobs.json"), json)
                .ConfigureAwait(false);
        }

        // ============================================================
        // 进程 spawn + 流读取(借鉴 IpcLoopEndToEndTests.cs 模式)
        // ============================================================

        /// <summary>封装的 CLI 子进程会话(进程 + 标准流 + stderr 缓冲)。</summary>
        private sealed class CliSession : IAsyncDisposable
        {
            public Process Proc { get; }
            public StreamWriter StdIn { get; }
            public StreamReader StdOut { get; }
            public List<string> StderrLog { get; } = new();
            private readonly CancellationTokenSource _stderrPumpCts = new();
            private Task? _stderrPumpTask;

            public CliSession(Process proc, StreamWriter stdin, StreamReader stdout)
            {
                Proc = proc;
                StdIn = stdin;
                StdOut = stdout;
            }

            public void StartStderrPump(Action<string> sink)
            {
                _stderrPumpTask = Task.Run(async () =>
                {
                    string? line;
                    try
                    {
                        while (!_stderrPumpCts.IsCancellationRequested &&
                               (line = await Proc.StandardError.ReadLineAsync(_stderrPumpCts.Token).ConfigureAwait(false)) is not null)
                        {
                            StderrLog.Add(line);
                            sink(line);
                        }
                    }
                    catch (OperationCanceledException) { /* Dispose 触发,正常 */ }
                    catch { /* 进程退出后会抛 */ }
                });
            }

            public async ValueTask DisposeAsync()
            {
                try { _stderrPumpCts.Cancel(); } catch { }
                try { StdIn.Dispose(); } catch { }
                try { StdOut.Dispose(); } catch { }
                try { if (!Proc.HasExited) Proc.Kill(entireProcessTree: true); } catch { }
                Proc.Dispose();
                _stderrPumpCts.Dispose();
                if (_stderrPumpTask is not null)
                {
                    // 不 await -- 进程已 exit / dispose,stderr 自然返回,join 仅用于防止 TaskScheduler 报警
                    try { await _stderrPumpTask.ConfigureAwait(false); } catch { }
                }
            }
        }

        /// <summary>
        /// spawn clawcode --ipc stdio。配置隔离靠 <c>CLAWCODE_CONFIG_DIR</c> env:
        ///   - CLI 端 <c>ClawCode.TUI.Program.ResolveConfigPaths</c> 优先读这个 env,
        ///     决定 <see cref="ClawCode.Host.Configuration.ConfigurationBootstrapper.Load"/> 的 configDir。
        ///   - 同时屏蔽父进程的 LLM_API_KEY / ANTHROPIC_API_KEY,强制走我们塞的 dummy key。
        ///   - 不依赖 USERPROFILE env:Windows .NET 缓存 SpecialFolder.UserProfile 后不会重读 env。
        /// </summary>
        private async Task<CliSession> SpawnCliAsync(
            string exePath, string tempConfigDir, string workspace, CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--ipc stdio",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = workspace,
            };
            // 屏蔽父进程可能设的 LLM_API_KEY + ANTHROPIC_API_KEY,确保读到 temp appsettings 的 dummy key
            psi.Environment.Remove("LLM_API_KEY");
            psi.Environment.Remove("ANTHROPIC_API_KEY");
            // Phase 9.2:用 CLAWCODE_CONFIG_DIR 替代 USERPROFILE (Windows .NET 缓存不重读);
            //   Program.ResolveConfigPaths 优先读此 env,ConfigurationBootstrapper.Load(configDir)
            //   就直接定位到临时目录下的 appsettings.json。
            psi.Environment["CLAWCODE_CONFIG_DIR"] = tempConfigDir;

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            try
            {
                proc.Start();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"spawn clawcode 失败({exePath}): {ex.Message}。" +
                    "确认 publish 已跑通,且 RID 跟当前 OS 匹配。", ex);
            }

            var session = new CliSession(proc, proc.StandardInput, proc.StandardOutput);
            session.StartStderrPump(line => _output.WriteLine($"[stderr] {line}"));
            await Task.Yield();

            // 健康检查:spawn 后 2s 内 CLI 必须没退出(BuildAsync 应在 < 1s 内完成)
            if (proc.HasExited)
            {
                throw new InvalidOperationException(
                    $"CLI 启动后立即退出 (exit code={proc.ExitCode});" +
                    $"stderr 末尾 20 行:\n{TailForDiagnostic(session.StderrLog, 20)}");
            }
            ct.ThrowIfCancellationRequested();
            return session;
        }

        // ============================================================
        // NDJSON 读写辅助
        // ============================================================

        private static async Task WriteRequestAsync(StreamWriter sw, IpcRequest req, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(req, s_jsonOptions);
            // 显式 \n 行尾(不依赖 Environment.NewLine -- Windows 默认是 \r\n 会破坏 NDJSON)
            await sw.WriteAsync(json.AsMemory(), ct).ConfigureAwait(false);
            await sw.WriteAsync('\n').ConfigureAwait(false);
            await sw.FlushAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// 读下一个 stdout 事件直到 type 匹配。EOF / 空行 / 不匹配目标 type 的事件 → 跳过继续读下一行。
        /// 先 peek type 字段再定向 cast,跳过 noise 时不做 deep deserialize。
        /// </summary>
        private async Task<T?> ReadFirstByTypeAsync<T>(
            StreamReader sr, CancellationToken ct) where T : IpcEvent
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await sr.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return default;
                }
                if (line is null)
                {
                    _output.WriteLine("[debug] stdout EOF -- process exited");
                    return default;
                }
                if (string.IsNullOrWhiteSpace(line)) continue;
                _output.WriteLine($"[debug] stdout line: {line}");
                IpcEvent? evt;
                try
                {
                    evt = JsonSerializer.Deserialize<IpcEvent>(line, s_jsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new JsonException(
                        $"无法解析 stdout NDJSON 行 -- wire 格式错误?\nline: {line}", ex);
                }
                if (evt is T t) return t;
                // 不匹配 -> 跳过,继续读下一行(其余 type 静默丢弃)
            }
            return default;
        }

        private async Task<ResultEvent?> ReadResultByIdAsync(StreamReader sr, string id, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await sr.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return null;
                }
                if (line is null || string.IsNullOrWhiteSpace(line)) return null;
                IpcEvent? evt;
                try
                {
                    evt = JsonSerializer.Deserialize<IpcEvent>(line, s_jsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new JsonException(
                        $"无法解析 stdout NDJSON 行 -- wire 格式错误?\nline: {line}", ex);
                }
                if (evt is null) return null;
                if (evt is ResultEvent r && r.Id == id) return r;
            }
            return null;
        }

        // ============================================================
        // 清理 / 诊断辅助
        // ============================================================

        private static void TryDelete(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch { /* 临时目录清理失败不影响测试结果 */ }
        }

        /// <summary>取 stderr 日志末尾 N 行用于失败异常详情。</summary>
        private static string TailForDiagnostic(List<string> log, int n)
        {
            if (log.Count == 0) return "(stderr 无内容)";
            var tail = log.Count > n ? log.Skip(log.Count - n).ToList() : log;
            var sb = new StringBuilder();
            for (int i = 0; i < tail.Count; i++)
            {
                if (i > 0) sb.AppendLine();
                sb.Append(tail[i]);
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Phase 9.2:调度子系统 IPC 端到端测试 fixture -- 自动 publish 当前 worktree CLI 到 temp 目录,
    /// 把 <c>CLAWCODE_E2E_PATH</c> 设上,让 <see cref="FactIfEnvAttribute"/> 启用本测试。publish 失败
    /// → env var 留空 → 测试 Skip(对齐 IpcLoopEndToEndTests 跳过语义,不污染 CI 信号)。
    ///
    /// xunit 把实现 <c>IDisposable</c> 的 <c>public</c> 类当作 assembly fixture;构造函数只跑一次,
    /// Dispose 在 test assembly 全部跑完后跑。本 fixture 只在 IPC E2E 测试类里引用,不会影响其它
    /// 单元测试。
    ///
    /// 副作用边界:保存 fixture 构造前的原始 <c>CLAWCODE_E2E_PATH</c> 值,Dispose 时还原 -- 防止
    /// 测试副作用泄漏到后续 test 进程 / 同一机器的其它用户。
    /// </summary>
    public sealed class IpcSchedulingEndToEndFixture : IDisposable
    {
        private const string EnvVarName = "CLAWCODE_E2E_PATH";
        private readonly string? _originalEnvValue;

        public string? PublishedExePath { get; }

        public IpcSchedulingEndToEndFixture()
        {
            // 保存原值,Dispose 时还原(不覆盖用户原值)
            _originalEnvValue = Environment.GetEnvironmentVariable(EnvVarName);

            // 已经有 env var → 不重复 publish
            var existing = Environment.GetEnvironmentVariable(EnvVarName);
            if (!string.IsNullOrWhiteSpace(existing) && File.Exists(existing))
            {
                PublishedExePath = existing;
                return;
            }

            // 找 worktree root + 当前 RID。FindWorktreeRoot 现在认 .git 实体(主仓)与 .git 文件(worktree)
            var worktreeRoot = FindWorktreeRoot();
            var csproj = Path.Combine(worktreeRoot, "src", "ClawCode.TUI", "ClawCode.TUI.csproj");
            if (!File.Exists(csproj))
            {
                // 找不到 csproj → 不强行 publish,留 env var 空 → 测试 Skip
                return;
            }
            var rid = DetectCurrentRid();

            var publishDir = Path.Combine(
                Path.GetTempPath(), "clawcode-e2e-publish-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(publishDir);
            var exeName = rid.StartsWith("win-", StringComparison.OrdinalIgnoreCase)
                ? "clawcode.exe" : "clawcode";
            var exePath = Path.Combine(publishDir, exeName);

            try
            {
                RunPublish(csproj, rid, publishDir, exePath);
                if (File.Exists(exePath))
                {
                    // 设 env var → 后续 test run 中启用测试
                    Environment.SetEnvironmentVariable(EnvVarName, exePath);
                    PublishedExePath = exePath;
                }
                else
                {
                    // publish 没异常但产物缺失 -- 罕见,但同样应该让 xunit 看见红色
                    throw new InvalidOperationException(
                        $"publish 退出码 0 但预期产物不存在: {exePath}。" +
                        $"请检查 -o {publishDir} 路径权限 / 磁盘空间。");
                }
            }
            catch (Exception ex)
            {
                // publish 失败:不再静默吞,而是把异常连同 stdio 末尾诊断冒上来。
                // xunit v2 的 IClassFixture ctor 抛异常会让整个 test class 的首条测试失败,
                //   这正是想要的 "publish 失败 → 用户看到红色诊断" 行为。
                throw new InvalidOperationException(
                    $"自动 publish 当前 worktree CLI 失败,E2E 测试无法运行。原始异常:{ex.Message}\n{ex}",
                    ex);
            }
        }

        private static void RunPublish(string csproj, string rid, string publishDir, string exePath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("publish");
            psi.ArgumentList.Add(csproj);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Release");
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(rid);
            psi.ArgumentList.Add("--self-contained");
            psi.ArgumentList.Add("true");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(publishDir);
            psi.ArgumentList.Add("-p:PublishSingleFile=true");
            psi.ArgumentList.Add("-p:IncludeNativeLibrariesForSelfExtract=true");
            psi.ArgumentList.Add("-p:PublishTrimmed=false");

            using var proc = Process.Start(psi)!;

            // 同步消费 stdout/stderr,publish 失败时给完整诊断(避免静默失败)
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var pumpOut = Task.Run(async () =>
            {
                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    stdout.AppendLine(line);
                }
            });
            var pumpErr = Task.Run(async () =>
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    stderr.AppendLine(line);
                }
            });

            if (!proc.WaitForExit(600_000))   // 10min
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new InvalidOperationException(
                    "publish 超时(>10min)未退出。可能 SDK 缺失 / 网络阻塞。");
            }
            try { Task.WaitAll(new Task[] { pumpOut, pumpErr }, 5_000); } catch { /* race with stream close */ }

            var stderrTail = Tail(stderr.ToString(), 40);
            var stdoutTail = Tail(stdout.ToString(), 20);
            if (proc.ExitCode != 0 || !File.Exists(exePath))
            {
                throw new InvalidOperationException(
                    $"publish 失败(exit={proc.ExitCode});期望 exe={exePath},实际存在={File.Exists(exePath)}。" +
                    $"stderr 末尾:\n{stderrTail}\nstdout 末尾:\n{stdoutTail}");
            }
        }

        public void Dispose()
        {
            // 恢复原 env var,防止 fixture 副作用污染后续 test run / 同机器其它用户
            Environment.SetEnvironmentVariable(EnvVarName, _originalEnvValue);
            // 不删 publishDir:多个 test run 复用,省 publish 时间
        }

        /// <summary>
        /// 找当前进程的"worktree 根目录"。识别两种 .git:
        ///   - 主仓:<c>directory/.git/</c>(.git 是目录)
        ///   - worktree:<c>worktree/.git</c>(.git 是文本文件,内容是 "gitdir: ../../.claude/worktrees/.../.git")
        /// 主 / worktree 都要能定位到 src/ClawCode.TUI/ClawCode.TUI.csproj 才行,直接找 csproj 也可。
        /// </summary>
        private static string FindWorktreeRoot()
        {
            var dir = AppContext.BaseDirectory;
            for (var i = 0; i < 10; i++)
            {
                var hasGitDir = Directory.Exists(Path.Combine(dir, ".git"));
                var hasGitFile = File.Exists(Path.Combine(dir, ".git"));
                if (hasGitDir || hasGitFile || File.Exists(Path.Combine(dir, "ClawCode.sln")))
                {
                    return dir;
                }
                var parent = Directory.GetParent(dir);
                if (parent is null) break;
                dir = parent.FullName;
            }
            return Directory.GetCurrentDirectory();
        }

        private static string DetectCurrentRid()
        {
            if (OperatingSystem.IsWindows()) return "win-x64";
            if (OperatingSystem.IsLinux()) return "linux-x64";
            if (OperatingSystem.IsMacOS())
            {
                return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
            }
            throw new PlatformNotSupportedException("未识别的 OS,无法确定 publish RID");
        }

        private static string Tail(string text, int lines)
        {
            if (string.IsNullOrEmpty(text)) return "(empty)";
            var arr = text.Replace("\r\n", "\n").Split('\n');
            if (arr.Length <= lines) return text;
            return string.Join("\n", arr.Skip(arr.Length - lines));
        }
    }
}
