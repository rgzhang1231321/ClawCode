using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Agents.Orchestration;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.Orchestration;
using Microsoft.Extensions.AI;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// Orchestrate 工具 —— LLM 用来跑一次多 agent workflow(sequential / concurrent / handoff /
    /// groupchat / magentic / loop 六种 Kind)的统一入口。Phase 1.3 引入,对应 plan §1.3。
    /// </summary>
    /// <remarks>
    /// **单一入口原则**(plan §1.3 硬约束):
    ///   - LLM 只看到一个工具 <c>Orchestrate</c>,把全部 6 种 Kind 塞进同一份 JSON spec。
    ///   - 不写 <c>OrchestrateSequentialTool</c> / <c>OrchestrateConcurrentTool</c> 等分散工具。
    ///   - schema 自描述,LLM prompt 表面更小。
    ///
    /// **失败语义**(plan §1.7 + ISubagentHandle 三点原则):
    ///   - schema 不对 / agent 未注册 / 运行期异常 → 返 <c>"[Error] Orchestrate failed: ..."</c>,
    ///     **不抛**。调用方(主 agent)永远拿到字符串。
    ///   - trace 失败吞掉(plan §1.6:不引入新事件类型,沿用 ToolInvoking / ToolCompleted)。
    ///
    /// **多语言定位**(plan 设计原则 #4):description 中英双语。LLM 客户端默认是英文 / 中文模型都能识别。
    /// </remarks>
    public sealed class OrchestrateTool
    {
        private readonly IOrchestrator _orchestrator;
        private readonly IFrameworkTrace? _trace;
        private readonly TimeSpan _defaultTimeout;

        /// <summary>
        /// 构造。timeout 默认 5 min(<see cref="MafOrchestrator"/> 内部不再加超时,
        /// 这里通过 CancellationTokenSource.CancelAfter 包一层)。
        /// </summary>
        /// <param name="orchestrator">由装配期(AgentHost.BuildAsync)new 出来,持有 named agent 字典。</param>
        /// <param name="trace">可选 trace,空 = 静默。</param>
        /// <param name="defaultTimeout">单次编排默认超时,null = 5 min。</param>
        public OrchestrateTool(
            IOrchestrator orchestrator,
            IFrameworkTrace? trace = null,
            TimeSpan? defaultTimeout = null)
        {
            _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
            _trace = trace;
            _defaultTimeout = defaultTimeout ?? TimeSpan.FromMinutes(5);
        }

        /// <summary>
        /// 工厂方法 —— 给 <see cref="AIFunctionFactory.Create"/> 用,参照 <see cref="SubagentLaunchTool.Create"/>。
        /// </summary>
        public static AIFunction Create(
            IOrchestrator orchestrator,
            IFrameworkTrace? trace = null,
            TimeSpan? defaultTimeout = null)
        {
            return AIFunctionFactory.Create(
                new OrchestrateTool(orchestrator, trace, defaultTimeout).RunOrchestrateAsync,
                name: "Orchestrate",
                description: BuildDescription());
        }

        [Description(
            "Run a multi-agent workflow as a SINGLE call. Pass a JSON spec with {kind, agents[], input, ...}. " +
            "Available kinds (6 total):\n" +
            "  sequential  - run agents in order; agent[i] output feeds agent[i+1]\n" +
            "  concurrent  - run all agents in parallel on the same input, then aggregate\n" +
            "  handoff     - start with initialAgent, agents hand off to each other until termination marker\n" +
            "  groupchat   - round-robin manager, agents take turns speaking until marker or max iterations\n" +
            "  magentic    - manager agent dynamically plans the task among workers\n" +
            "  loop        - repeat the (single) inner agent until completionMarker appears or max iterations hit\n" +
            "Spec JSON example (one entry, one tool call):\n" +
            "  {\"kind\":\"sequential\",\"agents\":[\"Researcher\",\"Reviewer\"],\"input\":\"分析当前目录结构\"}\n" +
            "Optional fields: initialAgent (handoff/groupchat/magentic), aggregator ('concat'|'vote'|'summary', concurrent only), " +
            "maxIterations (loop/magentic), completionMarker (loop), termination (handoff/groupchat marker).\n" +
            "Returns: '[Orchestration completed: kind=X, agents=[a,b], elapsed=Xms, ...]' on success, " +
            "'[Error] Orchestrate failed: ...' on failure (never throws).\n" +
            "注意:每个 agent 名字必须在 appsettings.json 的 Workflow:Agents[] 里注册过,否则会返回 [Error] AgentNotFound。"
            )]
        public async Task<string> RunOrchestrateAsync(
            [Description(
                "JSON spec with fields: kind (one of sequential|concurrent|handoff|groupchat|magentic|loop), " +
                "agents (array of registered agent names from Workflow:Agents[]), input (user task text), " +
                "and optional initialAgent/aggregator/maxIterations/completionMarker/termination. " +
                "Example: {\"kind\":\"sequential\",\"agents\":[\"Researcher\",\"Reviewer\"],\"input\":\"分析当前目录\"}")]
            string specJson,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();

            // ==== 0) trace ToolInvoking (fire-and-forget) ====
            if (_trace is not null)
            {
                _ = _trace.PublishAsync(new ToolInvoking("Orchestrate", specJson ?? string.Empty), cancellationToken);
            }

            // ==== 1) schema parse ====
            OrchestrationSpec spec;
            try
            {
                spec = ParseSpec(specJson);
            }
            catch (Exception ex)
            {
                sw.Stop();
                if (_trace is not null)
                {
                    _ = _trace.PublishAsync(new ToolCompleted("Orchestrate", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                }
                return $"[Error] Orchestrate failed after {sw.ElapsedMilliseconds}ms: " +
                       $"{ex.GetType().Name}: {ex.Message}";
            }

            // ==== 2) run with timeout wrapper ====
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try { cts.CancelAfter(_defaultTimeout); }
            catch (ObjectDisposedException) { /* user ct 已 disposed,继续跑让上游 catch */ }

            OrchestrationResult result;
            try
            {
                result = await _orchestrator.RunAsync(spec, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // 我们注入的 timeout 先到;workflow 没机会包成 result → 自己合成一个
                sw.Stop();
                if (_trace is not null)
                {
                    _ = _trace.PublishAsync(new ToolCompleted("Orchestrate", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                }
                return $"[Error] Orchestrate failed after {sw.ElapsedMilliseconds}ms: " +
                       $"OperationCanceledException: orchestration exceeded default timeout {_defaultTimeout.TotalSeconds:F0}s";
            }
            catch (Exception ex)
            {
                // 兜底 —— MafOrchestrator 本身已经 try/catch 包成 result 了,这里再兜一层防 1.x MAF 漏异常
                sw.Stop();
                if (_trace is not null)
                {
                    _ = _trace.PublishAsync(new ToolCompleted("Orchestrate", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                }
                return $"[Error] Orchestrate failed after {sw.ElapsedMilliseconds}ms: " +
                       $"{ex.GetType().Name}: {ex.Message}";
            }

            sw.Stop();

            // ==== 3) trace ToolCompleted + 返回结构化结果 ====
            if (_trace is not null)
            {
                _ = _trace.PublishAsync(new ToolCompleted("Orchestrate", IsError: !result.Success, sw.ElapsedMilliseconds), CancellationToken.None);
            }

            if (!result.Success)
            {
                return $"[Error] Orchestrate failed after {sw.ElapsedMilliseconds}ms: " +
                       $"{result.Error ?? "unknown error"}";
            }

            // 成功 —— 拼结构化字符串
            var agentList = string.Join(",", spec.Agents);
            var outputSummary = SummarizeOutputs(result.Outputs);
            return $"[Orchestration completed: kind={spec.Kind}, agents=[{agentList}], " +
                   $"elapsed={sw.ElapsedMilliseconds}ms, iterations={result.Iterations}, outputs={outputSummary}]";
        }

        // ============ helpers ============

        private static OrchestrationSpec ParseSpec(string? specJson)
        {
            if (string.IsNullOrWhiteSpace(specJson))
            {
                throw new ArgumentException("specJson must not be empty. Expected JSON: " +
                    "{\"kind\":\"sequential\",\"agents\":[\"Name\"],\"input\":\"...\"}");
            }

            OrchestrationSpec? spec;
            try
            {
                spec = JsonSerializer.Deserialize<OrchestrationSpec>(specJson, SpecJsonOptions);
            }
            catch (JsonException jex)
            {
                throw new ArgumentException(
                    $"specJson is not valid JSON for OrchestrationSpec: {jex.Message}", jex);
            }

            if (spec is null)
            {
                throw new ArgumentException("specJson deserialized to null. " +
                    "Check that 'kind', 'agents' and 'input' fields are present.");
            }

            // 必要字段二次校验(JsonSerializer 不会报 init-only required 字段缺失给清晰错误)
            if (spec.Agents is null || spec.Agents.Count == 0)
            {
                throw new ArgumentException("'agents' must be a non-empty array of registered agent names.");
            }
            if (string.IsNullOrWhiteSpace(spec.Input))
            {
                throw new ArgumentException("'input' must be a non-empty user task description.");
            }

            return spec;
        }

        private static readonly JsonSerializerOptions SpecJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            // OrchestrationKind / AggregationStrategy 是 enum(数值或名字都能吃)
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        // 输出概要 —— 每 agent 取最后一段,太长截断,保持字符串不过载
        private static string SummarizeOutputs(IReadOnlyDictionary<string, IReadOnlyList<string>> outputs)
        {
            if (outputs is null || outputs.Count == 0)
            {
                return "{}";
            }
            var sb = new System.Text.StringBuilder("{");
            bool first = true;
            foreach (var kv in outputs)
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append(kv.Key).Append('=');
                var last = kv.Value is { Count: > 0 } ? kv.Value[kv.Value.Count - 1] : string.Empty;
                if (last.Length > 80)
                {
                    last = last.Substring(0, 80) + "...";
                }
                sb.Append('"').Append(EscapeForInline(last)).Append('"');
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string EscapeForInline(string s) =>
            s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", "");

        private static string BuildDescription()
        {
            // 双语 description —— 跟 project_clawcode_polyglot 一致
            // 上半段英文(LLM 主读),下半段中文(辅助 / 国内模型友好)
            return
                "Run a multi-agent workflow as a SINGLE call. Pass a JSON spec with {kind, agents[], input, ...}. " +
                "Available kinds (6 total): sequential, concurrent, handoff, groupchat, magentic, loop. " +
                "Returns '[Orchestration completed: ...]' on success or '[Error] Orchestrate failed: ...' on failure (never throws).\n" +
                "用一次工具调用跑多 agent workflow。传 JSON spec(含 kind/agents/input)。" +
                "支持 6 种 Kind:sequential 顺序、concurrent 并发、handoff 交接、groupchat 群聊、" +
                "magentic 动态规划、loop 循环。失败返 [Error] 不抛异常。每个 agent 名字必须在 appsettings.json " +
                "的 Workflow:Agents[] 里注册过。";
        }
    }
}
