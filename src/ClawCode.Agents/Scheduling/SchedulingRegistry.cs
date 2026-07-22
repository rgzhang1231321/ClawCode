using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Threading;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;

namespace ClawCode.Agents.Scheduling;

/// <summary>
/// 调度子系统中心注册表:持有 cron jobs / wakeups / monitors 三类任务。
/// 由单 PeriodicTimer loop 每秒 tick 检查并触发到期项。
/// IAsyncDisposable:BuiltHost.DisposeAsync 负责释放,关闭时取消所有 monitor 子进程 + 持久化 cron 表。
/// </summary>
public sealed class SchedulingRegistry : IAsyncDisposable
{
    private readonly SchedulingConfig _config;
    // Phase 6:non-readonly + Volatile.Read/SetInjector 用 Interlocked.Exchange --
    //   BuildAsync 先用 NullAgentInjector 起跑(避免 chatLoop/writer 还没建出来时 tick 抢跑),
    //   宿主 TUI/IPC 在 chatLoop / writer 装配完后调 SetInjector 把真实注入器塞进来。
    //   极小竞态:SetInjector 之前那一两次 tick 用 NullInjector -> 该次 fire 被吞,下一次 tick 用新注入器。
    //   对 cron(分钟级)/wakeup(秒级)可接受,不加锁简化。
    private IAgentInjector _injector;
    private readonly IFrameworkTrace? _trace;
    private readonly CronPersistenceStore? _persistence;
    // Phase 15:wakeup / monitor 持久化 -- 可选,null 时不持久化,跟 cron store 一致
    private readonly WakeupPersistenceStore? _wakeupPersistence;
    private readonly MonitorPersistenceStore? _monitorPersistence;

    private readonly ConcurrentDictionary<string, CronJob> _cronJobs = new();
    private readonly ConcurrentDictionary<string, WakeupJob> _wakeups = new();
    private readonly ConcurrentDictionary<string, MonitorJob> _monitors = new();

    private readonly PeriodicTimer _tickTimer;
    private readonly CancellationTokenSource _loopCts = new();
    private Task? _loopTask;
    private bool _disposed;

    // Phase 9:TimeZoneInfo 解析缓存(FindSystemTimeZoneById 有 IO/查表开销,避免每次 tick 重复解析)。
    //   跨实例共享(static)—— TimeZoneInfo 不可变,线程安全。
    private static readonly ConcurrentDictionary<string, TimeZoneInfo> s_tzCache = new();

    public SchedulingRegistry(
        SchedulingConfig config,
        IAgentInjector? injector = null,
        IFrameworkTrace? trace = null,
        CronPersistenceStore? persistence = null,
        WakeupPersistenceStore? wakeupPersistence = null,
        MonitorPersistenceStore? monitorPersistence = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _injector = injector ?? NullAgentInjector.Instance;
        _trace = trace;
        _persistence = persistence;
        _wakeupPersistence = wakeupPersistence;
        _monitorPersistence = monitorPersistence;
        _tickTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Phase 6:运行期替换 injector -- 宿主(TUI/IPC)在 BuildAsync 后调一次。
    /// 用 Interlocked.Exchange 保证 TickAsync 跨线程读到一致引用。
    /// null -> 兜底到 NullAgentInjector.Instance(避免 TickAsync NRE)。
    /// </summary>
    /// <remarks>
    /// 设计动机:BuildAsync 必须先 Start SchedulingRegistry(让 cron 持久化加载 + 工具注册走通),
    /// 但此时 TUI 的 ChatLoop / IPC 的 IpcProtocolWriter 还没建出来,无法传 injector 进 ctor。
    /// 所以宿主走"先 null 起跑,后 SetInjector 注入"两阶段装配。
    /// </remarks>
    public void SetInjector(IAgentInjector? injector)
    {
        Interlocked.Exchange(ref _injector, injector ?? NullAgentInjector.Instance);
    }

    public int CronCount => _cronJobs.Count;
    public int WakeupCount => _wakeups.Count;
    public int MonitorCount => _monitors.Count;

    // ==================== Cron ====================

    /// <summary>
    /// 添加 cron job。返回 (id, nextFireAt) 或 null(error 不为空)。
    /// 同步分配 id + 计算 NextFireAt + 同步持久化(避免 race)。
    /// </summary>
    public bool TryAddCron(
        string cron,
        string description,
        string prompt,
        string timezone,
        bool oneShot,
        out string? id,
        out DateTimeOffset? nextFireAt,
        out string? error)
    {
        id = null;
        nextFireAt = null;
        error = null;

        if (_cronJobs.Count >= _config.MaxJobs)
        {
            error = $"MaxJobs ({_config.MaxJobs}) reached";
            return false;
        }

        if (!CronExpression.TryParse(cron, out var expr, out var parseErr))
        {
            error = parseErr;
            return false;
        }

        // Phase 9:resolve timezone —— job.Timezone 留空 -> 用 _config.DefaultTimezone(默认北京时间)。
        //   注册期校验一次 IANA id 合法性,避免每次 tick 再解析;非法直接拒绝。
        var effectiveTimezone = string.IsNullOrWhiteSpace(timezone) ? _config.DefaultTimezone : timezone;
        TimeZoneInfo tz;
        try
        {
            tz = s_tzCache.GetOrAdd(effectiveTimezone, TimeZoneInfo.FindSystemTimeZoneById);
        }
        catch (TimeZoneNotFoundException)
        {
            error = $"Unknown timezone '{effectiveTimezone}' (IANA id expected, e.g. 'Asia/Shanghai', 'UTC')";
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            error = $"Invalid timezone '{effectiveTimezone}'";
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        // 首次 NextFireAt 也按 tz 算,保证与 tick 里的换算一致
        var next = CronTimezoneShifter.GetNextOccurrenceInTimezone(expr!.Schedule, now, tz);
        var newId = GenerateId("cron");
        var job = new CronJob(newId, expr, cron, description, prompt, effectiveTimezone, oneShot, now, next);

        if (!_cronJobs.TryAdd(newId, job))
        {
            error = "id conflict";
            return false;
        }

        id = newId;
        nextFireAt = next;

        // Phase 14:publish trace -- 用户加 cron 是关键决策点,TracePanel 可见
        //   decision 命名跟现有约定对齐(点分路径):scheduling.cron.add
        //   outcome 返 id 而不是 success -- LLM 回放时直接知道哪个 cron 被加
        PublishSchedulingDecision(
            decision: "scheduling.cron.add",
            context: $"cron={cron} tz={effectiveTimezone} prompt={Truncate(prompt, 40)}",
            outcome: $"id={newId}");

        // 异步持久化(fire-and-forget)
        _ = _persistence?.SaveAsync(_cronJobs.Values);
        // Phase 17:扫 prompt 看有没有 "Load skill X" 引用,有就发 trace
        PublishSkillReferences("cron", newId, prompt);
        return true;
    }

    public bool TryRemoveCron(string id, out string? error)
    {
        if (!_cronJobs.TryRemove(id, out _))
        {
            error = $"Unknown cron id: {id}";
            PublishSchedulingDecision(
                decision: "scheduling.cron.remove",
                context: $"id={id}",
                outcome: $"error={error}");
            return false;
        }
        error = null;
        PublishSchedulingDecision(
            decision: "scheduling.cron.remove",
            context: $"id={id}",
            outcome: "ok");
        _ = _persistence?.SaveAsync(_cronJobs.Values);
        return true;
    }

    public bool TryGetCron(string id, out CronInfo? info)
    {
        if (!_cronJobs.TryGetValue(id, out var job))
        {
            info = null;
            return false;
        }
        info = SnapshotCron(job);
        return true;
    }

    public IReadOnlyList<CronInfo> ListCrons(string? filter = null)
    {
        var list = new List<CronInfo>();
        foreach (var job in _cronJobs.Values)
        {
            // filter: "active" (default) = scheduled only; "all" = any status
            var info = SnapshotCron(job);
            if (filter == "active" && info.Status != CronJobStatus.Scheduled)
                continue;
            list.Add(info);
        }
        // 排序:NextFireAt asc
        list.Sort((a, b) => a.NextFireAt.CompareTo(b.NextFireAt));
        return list;
    }

    private static CronInfo SnapshotCron(CronJob job)
    {
        lock (job.Lock)
        {
            return new CronInfo(
                Id: job.Id,
                Cron: job.Cron,
                Description: job.Description,
                Prompt: job.Prompt,
                Timezone: job.Timezone,
                OneShot: job.OneShot,
                CreatedAt: job.CreatedAt,
                LastFiredAt: job.LastFiredAt,
                NextFireAt: job.NextFireAt,
                FireCount: job.FireCount,
                Status: job.Status);
        }
    }

    // ==================== Wakeup ====================

    public bool TryAddWakeup(
        DateTimeOffset fireAt,
        string prompt,
        string description,
        out string? id,
        out string? error)
    {
        id = null;
        error = null;

        var now = DateTimeOffset.UtcNow;
        var leadMs = (fireAt - now).TotalMilliseconds;
        if (leadMs < 0)
        {
            error = "FireAt must be in the future";
            return false;
        }
        if (leadMs > _config.MaxWakeupLeadTimeMs)
        {
            error = $"FireAt exceeds MaxWakeupLeadTimeMs ({_config.MaxWakeupLeadTimeMs}ms)";
            return false;
        }

        if (_wakeups.Count + _cronJobs.Count >= _config.MaxJobs)
        {
            error = $"MaxJobs ({_config.MaxJobs}) reached";
            return false;
        }

        var newId = GenerateId("wakeup");
        var job = new WakeupJob(newId, prompt, description, fireAt, now);
        if (!_wakeups.TryAdd(newId, job))
        {
            error = "id conflict";
            return false;
        }
        id = newId;
        // Phase 15:异步持久化(fire-and-forget)
        _ = _wakeupPersistence?.SaveAsync(_wakeups.Values);
        PublishSchedulingDecision(
            decision: "scheduling.wakeup.add",
            context: $"fireAt={fireAt:O} prompt={Truncate(prompt, 40)}",
            outcome: $"id={newId}");
        // Phase 17:扫 prompt 看有没有 "Load skill X" 引用,有就发 trace
        PublishSkillReferences("wakeup", newId, prompt);
        return true;
    }

    public bool TryRemoveWakeup(string id, out string? error)
    {
        if (!_wakeups.TryRemove(id, out _))
        {
            error = $"Unknown wakeup id: {id}";
            PublishSchedulingDecision(
                decision: "scheduling.wakeup.remove",
                context: $"id={id}",
                outcome: $"error={error}");
            return false;
        }
        error = null;
        // Phase 15:持久化更新
        _ = _wakeupPersistence?.SaveAsync(_wakeups.Values);
        PublishSchedulingDecision(
            decision: "scheduling.wakeup.remove",
            context: $"id={id}",
            outcome: "ok");
        return true;
    }

    public IReadOnlyList<WakeupInfo> ListWakeups()
    {
        var list = new List<WakeupInfo>();
        foreach (var job in _wakeups.Values)
        {
            lock (job.Lock)
            {
                list.Add(new WakeupInfo(
                    Id: job.Id,
                    Prompt: job.Prompt,
                    Description: job.Description,
                    FireAt: job.FireAt,
                    CreatedAt: job.CreatedAt,
                    FiredAt: job.FiredAt,
                    Status: job.Status));
            }
        }
        list.Sort((a, b) => a.FireAt.CompareTo(b.FireAt));
        return list;
    }

    // ==================== Monitor ====================

    /// <summary>
    /// 注册一个 monitor job(由 tool 创建并运行)。Registry 只持有引用 + 5min 后清理已完成项。
    /// 使用原子 TryAdd 避免静默覆盖同 id 的旧 job(调用方在 id 冲突时应重试生成新 id)。
    /// </summary>
    /// <returns>成功注册返回 true;若 id 已存在返回 false(不覆盖旧 job)。</returns>
    public bool AddMonitor(MonitorJob job)
    {
        if (!_monitors.TryAdd(job.Id, job))
        {
            // id 冲突:不覆盖旧 job,告知调用方
            PublishSchedulingDecision(
                decision: "scheduling.monitor.add",
                context: $"command={Truncate(job.Command, 60)} pattern={job.Pattern ?? "(none)"} bg={job.Background}",
                outcome: $"id-conflict id={job.Id}");
            return false;
        }
        // Phase 16:订阅通知事件 -> 通过 IAgentInjector 主动推送给 agent
        //   重要:订阅必须在 TryAdd 之后,这样 id 冲突的 job 不会订阅泄露
        //   late-bind injector:不在 AddMonitor 时 capture 引用,而是 fire 时再
        //   Volatile.Read(ref _injector),跟 TickAsync 一样支持 SetInjector 热替换
        job.OnMatched += () =>
        {
            var inj = Volatile.Read(ref _injector);
            FireMonitorMatchAsync(job, inj);
        };
        job.OnCompleted += () =>
        {
            var inj = Volatile.Read(ref _injector);
            FireMonitorCompletedAsync(job, inj);
        };
        // Phase 15:持久化新 monitor
        _ = _monitorPersistence?.SaveAsync(_monitors.Values);
        PublishSchedulingDecision(
            decision: "scheduling.monitor.add",
            context: $"command={Truncate(job.Command, 60)} pattern={job.Pattern ?? "(none)"} bg={job.Background}",
            outcome: $"id={job.Id}");
        return true;
    }

    /// <summary>
    /// Phase 16:命中即推 monitor_match。Volatile.Read 守护,只推一次
    /// (MatchFound 字段本身在 MonitorJob.FireMatchIfFirst 已 lock 守护,这里是双保险)。
    /// </summary>
    private void FireMonitorMatchAsync(MonitorJob job, IAgentInjector injector)
    {
        if (job.Pattern is null) return;  // 没 pattern 不会触发,防御性
        var matchedLine = job.GetSnapshot();
        // 抓取匹配行(从 buffer 末尾回看,避免截断太长)
        var lastNewline = matchedLine.LastIndexOf('\n', Math.Max(0, matchedLine.Length - 2));
        var line = lastNewline >= 0
            ? matchedLine[(lastNewline + 1)..].TrimEnd('\r')
            : matchedLine.TrimEnd('\r');
        if (line.Length > 200) line = line[..200] + "…";
        _ = SafeInjectAsync(injector,
            $"[Monitor match] id={job.Id} pattern={job.Pattern}\n{line}",
            "monitor_match", job.Id);
    }

    /// <summary>
    /// Phase 16:进程退出推 monitor_done -- 含完整 output + 状态/退出码/命中标志/字符数
    /// (注入内容大,但 monitor_done 是 one-shot,LLM 不需要轮询就能拿到全貌)
    /// </summary>
    private void FireMonitorCompletedAsync(MonitorJob job, IAgentInjector injector)
    {
        string status;
        int exitCode;
        bool matched;
        int chars;
        lock (job.Lock)
        {
            status = job.Status;
            exitCode = job.ExitCode ?? -1;
            matched = job.MatchFound;
            chars = job.CharCount;
        }
        var output = job.GetSnapshot();
        // 输出截断(避免极大 buffer 撑爆 trace event) -- 1MB cap 已经在 MonitorJob 里,
        //   这里再截到 8KB 给 LLM 阅读友好
        const int maxOutputChars = 8192;
        if (output.Length > maxOutputChars)
        {
            output = output[..maxOutputChars] + $"\n... [truncated, total chars={chars}]";
        }
        _ = SafeInjectAsync(injector,
            $"[Monitor done] id={job.Id} status={status} exit={exitCode} matched={matched} chars={chars}\n{output}",
            "monitor_done", job.Id);
    }

    /// <summary>Phase 16:injector 调用统一 try/catch 包装 -- 注入失败不抛、不影响调用方</summary>
    private static async Task SafeInjectAsync(IAgentInjector injector, string prompt, string kind, string sourceId)
    {
        try
        {
            await injector.InjectAsync(prompt, kind, sourceId, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 吞掉:injector 内部可能 throw(IPC 断连 / TUI ChatLoop 已退出);
            //   通知钩子不能因为这个挂掉后续 monitor 流程
        }
    }

    public MonitorJob? GetMonitor(string id)
    {
        return _monitors.TryGetValue(id, out var job) ? job : null;
    }

    /// <summary>
    /// 公开查询接口(供 Monitor 工具 background 轮询):拍一份 info + 当前 output 快照。
    /// runTaskCompleted 给出 RunProcessAsync 是否已经走到终态(给 LLM 一个明确的"无需再 poll"信号)。
    /// </summary>
    /// <returns>id 不存在时 info=null(同 SubagentTaskRegistry.TryGet 语义)。</returns>
    internal bool TryGetMonitorSnapshot(
        string id,
        out MonitorInfo? info,
        out string output,
        out bool runTaskCompleted)
    {
        info = null;
        output = string.Empty;
        runTaskCompleted = false;
        if (!_monitors.TryGetValue(id, out var job) || job is null)
        {
            return false;
        }
        info = SnapshotMonitor(job);
        // 单独读 output 缓冲:不持 lock(MonitorJob.GetSnapshot 内部 lock)
        output = job.GetSnapshot();
        runTaskCompleted = job.RunTask?.IsCompleted ?? false;
        return true;
    }

    /// <summary>
    /// 把 monitor job 标记为"调用方已取消"。仅用于 Monitor 工具 background 路径上
    /// 用户主动 Cancel —— 触发 RunProcessAsync 的内部 cancel,自然到期判定走 RunProcessAsync 自身逻辑。
    /// </summary>
    internal void CancelMonitor(string id)
    {
        if (!_monitors.TryGetValue(id, out var job) || job is null)
        {
            PublishSchedulingDecision(
                decision: "scheduling.monitor.cancel",
                context: $"id={id}",
                outcome: "not-found");
            return;
        }
        try { job.Cts.Cancel(); } catch (ObjectDisposedException) { }
        PublishSchedulingDecision(
            decision: "scheduling.monitor.cancel",
            context: $"id={id}",
            outcome: "ok");
    }

    public bool TryRemoveMonitor(string id, out string? error)
    {
        if (!_monitors.TryRemove(id, out var job))
        {
            error = $"Unknown monitor id: {id}";
            PublishSchedulingDecision(
                decision: "scheduling.monitor.remove",
                context: $"id={id}",
                outcome: $"error={error}");
            return false;
        }
        error = null;
        // 先 Cancel 让 RunTask 收到 OperationCanceledException,再 Dispose 释放 Cts
        // 顺序参照 SubagentTaskRegistry.DisposeAllAsync
        try { job.Cts.Cancel(); } catch (ObjectDisposedException) { }
        try { job.Dispose(); } catch (ObjectDisposedException) { }
        // Phase 15:持久化更新
        _ = _monitorPersistence?.SaveAsync(_monitors.Values);
        PublishSchedulingDecision(
            decision: "scheduling.monitor.remove",
            context: $"id={id}",
            outcome: "ok");
        return true;
    }

    public IReadOnlyList<MonitorInfo> ListMonitors()
    {
        var list = new List<MonitorInfo>();
        foreach (var job in _monitors.Values)
        {
            list.Add(SnapshotMonitor(job));
        }
        list.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));  // desc
        return list;
    }

    private static MonitorInfo SnapshotMonitor(MonitorJob job)
    {
        lock (job.Lock)
        {
            return new MonitorInfo(
                Id: job.Id,
                Command: job.Command,
                Pattern: job.Pattern,
                DurationMs: job.DurationMs,
                WorkingDirectory: job.WorkingDirectory,
                Background: job.Background,
                CreatedAt: job.CreatedAt,
                StartedAt: job.StartedAt,
                CompletedAt: job.CompletedAt,
                Status: job.Status,
                ExitCode: job.ExitCode,
                MatchFound: job.MatchFound,
                CharCount: job.CharCount,    // 直接读字段(已在 lock 内,不需要 GetCharCount)
                Overflowed: job.Overflowed);
        }
    }

    // ==================== Lifecycle ====================

    public async Task LoadAsync(CancellationToken ct = default)
    {
        // Phase 15:三路持久化并行加载(cron / wakeup / monitor 互不依赖,可并发)
        //   任一失败不阻断其他(各自 try/catch 兜底返空),降级继续跑
        var cronTask = _persistence?.LoadAsync(ct) ?? Task.FromResult<IReadOnlyList<CronJob>>(Array.Empty<CronJob>());
        var wakeupTask = _wakeupPersistence?.LoadAsync(ct) ?? Task.FromResult<IReadOnlyList<WakeupJob>>(Array.Empty<WakeupJob>());
        var monitorTask = _monitorPersistence?.LoadAsync(ct) ?? Task.FromResult<IReadOnlyList<MonitorJob>>(Array.Empty<MonitorJob>());

        // 并发等 + 各自降级处理(失败不挂 LoadAsync)
        var crons = await SafeLoadAsync("cron", cronTask).ConfigureAwait(false);
        var wakeups = await SafeLoadAsync("wakeup", wakeupTask).ConfigureAwait(false);
        var monitors = await SafeLoadAsync("monitor", monitorTask).ConfigureAwait(false);

        foreach (var job in crons) _cronJobs[job.Id] = job;
        foreach (var job in wakeups) _wakeups[job.Id] = job;
        foreach (var job in monitors)
        {
            // Phase 15:加载回来的 monitor 是历史记录(Process/RunTask/Cts 已不存在),
            //   TryAdd 不会失败(空 registry 加载阶段),直接 Put 不走 AddMonitor 的 trace
            _monitors[job.Id] = job;
        }
    }

    private static async Task<IReadOnlyList<T>> SafeLoadAsync<T>(string kind, Task<IReadOnlyList<T>> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Scheduling] {kind} 加载失败,降级到空: {ex.Message}");
            return Array.Empty<T>();
        }
    }

    /// <summary>
    /// 启动后台 tick loop。单 PeriodicTimer 驱动 cron/wakeup/monitor 三种检查。
    /// </summary>
    public void Start()
    {
        if (_loopTask is not null) return;
        _loopTask = Task.Run(async () =>
        {
            try
            {
                while (await _tickTimer.WaitForNextTickAsync(_loopCts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await TickAsync(_loopCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_loopCts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        // 单次 tick 失败不能挂 loop
                        Console.Error.WriteLine($"[Scheduling] tick error: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (_loopCts.IsCancellationRequested)
            {
                // 正常退出
            }
            catch (ObjectDisposedException)
            {
                // timer 或 cts 在 shutdown 时被 dispose,正常退出
            }
        }, _loopCts.Token);
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        // Phase 6:Volatile.Read 保证读到 SetInjector 最新写入的引用
        //   (Interlocked.Exchange 在另一线程写入后,本线程 Volatile.Read 能看到)。
        var injector = Volatile.Read(ref _injector);

        // 1) 处理 wakeup(优先,简单,one-shot)
        foreach (var wakeup in _wakeups.Values.ToList())
        {
            bool shouldFire = false;
            lock (wakeup.Lock)
            {
                if (wakeup.Status == WakeupJobStatus.Scheduled && wakeup.FireAt <= now)
                {
                    wakeup.Status = WakeupJobStatus.Fired;
                    wakeup.FiredAt = now;
                    shouldFire = true;
                }
            }
            if (shouldFire)
            {
                // Phase 14:publish trace BEFORE injector.InjectAsync -- 即使 inject 抛
                //   (TUI/IPC injector 内部可能 NRE 之类),fire 决策本身已发生,trace 应保留
                PublishSchedulingDecision(
                    decision: "scheduling.wakeup.fire",
                    context: $"id={wakeup.Id} prompt={Truncate(wakeup.Prompt, 40)}",
                    outcome: "injected");
                await injector.InjectAsync(wakeup.Prompt, "wakeup", wakeup.Id, ct).ConfigureAwait(false);
                _wakeups.TryRemove(wakeup.Id, out _);  // one-shot,fire 后删除
            }
        }

        // 2) 处理 cron
        foreach (var cron in _cronJobs.Values.ToList())
        {
            bool shouldFire = false;
            lock (cron.Lock)
            {
                if (cron.Status != CronJobStatus.Scheduled) continue;
                if (cron.NextFireAt > now) continue;

                cron.LastFiredAt = now;
                cron.FireCount++;
                shouldFire = true;

                if (cron.OneShot)
                {
                    cron.Status = CronJobStatus.Expired;
                }
                else
                {
                    // Phase 9:用 cron job 自己的 Timezone(或 config.DefaultTimezone)算下次触发
                    var tz = ResolveTimezone(cron);
                    cron.NextFireAt = CronTimezoneShifter.GetNextOccurrenceInTimezone(cron.Expression.Schedule, now, tz);
                }
            }
            if (shouldFire)
            {
                // Phase 14:publish trace BEFORE injector.InjectAsync -- 同 wakeup.fire 语义
                PublishSchedulingDecision(
                    decision: "scheduling.cron.fire",
                    context: $"id={cron.Id} prompt={Truncate(cron.Prompt, 40)}",
                    outcome: "injected");
                await injector.InjectAsync(cron.Prompt, "cron", cron.Id, ct).ConfigureAwait(false);
                // 持久化更新后的状态
                _ = _persistence?.SaveAsync(_cronJobs.Values);
            }
        }

        // 3) 清理已完成的 monitor(>5min)
        foreach (var mon in _monitors.Values.ToList())
        {
            DateTimeOffset? completedAt = null;
            lock (mon.Lock)
            {
                if (mon.CompletedAt is not null) completedAt = mon.CompletedAt;
            }
            if (completedAt is not null && now - completedAt.Value > TimeSpan.FromMinutes(5))
            {
                if (_monitors.TryRemove(mon.Id, out _))
                {
                    try { mon.Dispose(); } catch (ObjectDisposedException) { }
                    // Phase 15:清理时也存盘,避免离 session 期间文件状态陈旧
                    _ = _monitorPersistence?.SaveAsync(_monitors.Values);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        // 1) 取消 loop
        try { _loopCts.Cancel(); } catch (ObjectDisposedException) { }
        _tickTimer.Dispose();

        // 2) 等 loop 退出
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Scheduling] loop exit error: {ex.Message}");
            }
        }
        _loopCts.Dispose();

        // 3) 取消并释放所有 monitor
        foreach (var mon in _monitors.Values)
        {
            try { mon.Cts.Cancel(); } catch (ObjectDisposedException) { }
            try { mon.Dispose(); } catch (ObjectDisposedException) { }
        }

        // 4) 持久化 cron(可能含 status 变化)并释放 store
        if (_persistence is not null)
        {
            await _persistence.SaveAsync(_cronJobs.Values).ConfigureAwait(false);
            _persistence.Dispose();
        }
        // Phase 15:wakeup + monitor 持久化 -- shutdown 落盘 + 释放 store
        if (_wakeupPersistence is not null)
        {
            await _wakeupPersistence.SaveAsync(_wakeups.Values).ConfigureAwait(false);
            _wakeupPersistence.Dispose();
        }
        if (_monitorPersistence is not null)
        {
            await _monitorPersistence.SaveAsync(_monitors.Values).ConfigureAwait(false);
            _monitorPersistence.Dispose();
        }
    }

    // ==================== Helpers ====================

    private static readonly char[] s_base36 = "0123456789abcdefghijklmnopqrstuvwxyz".ToCharArray();
    private static readonly Random s_rng = new();
    private static readonly object s_rngLock = new();

    // Phase 17:从 prompt 文本里抠出 "Load skill <name>" 引用 --
    //   不校验 skill 是否真存在(LLM 调 LoadSkill 时会失败),只用于 trace 可观测性
    //   匹配:大小写不敏感,允许中文/英文/数字/连字符/下划线
    private static readonly Regex s_skillRefRegex = new(
        @"\bLoad\s+skill\s+([A-Za-z0-9_.\-]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Phase 17:从 prompt 里抠出所有 "Load skill X" 引用,逐个发 trace 事件
    /// `scheduling.skill.reference`。命中不到时不发任何事件。
    /// </summary>
    private void PublishSkillReferences(string kind, string id, string prompt)
    {
        if (_trace is null || string.IsNullOrEmpty(prompt)) return;
        var matches = s_skillRefRegex.Matches(prompt);
        if (matches.Count == 0) return;
        foreach (Match m in matches)
        {
            PublishSchedulingDecision(
                decision: "scheduling.skill.reference",
                context: $"kind={kind} id={id} skillName={m.Groups[1].Value}",
                outcome: "referenced");
        }
    }

    private static string GenerateId(string prefix)
    {
        char[] chars = new char[6];
        lock (s_rngLock)
        {
            for (int i = 0; i < 6; i++)
                chars[i] = s_base36[s_rng.Next(36)];
        }
        return $"{prefix}-{new string(chars)}";
    }

    /// <summary>
    /// Phase 9:按 job.Timezone(留空 -> _config.DefaultTimezone)解析 TimeZoneInfo,走 s_tzCache 缓存。
    /// 注册期已校验过合法性,这里理论上不会抛;万一持久化文件带了非法 tz,兜底到 UTC 不挂 tick。
    /// </summary>
    private TimeZoneInfo ResolveTimezone(CronJob job)
    {
        var id = string.IsNullOrWhiteSpace(job.Timezone) ? _config.DefaultTimezone : job.Timezone;
        try
        {
            return s_tzCache.GetOrAdd(id, TimeZoneInfo.FindSystemTimeZoneById);
        }
        catch (Exception)
        {
            // 非法 tz(理论上注册期已拦截)-> 兜底 UTC,避免 tick 抛异常挂 loop
            return TimeZoneInfo.Utc;
        }
    }

    // ==================== Phase 14: trace 钩子 ====================

    /// <summary>
    /// 发送调度决策 trace 事件 -- 复用 FrameworkEvent.DecisionRecorded,IpcLoop.ToTraceEvent
    /// 已映射到 IPC decision_recorded 类型,TracePanel 也走 DecisionRecorded 渲染分支。
    ///   fire-and-forget:tick loop 不应被 trace 背压阻塞;_trace 为 null 时(测试场景)直接 no-op。
    /// </summary>
    private void PublishSchedulingDecision(string decision, string context, string outcome)
    {
        if (_trace is null) return;
        // 不传 ct:即使 SchedulingRegistry 已 Dispose,fire trace 也应尽量送出去
        _ = _trace.PublishAsync(
            new FrameworkEvent.DecisionRecorded(
                Decision: decision,
                Context: context,
                Outcome: outcome,
                DurationMs: 0),
            CancellationToken.None);
    }

    /// <summary>截断超长 prompt 用于 trace context -- 避免 buffer 上下文过大。</summary>
    private static string Truncate(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return s ?? string.Empty;
        return s.Length <= maxLen ? s : s.Substring(0, maxLen) + "…";
    }
}