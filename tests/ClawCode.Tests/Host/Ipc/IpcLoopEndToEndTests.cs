using ClawCode.Host.Ipc;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace ClawCode.Tests.Host.Ipc
{
    /// <summary>
    /// Phase 8:IPC 协议端到端测试 -- spawn 真实发布出来的 clawcode.exe(clawcode / clawcode.exe),
    /// 通过 stdio NDJSON 走一遍完整流程。
    ///
    /// 默认 skip:CI 默认不发布二进制,测试要在本地(或 CI publish 完之后)显式启用才跑。
    /// 环境变量(全部可选,用于启用测试):
    ///   - <c>CLAWCODE_E2E_PATH</c>:clawcode.exe / clawcode 的绝对路径(必填)
    ///   - <c>LLM_API_KEY</c>:跑完整流程需要的 ApiKey(可选 -- 没设就只跑"无 key 优雅失败"路径)
    ///   - <c>CLAWCODE_E2E_WORKSPACE</c>:测试用工作区目录(可选,默认 %TEMP%/clawcode-e2e-ws-<guid>)
    ///   - <c>CLAWCODE_E2E_TIMEOUT_SEC</c>:整体超时秒数(可选,默认 60;LLM 流可能慢,可调大)
    ///
    /// 跟单元测试 <see cref="IpcLoopTests"/> 的区别:
    ///   - 单元测试:同进程内挂 MemoryStream 当 stdin/stdout,跑 IpcLoop -- 验证协议语义
    ///   - E2E:spawn 真实 .NET binary,stdin/stdout 走 OS 管道 -- 验证 wire 格式 + 进程装配 + 单文件启动
    /// 不在 E2E 范围:
    ///   - ApiKey 校验(单元测试覆盖)
    ///   - 各种 chunk / trace / approve 路径(单元测试覆盖)
    ///   - 协议级 fuzz / 边界(由 run-cli-ipc.ps1/.sh 手动 fuzz)
    /// </summary>
    public class IpcLoopEndToEndTests
    {
        private readonly ITestOutputHelper _output;

        public IpcLoopEndToEndTests(ITestOutputHelper output)
        {
            _output = output;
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
        // 测试用例
        // ============================================================

        /// <summary>
        /// 完整流程 E2E:hello 握手 + send "say hello" + 收到 turn_complete + shutdown 优雅退出。
        /// 默认 skip(必须设 CLAWCODE_E2E_PATH + LLM_API_KEY 才跑)。
        /// </summary>
        [FactIfEnv("CLAWCODE_E2E_PATH", "LLM_API_KEY")]
        public async Task E2E_完整流程_hello_send_turnComplete_shutdown()
        {
            var exePath = Environment.GetEnvironmentVariable("CLAWCODE_E2E_PATH")!;
            var apiKey = Environment.GetEnvironmentVariable("LLM_API_KEY")!;
            var workspace = GetOrInitWorkspace();
            var timeoutSec = GetTimeoutSeconds();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            _output.WriteLine($"[setup] exe={exePath} workspace={workspace} timeout={timeoutSec}s");

            var tempHome = CreateTempHome("clawcode-e2e-home");
            await using var session = await SpawnCliAsync(exePath, apiKey, tempHome, workspace, cts.Token);

            // 1) hello 握手
            await WriteRequestAsync(session.StdIn, new HelloRequest(
                Id: "req-hello", ProtocolVersion: 1, ClientVersion: "0.1.0"), cts.Token);
            var helloAck = await ReadFirstAsync<HelloAckEvent>(session.StdOut, cts.Token);
            Assert.NotNull(helloAck);
            Assert.Equal(IpcProtocolVersion.Current, helloAck!.ProtocolVersion);
            Assert.NotNull(helloAck.AgentConfigSnapshot);
            Assert.True(helloAck.AgentConfigSnapshot.HasApiKey, "已设 LLM_API_KEY,快照应反映 hasApiKey=true");

            // 2) send "say hello" + 等 turn_complete + send result(ok=true)
            await WriteRequestAsync(session.StdIn, new SendRequest(
                Id: "req-send", Message: "say hello"), cts.Token);

            bool sawTurnComplete = false;
            ResultEvent? sendResult = null;
            int chunksSeen = 0;
            while (sendResult is null && !cts.IsCancellationRequested)
            {
                var evt = await ReadEventAsync(session.StdOut, cts.Token);
                if (evt is null) break;
                _output.WriteLine($"[event] {evt.GetType().Name}: {Summarize(evt)}");
                if (evt is ChunkEvent chunk)
                {
                    chunksSeen++;
                    if (chunk.Kind == IpcChunkKinds.TurnComplete) sawTurnComplete = true;
                }
                if (evt is ResultEvent r && r.Id == "req-send") sendResult = r;
            }

            Assert.NotNull(sendResult);
            Assert.True(sendResult!.Ok,
                $"send result 不为 ok: code={sendResult.Error?.Code} msg={sendResult.Error?.Message}");
            Assert.True(sawTurnComplete,
                $"未收到 turn_complete chunk(chunksSeen={chunksSeen});CLI 协议 §4.2.7 要求每个 send 以 turn_complete 结尾");

            // 3) shutdown
            await WriteRequestAsync(session.StdIn, new ShutdownRequest(Id: "req-shutdown"), cts.Token);
            var shutdownResult = await ReadResultByIdAsync(session.StdOut, "req-shutdown", cts.Token);
            Assert.NotNull(shutdownResult);
            Assert.True(shutdownResult!.Ok, $"shutdown result 不为 ok: {shutdownResult.Error?.Message}");

            // 等进程退出(给 10s 缓冲,实际应该 < 1s)
            Assert.True(session.Proc.WaitForExit(10_000), "CLI 进程未在 10s 内退出");
            Assert.Equal(0, session.Proc.ExitCode);

            // 清理临时 home + workspace
            TryDelete(tempHome);
        }

        /// <summary>
        /// 负路径 E2E:不设 LLM_API_KEY,验证 CLI 走 AgentHost.BuildAsync 的 ApiKey 校验失败路径
        /// (stderr 写 [fatal],exit code = 1)。这条不需要 ApiKey,所以默认跳过条件更宽松。
        /// </summary>
        [FactIfEnv("CLAWCODE_E2E_PATH")]
        public async Task E2E_无ApiKey_进程退出1_stderr有Fatal消息()
        {
            var exePath = Environment.GetEnvironmentVariable("CLAWCODE_E2E_PATH")!;
            var workspace = GetOrInitWorkspace();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // 显式屏蔽 LLM_API_KEY + 临时 home 防止读到真实 ~/.clawcode/appsettings.json
            var tempHome = CreateTempHome("clawcode-e2e-nokey-home");
            await using var session = await SpawnCliWithoutKeyAsync(exePath, tempHome, workspace, cts.Token);

            // CLI 应在 5s 内 exit 1(BuildAsync 抛 InvalidOperationException 后直接 return 1)
            var exited = session.Proc.WaitForExit(5_000);
            Assert.True(exited, "CLI 进程未在 5s 内退出");
            Assert.Equal(1, session.Proc.ExitCode);

            // stderr 应该有 [fatal] 行 -- 通过 stderr pump 收集的日志验证
            // 注意:若用户父进程 env 没设 LLM_API_KEY,且 ~/.clawcode/appsettings.json 也没配 key,这条才会触发
            //   若用户真实环境配了 key,这条测试会跟"完整流程"路径冲突,会 fail -- 这是预期行为
            var sawFatal = session.StderrLog.Any(line => line.Contains("[fatal]", StringComparison.OrdinalIgnoreCase));
            Assert.True(sawFatal,
                $"stderr 应含 [fatal] 行(无 ApiKey 时 AgentHost.BuildAsync 抛 InvalidOperationException);实际 stderr:\n{string.Join("\n", session.StderrLog)}");

            TryDelete(tempHome);
        }

        // ============================================================
        // 进程 spawn + 流读取辅助
        // ============================================================

        /// <summary>封装的 CLI 子进程会话(进程 + 标准流 + stderr 缓冲)。</summary>
        private sealed class CliSession : IAsyncDisposable
        {
            public Process Proc { get; }
            public StreamWriter StdIn { get; }
            public StreamReader StdOut { get; }
            public List<string> StderrLog { get; } = new();
            private readonly CancellationTokenSource _stderrPumpCts = new();

            public CliSession(Process proc, StreamWriter stdin, StreamReader stdout)
            {
                Proc = proc;
                StdIn = stdin;
                StdOut = stdout;
            }

            // 启 stderr pump 把 stderr 行存到 StderrLog + ITestOutputHelper
            public void StartStderrPump(Action<string> sink)
            {
                _ = Task.Run(async () =>
                {
                    string? line;
                    try
                    {
                        while ((line = await Proc.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                        {
                            StderrLog.Add(line);
                            sink(line);
                        }
                    }
                    catch (Exception) { /* 进程退出后会抛 */ }
                });
            }

            public async ValueTask DisposeAsync()
            {
                _stderrPumpCts.Cancel();
                try { StdIn.Dispose(); } catch { }
                try { StdOut.Dispose(); } catch { }
                try { if (!Proc.HasExited) Proc.Kill(entireProcessTree: true); } catch { }
                Proc.Dispose();
                _stderrPumpCts.Dispose();
                await Task.CompletedTask;
            }
        }

        private async Task<CliSession> SpawnCliAsync(
            string exePath, string apiKey, string tempHome, string workspace, CancellationToken ct)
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
            // 注入 ApiKey(测试用,不会被持久化到磁盘)
            psi.Environment["LLM_API_KEY"] = apiKey;
            // 用临时 home 隔离 ~/.clawcode,避免读到真实配置 / 写脏
            psi.Environment["USERPROFILE"] = tempHome;
            psi.Environment["HOME"] = tempHome;
            // dotnet runtime 默认会读 DOTNET_* 变量,继承即可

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

            var session = new CliSession(proc,
                proc.StandardInput,
                proc.StandardOutput);
            session.StartStderrPump(line => _output.WriteLine($"[stderr] {line}"));
            await Task.Yield();   // 给 stderr pump 一点点时间

            // 健康检查:spawn 后 2s 内 CLI 必须没退出(否则 hello_ack 永远等不到)
            if (proc.HasExited)
            {
                throw new InvalidOperationException(
                    $"CLI 启动后立即退出 (exit code={proc.ExitCode});" +
                    $"可能缺 ApiKey 或二进制不匹配 RID。stderr:\n{string.Join("\n", session.StderrLog)}");
            }

            ct.ThrowIfCancellationRequested();
            return session;
        }

        private async Task<CliSession> SpawnCliWithoutKeyAsync(
            string exePath, string tempHome, string workspace, CancellationToken ct)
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
            // 关键:显式屏蔽父进程可能设的 LLM_API_KEY,确保触发 AgentHost 的 ApiKey 校验失败
            psi.Environment.Remove("LLM_API_KEY");
            psi.Environment.Remove("ANTHROPIC_API_KEY");    // 兼容历史命名
            psi.Environment["USERPROFILE"] = tempHome;
            psi.Environment["HOME"] = tempHome;

            var proc = new Process { StartInfo = psi };
            try
            {
                proc.Start();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"spawn clawcode 失败({exePath}): {ex.Message}。", ex);
            }

            var session = new CliSession(proc, proc.StandardInput, proc.StandardOutput);
            session.StartStderrPump(line => _output.WriteLine($"[stderr] {line}"));
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return session;
        }

        private static async Task WriteRequestAsync(StreamWriter sw, IpcRequest req, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(req, s_jsonOptions);
            // 显式 \n 行尾(不依赖 Environment.NewLine -- Windows 默认是 \r\n 会破坏 NDJSON)
            await sw.WriteAsync(json.AsMemory(), ct).ConfigureAwait(false);
            await sw.WriteAsync('\n').ConfigureAwait(false);
            await sw.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task<IpcEvent?> ReadEventAsync(StreamReader sr, CancellationToken ct)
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
            // EOF 或空行:跳过(E2E 里 EOF 通常意味着 CLI 异常退出)
            if (line is null || string.IsNullOrWhiteSpace(line)) return null;
            try
            {
                return JsonSerializer.Deserialize<IpcEvent>(line, s_jsonOptions);
            }
            catch (JsonException ex)
            {
                throw new JsonException(
                    $"无法解析 stdout NDJSON 行 -- wire 格式错误?\nline: {line}", ex);
            }
        }

        private static async Task<T?> ReadFirstAsync<T>(StreamReader sr, CancellationToken ct) where T : IpcEvent
        {
            while (!ct.IsCancellationRequested)
            {
                var evt = await ReadEventAsync(sr, ct).ConfigureAwait(false);
                if (evt is T t) return t;
                if (evt is null) return default;
            }
            return default;
        }

        private static async Task<ResultEvent?> ReadResultByIdAsync(StreamReader sr, string id, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var evt = await ReadEventAsync(sr, ct).ConfigureAwait(false);
                if (evt is null) return null;
                if (evt is ResultEvent r && r.Id == id) return r;
            }
            return null;
        }

        private static string Summarize(IpcEvent evt) => evt switch
        {
            HelloAckEvent h => $"model={h.AgentConfigSnapshot.Model}",
            ChunkEvent c => $"kind={c.Kind} textLen={c.Content?.Length ?? 0} toolName={c.ToolName}",
            ResultEvent r => $"id={r.Id} ok={r.Ok}",
            TraceEvent t => $"event={t.Event}",
            ErrorEvent e => $"code={e.Code} fatal={e.Fatal}",
            _ => evt.GetType().Name,
        };

        // ============================================================
        // 工作区 / 超时辅助
        // ============================================================

        private static string GetOrInitWorkspace()
        {
            var ws = Environment.GetEnvironmentVariable("CLAWCODE_E2E_WORKSPACE");
            if (string.IsNullOrEmpty(ws))
            {
                ws = Path.Combine(Path.GetTempPath(), "clawcode-e2e-ws-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(ws);
            }
            return ws;
        }

        private static int GetTimeoutSeconds()
        {
            var s = Environment.GetEnvironmentVariable("CLAWCODE_E2E_TIMEOUT_SEC");
            return int.TryParse(s, out var v) ? v : 60;
        }

        private static string CreateTempHome(string prefix)
        {
            var dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDelete(string path)
        {
            try { Directory.Delete(path, recursive: true); } catch { /* 临时目录清理失败不影响测试结果 */ }
        }
    }

    /// <summary>
    /// Phase 8:动态 skip 的 FactAttribute -- 只有当所有指定环境变量都被设置时才跑。
    /// 用法:<c>[FactIfEnv("CLAWCODE_E2E_PATH", "LLM_API_KEY")]</c>
    ///
    /// xunit v2 的 <see cref="FactAttribute"/> 通过 <c>Skip</c> 属性支持 skip;子类化
    /// 后在构造时根据 env var 动态赋值即可,框架会在 discover 时跳过、run 时不执行。
    ///
    /// 反模式(已避免):
    ///   - 用 <c>return;</c> 默默通过 -- 测试输出会显示绿但实际没跑,误导用户
    ///   - 用 <c>Assert.True(false)</c> 让测试 fail -- 把"默认 skip"搞成"失败",CI 噪声
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class FactIfEnvAttribute : FactAttribute
    {
        public FactIfEnvAttribute(params string[] envNames)
        {
            var missing = new List<string>();
            foreach (var name in envNames)
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                {
                    missing.Add(name);
                }
            }
            if (missing.Count > 0)
            {
                Skip = $"Skipped: set env var(s) {string.Join(", ", missing)} to enable this E2E test";
            }
        }
    }
}