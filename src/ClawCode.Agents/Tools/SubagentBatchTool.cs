using ClawCode.Agents.Subagent;
using ClawCode.Core.Subagent;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// SubagentBatch 工具 —— 主 agent 显式批量派发 N 个只读子 agent 并发跑。
    /// 跟 <see cref="SubagentTool"/> 的差异:SubagentTool 一次一个串行;SubagentBatch 一次最多 5 个并发,
    /// 用 Task.WhenAll 等所有子 agent 跑完,把每个的 digest 拼成一份报告返回。
    /// </summary>
    /// <remarks>
    /// 设计动机:
    ///   主 agent 经常需要"同时探 N 个独立维度"(读 3 个文件 / 找 callers + TODO + 类型定义)。
    ///   串行 Subagent 工具要 N × 单 agent 耗时;SubagentBatch 把它们并发跑,总耗时 ≈ max(单个耗时)。
    ///   限流(MaxConcurrency=3)防止一次起 5 个子 agent 把 LLM 限速打满。
    ///
    /// 不在 DefaultTools.CreateReadOnlyToolSet:
    ///   子 agent 工具白名单只列 Read / Glob / Grep / Explore —— 不让子 agent 嵌套派生子 agent
    ///   (递归派生会让 trace panel 不可读,且没有真实业务价值)。
    ///
    /// 限流策略:
    ///   SemaphoreSlim(initialCount=MaxConcurrency=3)。每个 lambda await sem.WaitAsync,
    ///   finally sem.Release。MaxBatchSize=5,MaxConcurrency=3 → 5 个任务里有 2 个会排队等。
    ///   排队时不占 LLM 配额,只占一个 await。
    ///
    /// 子 agent 命名:
    ///   每个 SubagentConfig 传 Name: $"Subagent-{idx+1}/{total}",trace 面板能区分并发跑的几个。
    ///   单个 SubagentTool 不传 Name → 走默认 "Subagent"(跟 Phase 18 行为一致)。
    ///
    /// 失败处理:
    ///   - SubagentHandle.RunAsync 内部已 try/catch,异常包成 SubagentResult(Success=false) 返回
    ///   - lambda 内层再 try/catch 兜底(factory 抛 / RunAsync 异常逃出的极端情况)
    ///   - 任意子 agent 失败不影响其他 —— Task.WhenAll 等所有跑完,失败段照样拼进报告
    ///   - 外层方法体 try/catch 兜底 FormatBatchResult / Select 抛异常(理论不该发生)
    /// </remarks>
    public sealed class SubagentBatchTool
    {
        /// <summary>单次批量派发上限。&gt;5 会拒绝并要求 LLM 拆批。</summary>
        public const int MaxBatchSize = 5;

        /// <summary>并发上限。&lt;MaxBatchSize 让多余任务排队等(防止 LLM 限速)。</summary>
        public const int MaxConcurrency = 3;

        private readonly SubagentFactory _factory;
        private readonly TimeSpan? _defaultTimeout;
        // Phase 1(async upgrade):workspaceRoot 透传 -- 跟 SubagentTool 同款修复(之前硬编码 string.Empty)
        private readonly string? _workspaceRoot;

        public SubagentBatchTool(SubagentFactory factory, TimeSpan? defaultTimeout = null, string? workspaceRoot = null)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _defaultTimeout = defaultTimeout;
            _workspaceRoot = workspaceRoot;
        }

        /// <summary>
        /// 注册为 M.E.AI 工具的工厂方法。供 Program.cs / 测试用。
        /// 显式传 name="SubagentBatch" —— 跟 SubagentTool 命名一致(都是动词 + 名词风格)。
        /// </summary>
        public static AIFunction Create(SubagentFactory factory, TimeSpan? defaultTimeout = null, string? workspaceRoot = null)
        {
            return AIFunctionFactory.Create(
                new SubagentBatchTool(factory, defaultTimeout, workspaceRoot).RunBatchAsync,
                name: "SubagentBatch",
                description: "Spawn N read-only subagents in parallel via Task.WhenAll and return their digests. " +
                    "Use when you have multiple independent investigation tasks (e.g. read 5 different files, " +
                    "find callers + find TODOs). Max 5 tasks.");
        }

        [Description("List of {description, prompt} tasks. Each runs as an isolated subagent. Max 5.")]
        public async Task<string> RunBatchAsync(
            IReadOnlyList<BatchTask> tasks,
            CancellationToken cancellationToken = default)
        {
            try
            {
                // 1. 参数校验 —— 让 LLM 看到明确报错,不要起一堆空子 agent
                if (tasks is null || tasks.Count == 0)
                    return "[Error] SubagentBatch requires a non-empty 'tasks' array.";
                if (tasks.Count > MaxBatchSize)
                    return $"[Error] SubagentBatch supports at most {MaxBatchSize} tasks, got {tasks.Count}.";
                foreach (var (t, i) in tasks.Select((t, i) => (t, i)))
                {
                    if (string.IsNullOrWhiteSpace(t.Prompt))
                        return $"[Error] SubagentBatch tasks[{i}].prompt is empty.";
                }

                // 2. 限流 + 并发跑(每个子 agent 传唯一 Name)
                using var sem = new SemaphoreSlim(MaxConcurrency);
                var sw = Stopwatch.StartNew();
                int total = tasks.Count;

                // lambda 内层包 try/catch 兜底:factory / RunAsync 异常包成失败 result,不让 Task.WhenAll fault
                //   注意 sem.Release 必须在 finally,不能漏(防 await 被打断后 sem 永远不释放)
                var tasksRunning = tasks.Select(async (task, idx) =>
                {
                    await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var subSw = Stopwatch.StartNew();
                        try
                        {
                            var config = new SubagentConfig(
                                WorkspaceRoot: _workspaceRoot ?? string.Empty,
                                MaxIterations: SubagentFactory.DefaultMaxIterations,
                                Timeout: _defaultTimeout,
                                Name: $"Subagent-{idx + 1}/{total}");
                            var handle = _factory.CreateReadOnlySubagent(config);
                            var result = await handle.RunAsync(task.Prompt, cancellationToken).ConfigureAwait(false);
                            return (Index: idx, Description: task.Description, Result: result);
                        }
                        catch (Exception ex)
                        {
                            // 极端情况(SubagentHandle 内部已 try/catch,这里几乎到不了)
                            //   包成失败 result,让 Task.WhenAll 不 fault,失败段照样拼进报告
                            subSw.Stop();
                            return (Index: idx, Description: task.Description, Result: new SubagentResult(
                                Digest: $"[Subagent failed: {ex.GetType().Name}: {ex.Message}]",
                                Iterations: 0,
                                Elapsed: subSw.Elapsed,
                                Success: false));
                        }
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToArray();

                var results = await Task.WhenAll(tasksRunning).ConfigureAwait(false);
                sw.Stop();

                // 3. 拼结果字符串
                return FormatBatchResult(results, sw.Elapsed);
            }
            catch (Exception ex)
            {
                // 外层兜底(理论不该到这):Select / Task.WhenAll / FormatBatchResult 抛异常
                return $"[Error] SubagentBatch tool failed: {ex.GetType().Name}: {ex.Message}";
            }
        }

        // 拼一份给主 agent 看的批量报告
        //   header: [SubagentBatch: N tasks, X succeeded, Y failed, total elapsed: Zs]
        //   每段:[Subagent idx/total: description] (+ [Failed] 如果失败)
        //        [Iterations: N, Elapsed: Xs]  (失败段只显示 [Failed] [Elapsed: Xs])
        //        空行 + digest + 空行 + "---"
        private static string FormatBatchResult(
            IReadOnlyList<(int Index, string Description, SubagentResult Result)> results,
            TimeSpan totalElapsed)
        {
            var sb = new StringBuilder();
            int total = results.Count;
            int succeeded = results.Count(r => r.Result.Success);
            int failed = total - succeeded;
            sb.AppendLine($"[SubagentBatch: {total} tasks, {succeeded} succeeded, {failed} failed, total elapsed: {totalElapsed.TotalSeconds:F1}s]");

            foreach (var r in results)
            {
                sb.AppendLine();
                if (r.Result.Success)
                {
                    sb.AppendLine($"[Subagent {r.Index + 1}/{total}: {r.Description}]");
                    sb.AppendLine($"[Iterations: {r.Result.Iterations}, Elapsed: {r.Result.Elapsed.TotalSeconds:F1}s]");
                }
                else
                {
                    sb.AppendLine($"[Subagent {r.Index + 1}/{total}: {r.Description}] [Failed] [Elapsed: {r.Result.Elapsed.TotalSeconds:F1}s]");
                }
                sb.AppendLine();
                sb.AppendLine(r.Result.Digest);
                sb.Append("---");
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// SubagentBatch 工具的单个任务单元。description 给主 agent / trace 看的标签,prompt 是子 agent 收到的完整指令。
    /// </summary>
    /// <param name="Description">短描述(日志/UI 用,不需要是完整指令)。</param>
    /// <param name="Prompt">完整自包含 prompt,子 agent 没有主 agent 的对话历史,需要把所有 context 写进 prompt。</param>
    public sealed record BatchTask(string Description, string Prompt);
}
