using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.Orchestration;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClawCode.Agents.Orchestration
{
    /// <summary>
    /// <see cref="IOrchestrator"/> 的 MAF 实现 —— 拿 <see cref="OrchestrationSpec"/> 跑一次
    /// multi-agent workflow,返 <see cref="OrchestrationResult"/>。
    /// </summary>
    /// <remarks>
    /// **Phase 1.2 设计要点**(plan §1.2 全部硬约束):
    ///
    /// 1) **不修改 Core 层** —— 任何拆分需求(如把 <c>AggregationStrategy.Summary</c> 提到上层)
    ///    都在 Agents 层内部消解,不污染 Core record。
    ///
    /// 2) **Workflow 复用 + 并发串行** —— <c>Workflow.cs:149-198</c> 显式说"单 Run 独占 ownership,
    ///    共享 Workflow 实例 OK 但并发 Run 抛 InvalidOperationException"。
    ///    策略:不同 spec kind **不共享** Workflow(参数化 builder 跑过一次会 bind executor);
    ///    同 spec 跑多次**也不共享** —— 每次重新 build + dispose,简单可靠,**避免**并发串行复杂度。
    ///    Phase 1.3+ 真有 perf 需求时再换成"cache 同 spec 的 Workflow + SemaphoreSlim 串行同实例"。
    ///
    /// 3) **执行路径** —— 走 <see cref="InProcessExecution.RunStreamingAsync{TInput}(Workflow, TInput, string?, CancellationToken)"/>
    ///    (实读 <c>InProcessExecution.cs:49</c> 验证)。然后 <see cref="StreamingRun.WatchStreamAsync"/>
    ///    流式消费(<c>StreamingRun.cs:76</c>)。
    ///    1.13 sample **必须** 调 <see cref="StreamingRun.TrySendMessageAsync{TMessage}(TMessage)"/>
    ///    发 <c>TurnToken(emitEvents: true)</c> 才能推进 superstep —— 见
    ///    <c>03_AgentWorkflowPatterns/Program.cs:100-101</c>。
    ///
    /// 4) **输出采集** —— 一次性 <see cref="StreamingRun.RunToCompletionAsync(Func{WorkflowEvent, ExternalResponse?}, CancellationToken)"/>
    ///    消费 stream,在 callback 里调 <see cref="WorkflowOutputCollector.Ingest"/> 收 event。
    ///    (实读 <c>StreamingRun.cs:113</c> 验证)
    ///
    /// 5) **失败语义** —— 跟 <c>SubagentHandle</c> 同款:任何异常/取消都包成 <see cref="OrchestrationResult"/>
    ///    Success=false,绝不 throw(plan 1.7 + ISubagentHandle 三点原则)。
    ///
    /// 6) **Trace** —— 用现有的 <see cref="IFrameworkTrace"/> 通道发 <see cref="FrameworkEvent.ToolInvoking"/>
    ///    /<see cref="FrameworkEvent.ToolCompleted"/>(plan §1.6:不引入新事件类型)。
    /// </remarks>
    public sealed class MafOrchestrator : IOrchestrator
    {
        private readonly OrchestrationSpecDispatcher _dispatcher;
        private readonly IFrameworkTrace? _trace;
        private readonly ILogger<MafOrchestrator> _logger;

        /// <summary>
        /// 构造。dispatcher 持 named agent 字典的快照 —— 由装配期(Program.cs)用 appsettings.json 一次性灌入。
        /// </summary>
        /// <param name="namedAgents">"Workflow:Agents" 数组里每一项展开成的 <c>{Name, AIAgent}</c> 字典。</param>
        /// <param name="trace">可选,做 trace 事件广播(空 = 静默)。</param>
        /// <param name="logger">可选,ILogger;无 = <see cref="NullLogger{T}"/>。</param>
        public MafOrchestrator(
            IReadOnlyDictionary<string, AIAgent> namedAgents,
            IFrameworkTrace? trace = null,
            ILogger<MafOrchestrator>? logger = null)
        {
            ArgumentNullException.ThrowIfNull(namedAgents, nameof(namedAgents));
            _dispatcher = new OrchestrationSpecDispatcher(namedAgents);
            _trace = trace;
            _logger = logger ?? NullLogger<MafOrchestrator>.Instance;
        }

        /// <inheritdoc />
        public async Task<OrchestrationResult> RunAsync(
            OrchestrationSpec spec,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(spec, nameof(spec));

            var sw = Stopwatch.StartNew();

            // ===== 0) 前置验证 + dispatcher 装配(失败包成 OrchestrationResult) =====
            Workflow workflow;
            try
            {
                workflow = _dispatcher.Dispatch(spec);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return FailureResult(spec, $"dispatch failed: {ex.Message}", sw.Elapsed, iterations: 0);
            }

            // ===== 1) 启动 trace:ToolInvoking -----
            if (_trace is not null)
            {
                try
                {
                    await _trace.PublishAsync(
                        new FrameworkEvent.ToolInvoking(
                            $"Orchestrate:{spec.Kind}",
                            $"agents=[{string.Join(",", spec.Agents)}]"),
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    /* trace 失败吞掉 */
                }
            }

            // ===== 2) 执行 workflow =====
            var collector = new WorkflowOutputCollector();
            await using var run = await InProcessExecution
                .RunStreamingAsync(workflow, new List<ChatMessage> { new(ChatRole.User, spec.Input) }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            // MAF 1.13 superstep 必须用 TurnToken 推进 (sample 03_AgentWorkflowPatterns line 101)
            //   initial message 已经由 RunStreamingAsync 摄入;然后发送 TurnToken 触发第一轮
            await run.TrySendMessageAsync(new TurnToken(emitEvents: true)).ConfigureAwait(false);

            WorkflowEvent? lastErrorEvent = null;
            try
            {
                await run.RunToCompletionAsync(
                    eventCallback: @event =>
                    {
                        // 收集每个 WorkflowOutputEvent 到 collector
                        collector.Ingest(@event);

                        // 错误事件也需要分类到结果里 —— ExecutorFailedEvent/WorkflowErrorEvent
                        if (@event is ExecutorFailedEvent || @event is WorkflowErrorEvent)
                        {
                            lastErrorEvent = @event;
                        }
                        return null; // 不向 workflow 回写 ExternalResponse
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                sw.Stop();
                var msg = $"orchestration cancelled after {sw.ElapsedMilliseconds}ms";
                await EmitCompleted(sw, isError: true).ConfigureAwait(false);
                return new OrchestrationResult
                {
                    Success = false,
                    Outputs = collector.IntoImmutable(),
                    Elapsed = sw.Elapsed,
                    Iterations = 0,
                    Error = msg,
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                await EmitCompleted(sw, isError: true).ConfigureAwait(false);
                return FailureResult(
                    spec,
                    $"workflow execution failed: {ex.GetType().Name}: {ex.Message}",
                    sw.Elapsed,
                    iterations: collector.DistinctAgentCount,
                    outputs: collector.IntoImmutable());
            }

            sw.Stop();
            await EmitCompleted(sw, isError: lastErrorEvent is not null).ConfigureAwait(false);

            if (lastErrorEvent is not null)
            {
                return new OrchestrationResult
                {
                    Success = false,
                    Outputs = collector.IntoImmutable(),
                    Elapsed = sw.Elapsed,
                    Iterations = collector.DistinctAgentCount,
                    Error = SummarizeEvent(lastErrorEvent),
                };
            }

            return new OrchestrationResult
            {
                Success = true,
                Outputs = collector.IntoImmutable(),
                Elapsed = sw.Elapsed,
                Iterations = collector.DistinctAgentCount,
                Error = null,
            };
        }

        private async Task EmitCompleted(Stopwatch sw, bool isError)
        {
            if (_trace is null) return;
            try
            {
                await _trace.PublishAsync(
                    new FrameworkEvent.ToolCompleted("Orchestrator", isError, sw.ElapsedMilliseconds),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                /* trace 失败吞掉 */
            }
        }

        private static OrchestrationResult FailureResult(
            OrchestrationSpec spec,
            string error,
            TimeSpan elapsed,
            int iterations,
            IReadOnlyDictionary<string, IReadOnlyList<string>>? outputs = null)
        {
            return new OrchestrationResult
            {
                Success = false,
                Outputs = outputs ?? new Dictionary<string, IReadOnlyList<string>>(),
                Elapsed = elapsed,
                Iterations = iterations,
                Error = error,
            };
        }

        private static string SummarizeEvent(WorkflowEvent e) => e switch
        {
            WorkflowErrorEvent we => $"WorkflowError: {we.Exception?.GetType().Name}: {we.Exception?.Message}",
            ExecutorFailedEvent fe => $"ExecutorFailed({fe.ExecutorId}): {fe.Data}",
            _ => e.GetType().Name,
        };
    }
}
