using ClawCode.Agents.Subagent;
using ClawCode.Core.Subagent;
using Microsoft.Extensions.AI;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// SubagentLaunch 工具 -- 异步派发只读 subagent,立即返回 task id,不阻塞主 agent。
    /// 跟 <see cref="SubagentTool"/> 的区别:Subagent 同步阻塞等结果;Launch 立即返回 id,后续用
    /// <see cref="SubagentOutputTool"/> / <see cref="SubagentStatusTool"/> / <see cref="SubagentStopTool"/> 查 / 管。
    /// </summary>
    /// <remarks>
    /// 工作流程:
    ///   1) registry.TryStartLaunch -- 申请 entry(并发槽 +1,超 MaxConcurrent=10 返 null)
    ///   2) entry.Append($"[Launched: id={id}, status=running]\n") -- 启动行写进 buffer
    ///   3) Task.Run(..., RunContinuationsAsynchronously) 派发 -- continuation 不卡线程池
    ///      3.1) linkedCt = CreateLinkedTokenSource(entry.Cts, userCt)
    ///      3.2) handle = factory.CreateReadOnlySubagent(config)
    ///      3.3) registry.MarkRunning(entry)
    ///      3.4) result = await handle.RunAsync(prompt, linkedCt)
    ///      3.5) 把 result.Digest append 到 entry.Buffer(供 SubagentOutput 拉)
    ///      3.6) result.Success ? registry.MarkCompleted : MarkFailed
    ///      3.7) linkedCts.Dispose()
    ///   4) 立即返 "[Launched: id=sub-XXXXXX, status=running, timeout=Xs]"
    ///
    /// 超时:Task.Run continuation 内部 linkedCt 上加 Task.Delay(timeout)
    ///   -- 任一先完成都跑 Task.WhenAny 后续逻辑;timeout 先到则 cts.Cancel() + MarkTimedOut
    ///
    /// 错误处理:
    ///   - description/prompt 空 -> [Error](不进 registry)
    ///   - registry 满返 null -> [Error] MaxConcurrentBackgroundTasks reached
    ///   - Task.Run continuation 内部异常(理论不该发生,RunAsync 已 try/catch) -- MarkFailed 兜底
    /// </remarks>
    public sealed class SubagentLaunchTool
    {
        private readonly SubagentFactory _factory;
        private readonly SubagentTaskRegistry _registry;
        private readonly string? _workspaceRoot;
        private readonly TimeSpan _defaultTimeout;

        public SubagentLaunchTool(SubagentFactory factory, SubagentTaskRegistry registry, string? workspaceRoot = null, TimeSpan? defaultTimeout = null)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _workspaceRoot = workspaceRoot;
            // 默认 5 min -- 后台任务通常更重,比同步版 60s 留更宽裕
            _defaultTimeout = defaultTimeout ?? TimeSpan.FromMinutes(5);
        }

        public static AIFunction Create(SubagentFactory factory, SubagentTaskRegistry registry, string? workspaceRoot = null, TimeSpan? defaultTimeout = null)
        {
            return AIFunctionFactory.Create(
                new SubagentLaunchTool(factory, registry, workspaceRoot, defaultTimeout).RunLaunchAsync,
                name: "SubagentLaunch",
                description: "Launch a read-only subagent in the BACKGROUND and return a task id immediately, WITHOUT waiting for the result. " +
                    "Use ONLY when you need to do other work in parallel with the subagent; for simple 'spawn and wait' use Subagent instead. " +
                    "After launching, poll SubagentOutput(taskId) until complete=true before using the result, or use SubagentStop(taskId) to cancel. " +
                    "Max 10 concurrent background tasks. Default timeout 5 minutes; configurable via timeoutSeconds.");
        }

        [Description("Launch a read-only subagent in the background. Returns task id immediately. " +
            "Use only when you need to do work in parallel with the subagent. " +
            "Poll SubagentOutput(taskId) for results; SubagentStop(taskId) to cancel.")]
        public async Task<string> RunLaunchAsync(
            [Description("Short description for logging/UI/trace. Does not need to be a full instruction.")]
            string description,
            [Description("Full self-contained prompt for the subagent. The subagent has no access to your conversation history.")]
            string prompt,
            [Description("Timeout in seconds. Default 300 (5 min). Clamped to [10, 3600]. On timeout, status becomes 'timed_out'.")]
            int? timeoutSeconds = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(description))
                return "[Error] SubagentLaunch requires a non-empty 'description' argument.";
            if (string.IsNullOrWhiteSpace(prompt))
                return "[Error] SubagentLaunch requires a non-empty 'prompt' argument.";

            // 1) registry 槽申请 -- 并发上限 10
            var entry = _registry.TryStartLaunch(description, prompt);
            if (entry is null)
            {
                return $"[Error] SubagentLaunch refused: {SubagentTaskRegistry.MaxConcurrent} background tasks already running. " +
                       "Use SubagentOutput/Status to check existing tasks or SubagentStop to cancel one before launching another.";
            }

            // 2) Clamp timeout -- 防止 LLM 给 0 或 int.MaxValue
            var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds ?? (int)_defaultTimeout.TotalSeconds, 10, 3600));

            // 3) 启动行写进 buffer -- SubagentOutput 立刻能看到 "[Launched: ...] + 待跑 prompt"
            entry.Append($"[Launched: id={entry.TaskId}]\n[Description: {description}]\n[Status: running, timeout={(int)timeout.TotalSeconds}s]\n\n--- output ---\n");

            // 4) Task.Run 派发 -- continuation 不卡线程池
            //   linkedCt = CreateLinkedTokenSource(entry.Cts, userCt) 让 Stop + 用户 cancel 都能中断
            //   timeoutCts = CancelAfter(timeout) -- 内部 watchdog
            var runCts = CancellationTokenSource.CreateLinkedTokenSource(entry.Cts.Token, cancellationToken);
            try
            {
                runCts.CancelAfter(timeout);
            }
            catch (ObjectDisposedException) { /* race: 用户已在 Stop */ }

            // 拼一个本地 config -- workspaceRoot 透传(Phase 1 修复)
            //   config.Timeout 设为 timeout + 1s,比 runCts.CancelAfter(timeout) 长 1s
            //   理由:让 runCts 总是先触发,这样 SubagentHandle 内部 cts(linked from runCts.Token)被
            //   外部 token 取消,走 cancelled 分支返回 Success=false -- Launch tool continuation 看到
            //   runCts.IsCancellationRequested=true 但 entry.Cts 没动,正确翻 MarkTimedOut
            //   如果两 cts 同时触发竞态,handle 自己的 CancelAfter 可能先动 -> runCts 没动 ->
            //   Launch tool 错走 MarkFailed。+1s 缓冲消除这个竞态
            var config = new SubagentConfig(
                WorkspaceRoot: _workspaceRoot ?? string.Empty,
                MaxIterations: SubagentFactory.DefaultMaxIterations,
                Timeout: timeout + TimeSpan.FromSeconds(1),
                Name: entry.TaskId);  // 用 task id 当 Name,trace panel 上能对应

            // fire-and-forget -- 不 await,但用 continuation 兜底状态
            // 注:不传 TaskCreationOptions -- Task.Run 默认 DenyChildAttach,continuation 跑在 threadpool 不卡 LLM 工具调用线程。
            //   RunContinuationsAsynchronously 在 Task.Factory.StartNew 才有 4 参重载,过度设计 -- 这里不需要。
            _ = Task.Run(async () =>
            {
                SubagentResult? result = null;
                try
                {
                    _registry.MarkRunning(entry);
                    var handle = _factory.CreateReadOnlySubagent(config);
                    result = await handle.RunAsync(prompt, runCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (runCts.IsCancellationRequested)
                {
                    // 用户 Stop 或 timeout 触发 cts.Cancel
                    //   区分:Stop 会让 entry.Cts.IsCancellationRequested = true;timeout 让 runCts.IsCancellationRequested = true 但 entry.Cts 没动
                    if (entry.Cts.IsCancellationRequested)
                    {
                        _registry.MarkCancelled(entry.TaskId);
                        entry.Append($"\n\n[Cancelled: user stopped]\n");
                    }
                    else
                    {
                        _registry.MarkTimedOut(entry);
                        entry.Append($"\n\n[TimedOut: exceeded {timeout.TotalSeconds:F0}s]\n");
                    }
                    return;
                }
                catch (Exception ex)
                {
                    _registry.MarkFailed(entry);
                    entry.Append($"\n\n[Failed: {ex.GetType().Name}: {ex.Message}]\n");
                    return;
                }
                finally
                {
                    runCts.Dispose();
                }

                // 正常完成 -- append digest + 翻状态
                if (result is not null)
                {
                    entry.Append($"\n\n--- result ---\n{result.Digest}\n");
                    if (result.Success)
                    {
                        _registry.MarkCompleted(entry, result.Iterations);
                        entry.Append($"[Iterations: {result.Iterations}, Elapsed: {(int)result.Elapsed.TotalMilliseconds}ms]\n");
                    }
                    else
                    {
                        // SubagentHandle 把 OCE 内部吃成 Success=false 的 SubagentResult -- 这里要区分:
                        //   - entry.Cts.IsCancellationRequested = 用户 Stop -> MarkCancelled
                        //   - runCts.IsCancellationRequested = timeout(用户 ct 没动)-> MarkTimedOut
                        //   - 其他 = 子 agent 自己跑挂了 -> MarkFailed
                        if (entry.Cts.IsCancellationRequested)
                        {
                            _registry.MarkCancelled(entry.TaskId);
                            entry.Append("[Cancelled: user stopped]\n");
                        }
                        else if (runCts.IsCancellationRequested)
                        {
                            _registry.MarkTimedOut(entry);
                            entry.Append($"[TimedOut: exceeded {timeout.TotalSeconds:F0}s]\n");
                        }
                        else
                        {
                            _registry.MarkFailed(entry);
                            entry.Append("[Failed: subagent returned Success=false]\n");
                        }
                    }
                }
            // 注释掉:options 参数让 Task.Run 重载匹配错。Task.Run 默认行为已足够。
            });

            // 5) 立即返 -- 给主 agent 看 task id
            return $"[Launched: id={entry.TaskId}, status=running, timeout={(int)timeout.TotalSeconds}s]";
        }
    }
}
