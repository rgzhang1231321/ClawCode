using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using ClawCode.Agents.Scheduling;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Tools;

/// <summary>
/// 运行命令并监视输出。两种模式:
/// - block(默认):阻塞直到 pattern 命中、process 退出或 timeout,返回输出
/// - background:立即返回 monitor id,可再次调用 Monitor(id) 轮询
/// </summary>
public sealed class MonitorTool
{
    private readonly SchedulingRegistry _registry;
    private readonly SchedulingConfig _config;
    private readonly ICommandPermissionPolicy? _permissions;

    private MonitorTool(SchedulingRegistry registry, SchedulingConfig config, ICommandPermissionPolicy? permissions)
    {
        _registry = registry;
        _config = config;
        _permissions = permissions;
    }

    public static AIFunction Create(
        SchedulingRegistry registry,
        SchedulingConfig config,
        ICommandPermissionPolicy? permissions = null)
    {
        return AIFunctionFactory.Create(
            new MonitorTool(registry, config, permissions).MonitorAsync,
            name: "Monitor",
            description: "Run a command and watch its output. Two modes: 'block' (default) blocks until pattern matched, " +
                "process exits, or duration elapses; 'background' returns monitor id immediately and lets you poll by " +
                "calling Monitor again with the id as the first argument. " +
                "Supports optional regex pattern to short-circuit on match. " +
                "Hard-capped to SchedulingConfig.MaxMonitorDurationMs to prevent runaway commands. " +
                "Polling: pass the previously-returned monitor id (e.g. 'mon-7a3f9k') as the 'command' argument to retrieve " +
                "current status, matched flag, exit code, characters collected, truncation flag, and output snapshot. " +
                "Unknown or already-cleaned ids return '[Error]'.");
    }

    [Description("Run a command and watch its output. Two modes: 'block' blocks until pattern/process/timeout; 'background' returns id immediately. " +
        "To poll an existing background monitor, pass its id (e.g. 'mon-7a3f9k') as the 'command' argument; other arguments are ignored on the polling branch.")]
    public async Task<string> MonitorAsync(
        [Description("Command to execute. Direct executable path preferred. If SchedulingConfig.AllowShellInMonitor is true, shell metacharacters are supported. " +
            "Alternatively, a previously-returned monitor id (e.g. 'mon-7a3f9k') to poll its current state.")]
        string command,
        [Description("Optional regex. When matched in output (block mode), return immediately. Empty = no pattern matching. Ignored on the polling branch.")]
        string pattern = "",
        [Description("Max duration in milliseconds. 0 or negative = SchedulingConfig.DefaultMonitorTimeoutMs. Hard-capped to MaxMonitorDurationMs. Ignored on the polling branch.")]
        int durationMs = 0,
        [Description("'block' (default) or 'background'. Ignored on the polling branch.")]
        string mode = "block",
        [Description("Working directory. Empty = current directory. Used for resolving relative paths and as process cwd. Ignored on the polling branch.")]
        string workingDirectory = "",
        CancellationToken cancellationToken = default)
    {
        // 1) 校验
        if (string.IsNullOrWhiteSpace(command))
            return "[Error] command is required";

        // 1a) Polling 路径 —— 仅当 command 看起来是 monitor id 且 registry 已注册时进入。
        //     形式:mon-XXXXXX(由 GenerateMonitorId 产生)。判据:
        //       - IsLikelyMonitorId 静态过滤(长度 10 + 仅 base36 小写字符),
        //         避免被合法的可执行命令误判
        //       - registry.GetMonitor(command) is not null(在 registry 找到则一定是真 monitor id)
        //     两层都成立才走 poll;否则继续往下走原有启动路径 —— LLM 即使把合法命令拼成像 id 也不会误触发。
        //
        // 1a-i) 严格 mon-id 形态但 registry 中不存在(已清理 / 过期 / 拼错):
        //       直接返回 [Error] Unknown monitor id,避免把已清理 id 当新进程 command 再走
        //       Win32Exception 的歧义错误。仅 IsLikelyMonitorId==true 时触发,普通命令不受影响。
        if (command.Trim() == command && IsLikelyMonitorId(command))
        {
            if (_registry.GetMonitor(command) is not null)
            {
                return await PollMonitorAsync(command, cancellationToken).ConfigureAwait(false);
            }
            return $"[Error] Unknown monitor id: {command}";
        }

        // 2) 权限检查
        if (_permissions is not null)
        {
            var decision = _permissions.Evaluate("Monitor", command);
            if (decision.Verdict == CommandVerdict.Deny)
                return $"[Error] Monitor denied: {decision.Reason ?? "matches deny rule"}";
        }

        // 3) 解析 durationMs
        var effectiveDuration = durationMs <= 0 ? _config.DefaultMonitorTimeoutMs : Math.Min(durationMs, _config.MaxMonitorDurationMs);

        // 4) 解析 pattern
        Regex? patternRegex = null;
        if (!string.IsNullOrEmpty(pattern))
        {
            try { patternRegex = new Regex(pattern, RegexOptions.Compiled); }
            catch (Exception ex) { return $"[Error] Invalid pattern regex: {ex.Message}"; }
        }

        // 5) 解析 mode
        bool background = mode?.Trim().Equals("background", StringComparison.OrdinalIgnoreCase) ?? false;
        if (!background && !(mode?.Trim().Equals("block", StringComparison.OrdinalIgnoreCase) ?? true))
            return $"[Error] Invalid mode '{mode}'. Use 'block' or 'background'.";

        // 6) 解析 + 校验 workingDirectory(启动进程前验证,避免 DirectoryNotFoundException 变成模糊后台失败)
        var effectiveWorkingDir = string.IsNullOrEmpty(workingDirectory) ? Environment.CurrentDirectory : workingDirectory;
        if (!Directory.Exists(effectiveWorkingDir))
            return $"[Error] workingDirectory does not exist: {effectiveWorkingDir}";

        // 7) 创建并注册 MonitorJob(原子 TryAdd;id 冲突时重试生成新 id)
        MonitorJob? job = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var candidate = new MonitorJob(
                id: GenerateMonitorId(),
                command: command,
                pattern: pattern,
                patternRegex: patternRegex,
                durationMs: effectiveDuration,
                workingDirectory: effectiveWorkingDir,
                background: background,
                createdAt: DateTimeOffset.UtcNow);
            if (_registry.AddMonitor(candidate))
            {
                job = candidate;
                break;
            }
            // id 冲突:释放候选并重试
            candidate.Dispose();
        }
        if (job is null)
            return "[Error] failed to register monitor: id collision after multiple attempts";

        var id = job.Id;

        // 8) 启动 Process
        var runTask = Task.Run(async () => await RunProcessAsync(job, patternRegex, cancellationToken).ConfigureAwait(false), job.Cts.Token);
        job.RunTask = runTask;

        // 8a) 防御 race:若 job.Cts 在我们注册之前已被取消(例如调用方在 TryAdd 之后立刻
        //     TryRemoveMonitor,或者同一 job 被外部 CancelMonitor 触发),Task.Run 拿到的是
        //     已取消 token,delegate 不会执行,runTask 直接进入 Canceled 态,job.Status 永远停留在 Pending。
        //     这里显式检测并兜底成 Cancelled 终态,确保 cleanup tick 能识别并释放资源。
        //     正常 background 路径不受影响:Task.Run 时 job.Cts.IsCancellationRequested == false。
        if (job.Cts.IsCancellationRequested && (runTask.IsCanceled || runTask.IsCompleted))
        {
            lock (job.Lock)
            {
                if (job.CompletedAt is null)
                {
                    job.Status = MonitorJobStatus.Cancelled;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                }
            }
            // 候选资源不再需要;candidate.Cts 的真正 Dispose 交由 registry 5min cleanup tick 或 TryRemoveMonitor。
            return $"[Monitor: id={id}, status=cancelled, mode={(background ? "background" : "block")}, command={command}]";
        }

        // 9) 决定返回
        if (background)
        {
            return $"[Monitor: id={id}, status=running, mode=background, command={command}, durationMs={effectiveDuration}]";
        }

        // block 模式:等 RunProcessAsync 走完终态。
        //   - RunProcessAsync 内部有独立的 timeoutCts(在 job.DurationMs 触发)负责自然到期 -> Timeout,
        //     所以这里不主动 Cancel job.Cts,避免把自然到期误判成 Cancelled。
        //   - 只在外部 CancellationToken 取消时 Cancel job.Cts(-> Cancelled)。
        //   - 无论哪条路径,都在 RunTask 上做有界等待(grace),让 RunProcessAsync 设完终态再快照,
        //     不能无限挂起。
        //
        // 关键注意:Task.WhenAny(runTask, Task.Delay(runTimeoutMs, cancellationToken))
        //   当 cancellationToken 取消时,Task.Delay 立即完成(canceled state),WhenAny 同步返回
        //   那个 canceled task,await WhenAny 自身不会抛 OperationCanceledException —— OCE 只会
        //   在 await Task.Delay 时抛出。所以这里必须在 WhenAny 返回后显式检查
        //   cancellationToken.IsCancellationRequested 才能正确把外部取消转成 Cancelled 终态。
        var graceMs = 2000;  // kill + drain 的宽限;RunProcessAsync 内部 kill/wait 也各自有界
        var runTimeoutMs = effectiveDuration + graceMs;
        bool externallyCancelled = false;
        try
        {
            var completed = await Task.WhenAny(runTask, Task.Delay(runTimeoutMs, cancellationToken)).ConfigureAwait(false);
            // 外部取消时,Task.Delay 会先 canceled 完成,WhenAny 不抛 OCE;这里显式拾取。
            if (cancellationToken.IsCancellationRequested)
            {
                externallyCancelled = true;
                try { job.Cts.Cancel(); } catch (ObjectDisposedException) { }
                await Task.WhenAny(runTask, Task.Delay(graceMs, CancellationToken.None)).ConfigureAwait(false);
            }
            else if (completed != runTask)
            {
                // 到了 duration+grace 还没结束 -> 兜底取消并有界等待
                try { job.Cts.Cancel(); } catch (ObjectDisposedException) { }
                await Task.WhenAny(runTask, Task.Delay(graceMs, CancellationToken.None)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 兜底路径:极端时序下(例如 WhenAny 之前 cancellationToken 已触发)await Task.Delay 仍可能
            // 直接抛 OCE。保留 catch 是为了不把异常传给调用方;真正语义已由上一段 IsCancellationRequested
            // 覆盖,这里只在竞争窗口生效。
            externallyCancelled = true;
            try { job.Cts.Cancel(); } catch (ObjectDisposedException) { }
            await Task.WhenAny(runTask, Task.Delay(graceMs, CancellationToken.None)).ConfigureAwait(false);
        }

        // 10) 收集最终状态
        string finalStatus;
        int finalExit;
        bool finalMatch;
        int finalChars;
        bool finalOverflowed;
        string output;
        lock (job.Lock)
        {
            finalStatus = job.Status;
            finalExit = job.ExitCode ?? -1;
            finalMatch = job.MatchFound;
            finalChars = job.CharCount;
            finalOverflowed = job.Overflowed;
        }
        output = job.GetSnapshot();

        var sb = new System.Text.StringBuilder();
        sb.Append($"[Monitor: id={id}, status={finalStatus}, exit={finalExit}, matched={finalMatch}, chars={finalChars}");
        if (finalOverflowed) sb.Append(", truncated=true");
        sb.Append("]\n");
        sb.Append(output);

        if (finalStatus is MonitorJobStatus.Pending or MonitorJobStatus.Running)
        {
            // RunProcessAsync 在 grace 内仍未翻到终态(卡死)。已请求取消,交给 registry 后续清理。
            if (!externallyCancelled)
            {
                try { job.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            sb.Append($"\n[Note: monitor did not reach terminal state within grace period; still tracked as id={id}, call Monitor(id) to poll]");
        }

        return sb.ToString();
    }

    private async Task RunProcessAsync(MonitorJob job, Regex? patternRegex, CancellationToken externalCt)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                WorkingDirectory = job.WorkingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // 重定向 pipe 时 .NET 默认按子进程 OEM/ANSI codepage 解码 -> 中文 Windows 变 GBK 乱码。
                // 显式 UTF-8 让 .NET 按 UTF-8 解码(与 SystemProcessRunner 一致)。
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };

            if (_config.AllowShellInMonitor)
            {
                // 走 shell 解释器
                if (OperatingSystem.IsWindows())
                {
                    // .NET 侧已按 UTF-8 解码,但 cmd 子进程默认发 OEM 代码页 -> 先 chcp 65001 让 cmd 自己输出 UTF-8
                    psi.FileName = "cmd.exe";
                    psi.ArgumentList.Add("/c");
                    psi.ArgumentList.Add($"chcp 65001>nul & {job.Command}");
                }
                else
                {
                    psi.FileName = "/bin/sh";
                    psi.ArgumentList.Add("-c");
                    psi.ArgumentList.Add(job.Command);
                    // Bash/子进程走 UTF-8 locale,与 SystemProcessRunner 的 env 模式一致
                    psi.Environment["LC_ALL"] = "C.UTF-8";
                    psi.Environment["LANG"] = "C.UTF-8";
                }
            }
            else
            {
                // 直接当 executable path,第一个 token
                var firstSpace = job.Command.IndexOfAny(new[] { ' ', '\t' });
                if (firstSpace < 0)
                {
                    psi.FileName = job.Command;
                }
                else
                {
                    psi.FileName = job.Command[..firstSpace];
                    // argv 解析:简单 split by whitespace(不处理 quote/escape,跟 RunScriptTool 类似)
                    var argv = job.Command[(firstSpace + 1)..].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var a in argv) psi.ArgumentList.Add(a);
                }
            }

            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!proc.Start())
            {
                lock (job.Lock)
                {
                    job.Status = MonitorJobStatus.Failed;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                }
                job.Append("[Error] failed to start process\n");
                // Phase 16:启动失败也是终态,触发 OnCompleted
                job.FireCompletedIfFirst();
                return;
            }

            lock (job.Lock)
            {
                job.Status = MonitorJobStatus.Running;
                job.StartedAt = DateTimeOffset.UtcNow;
            }

            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                AppendLine(job, e.Data, patternRegex);
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                AppendLine(job, e.Data, patternRegex);
            };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // 等待:三源 cancel(timeout / job.Cts / externalCt)
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(job.DurationMs));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, job.Cts.Token, externalCt);

            // 明确区分 "WaitForExitAsync 正常完成 vs 因 linked token 抛 OCE"。
            //   这一点对终态判定至关重要 —— 仅看 proc.HasExited 不能区分:
            //     - 进程自然退出 + 我们成功等到 exit 事件 -> waitForExitCompletedNormally=true
            //     - linked token 触发取消,接下来还要走 kill -> waitForExitCompletedNormally=false
            //     后一种情况下,kill 后 proc.HasExited 会翻成 true,会污染 timeout/cancel 区分。
            bool waitForExitCompletedNormally;
            try
            {
                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                waitForExitCompletedNormally = true;
            }
            catch (OperationCanceledException)
            {
                // cancel 了,继续走 kill 流程
                waitForExitCompletedNormally = false;
            }

            // 在 kill 之前捕获取消原因 —— kill 后 proc.HasExited 会翻成 true,
            // 会污染 timeout/cancel 的区分。
            //   - 自然到期:内部 timeoutCts 先触发,且此时进程尚未退出 -> Timeout
            //   - 外部主动取消(externalCt)==> Cancelled(优先级最高,除非 Matched)
            //   - 进程自然退出 + WaitForExitAsync 正常完成 -> Exited
            //   - 纯内部 job.Cts 取消(非到期也非外部) -> Cancelled
            // waitForExitCompletedNormally 是 "自然退出" 的最强信号:
            //   即使 proc.HasExited=true,如果 WaitForExitAsync 抛了 OCE,也属于 killed-then-exited,
            //   不应判为自然退出。
            bool exitedNaturally = waitForExitCompletedNormally && proc.HasExited;
            bool timeoutFired = timeoutCts.IsCancellationRequested;
            // externalCt = 调用方/用户取消 -> Cancelled(优先级最高)
            // job.Cts 可能被 block 模式在自然到期后作为兜底 Cancel,所以不能单凭 job.Cts 判 Cancelled;
            // 自然到期由 timeoutFired 表达。
            bool externalCancelFired = externalCt.IsCancellationRequested;
            // 内部 job.Cts.Cancel 但 timeout 与 external 都未触发 -> 纯内部取消
            // 这条只会发生在外部 TryRemoveMonitor 调用 Dispose 路径或未来 Stop 工具调用,
            // 当前 Monitor 自身不会走到;保留判定用于防御。
            bool internalCancelFired = !timeoutFired && !externalCancelFired && job.Cts.IsCancellationRequested;

            // 强制 kill 如果还在跑;kill 与 post-kill WaitForExit 都必须有界,失败要可见(写入截断缓冲)
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (Exception killEx)
                {
                    job.Append($"[Warn] kill failed: {killEx.GetType().Name}: {killEx.Message}\n");
                }
                try
                {
                    // 有界等待:最多 2s,避免 WaitForExit 无限挂起
                    using var killWaitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2000));
                    await proc.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    job.Append("[Warn] process did not exit within 2000ms after kill\n");
                }
                catch (Exception waitEx)
                {
                    job.Append($"[Warn] wait-after-kill failed: {waitEx.GetType().Name}: {waitEx.Message}\n");
                }
            }

            // 终态判断
            // 优先级:
            //   1) Matched -> always (用户提供 pattern 时是唯一可以压过取消的终态)
            //   2) externalCancelFired -> Cancelled (调用方 cancellationToken 取消)
            //   3) exitedNaturally -> Exited (waitForExitCompletedNormally 兜底保证不会被 kill 后 HasExited 污染)
            //   4) timeoutFired -> Timeout (内部有效时长到期)
            //   5) internalCancelFired -> Cancelled (纯内部 job.Cts.Cancel,例如未来 Stop 工具)
            //   6) 兜底 -> Exited (罕见路径;waitForExitCompletedNormally=false 但 kill 后 HasExited=true)
            lock (job.Lock)
            {
                job.ExitCode = proc.HasExited ? SafeExitCode(proc) : -1;
                job.CompletedAt = DateTimeOffset.UtcNow;
                if (job.MatchFound)
                    job.Status = MonitorJobStatus.Matched;
                else if (externalCancelFired)
                    job.Status = MonitorJobStatus.Cancelled;
                else if (exitedNaturally)
                    job.Status = MonitorJobStatus.Exited;
                else if (timeoutFired)
                    job.Status = MonitorJobStatus.Timeout;
                else if (internalCancelFired)
                    job.Status = MonitorJobStatus.Cancelled;
                else
                    job.Status = MonitorJobStatus.Exited;
            }
            // Phase 16:通知订阅者(monitor_done) -- 内部 CAS 保证只触发一次,
            //   即使 RunProcessAsync 被多次进入(理论上不应该)也不重复 inject
            job.FireCompletedIfFirst();
        }
        catch (Exception ex)
        {
            lock (job.Lock)
            {
                job.Status = MonitorJobStatus.Failed;
                job.CompletedAt = DateTimeOffset.UtcNow;
            }
            job.Append($"[Error] {ex.GetType().Name}: {ex.Message}\n");
            // Phase 16:异常路径也是终态,触发 OnCompleted(CAS 守护,不与上面重复)
            job.FireCompletedIfFirst();
        }
    }

    private static void AppendLine(MonitorJob job, string line, Regex? patternRegex)
    {
        job.Append(line + "\n");
        // Phase 16:命中检测集中到 MonitorJob.FireMatchIfFirst -- 内部 lock + 首次守护 + 触发 OnMatched 事件
        if (patternRegex is not null && patternRegex.IsMatch(line))
        {
            job.FireMatchIfFirst();
        }
    }

    // ============== ID Generation ==============

    private static int SafeExitCode(Process proc)
    {
        try { return proc.ExitCode; }
        catch { return -1; }
    }

    private static readonly char[] s_base36 = "0123456789abcdefghijklmnopqrstuvwxyz".ToCharArray();
    private static readonly Random s_rng = new();
    private static readonly object s_rngLock = new();

    private static string GenerateMonitorId()
    {
        char[] chars = new char[6];
        lock (s_rngLock)
        {
            for (int i = 0; i < 6; i++)
                chars[i] = s_base36[s_rng.Next(36)];
        }
        return $"mon-{new string(chars)}";
    }

    // ============== Polling ==============

    /// <summary>
    /// 判定 command 字符串是否符合 monitor id 形态(避免被合法 shell 命令误判为 poll)。
    /// monitor id 形式:mon- + 6 个 base36 字符(0-9 a-z)。总长度固定为 10。
    /// </summary>
    private static bool IsLikelyMonitorId(string command)
    {
        if (command.Length != 10) return false;
        // mon-XXX...[0..3] = "mon-", [4..9] 必须都是 base36 小写字符
        for (int i = 4; i < command.Length; i++)
        {
            char c = command[i];
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z');
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// Background 模式轮询:返回当前 MonitorInfo + 输出快照 + 一致的标记位。
    /// lock + 生命周期安全由 SchedulingRegistry.TryGetMonitorSnapshot 内部负责
    /// (ConcurrentDictionary.TryGetValue + 内部 lock 不持有 SnapshotMonitor 返回值外的状态)。
    /// </summary>
    /// <remarks>
    /// 输出格式刻意与 block 模式终态一致,LLM 可用同一解析器:
    ///   [Monitor: id=..., status=..., exit=..., matched=..., chars=..., truncated=...]\n\noutput
    /// terminal=true 时再额外追加 "[Note: terminal]" 给 LLM 信号。
    ///
    /// polling 模型:每次调用都立即返回当前快照(单点 in-memory,几毫秒级),
    /// 由 LLM 决定再次 poll 的频度 —— 不在工具内做延迟,避免持有调度线程。
    /// </remarks>
    private Task<string> PollMonitorAsync(string id, CancellationToken cancellationToken)
    {
        // 工具调用方取消:尊重之,返回当前最后已知快照。不抛异常。
        if (cancellationToken.IsCancellationRequested)
        {
            if (!_registry.TryGetMonitorSnapshot(id, out var infoC, out var outputC, out _))
            {
                return Task.FromResult($"[Error] Unknown monitor id: {id}");
            }
            var sbC = FormatPollSnapshot(infoC, outputC, terminal: false);
            sbC.Append("\n[Note: poll cancelled by caller, returning last-known state]");
            return Task.FromResult(sbC.ToString());
        }

        if (!_registry.TryGetMonitorSnapshot(id, out var info, out var output, out var runTaskCompleted))
        {
            return Task.FromResult($"[Error] Unknown monitor id: {id}");
        }

        bool terminal = runTaskCompleted
            || info!.Status is MonitorJobStatus.Matched
                or MonitorJobStatus.Exited
                or MonitorJobStatus.Timeout
                or MonitorJobStatus.Cancelled
                or MonitorJobStatus.Failed;

        return Task.FromResult(FormatPollSnapshot(info, output, terminal).ToString());
    }

    /// <summary>
    /// 格式化 polling 输出。前缀与 block 模式终态一致(matched/truncated/exit/chars 全部齐),
    /// 保证 LLM 解析逻辑统一。terminal=true 时追加明确标记。
    /// </summary>
    private static System.Text.StringBuilder FormatPollSnapshot(MonitorInfo? info, string output, bool terminal)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"[Monitor: id={info!.Id}, status={info.Status}, exit={info.ExitCode ?? -1}, " +
                  $"matched={info.MatchFound}, chars={info.CharCount}");
        if (info.Overflowed) sb.Append(", truncated=true");
        sb.Append("]\n");
        sb.Append(output);
        if (terminal)
        {
            sb.Append("\n[Note: monitor reached terminal state; final result above]");
        }
        return sb;
    }
}