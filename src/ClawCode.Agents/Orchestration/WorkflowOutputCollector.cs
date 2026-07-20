using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Core.Orchestration;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Orchestration
{
    /// <summary>
    /// 在 <see cref="StreamingRun"/> 跑期间被动消费 <see cref="WorkflowOutputEvent"/>,
    /// 把每个事件归一化成 "agentOrExecutorId → 文本段列表",作为
    /// <see cref="OrchestrationResult.Outputs"/> 的来源。
    /// </summary>
    /// <remarks>
    /// 设计(跟 MAF 1.13 sample 一致,见
    /// <c>D:\code\mafsource\agent-framework\dotnet\samples\03-workflows\_StartHere\03_AgentWorkflowPatterns\Program.cs</c>):
    ///
    /// 1) <see cref="StreamingRun"/> 是单次订阅模型 —— RunToCompletionAsync 一次性消费
    ///    <c>WatchStreamAsync</c>;**不能在 RunToCompletionAsync 完成后再开新订阅**(事件就丢了)。
    ///    所以 collector 暴露 <see cref="Ingest"/> + <see cref="IntoImmutable"/> —
    ///    MafOrchestrator 在 RunToCompletionAsync 的 eventCallback 里**逐事件**调 Ingest。
    ///
    /// 2) <see cref="WorkflowOutputEvent"/> .Data 类型随 kind 而异:
    ///     - sequential/concurrent/groupchat 终态产出: <see cref="List{ChatMessage}"/>
    ///       (见 <c>Specialized\GroupChatHost.cs</c>.YieldsOutput&lt;List&lt;ChatMessage&gt;&gt;())
    ///     - handoff/magentic 终态产出: <see cref="AgentResponse"/>
    ///       (sample 03_AgentWorkflowPatterns line 122: output.As&lt;List&lt;ChatMessage&gt;&gt;())
    ///     - 中间产出(每个 agent executor): 同上。
    ///    这里通过 <see cref="WorkflowOutputEvent.Is{T}"/> 双探,都不中走 ToString() 兜底。
    ///
    /// 3) 不派生特定 event 子类(规则 #7) —— 全部以基类 <see cref="WorkflowOutputEvent"/> 进入。
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage] // 由 WorkflowOutputCollectorTests + e2e 覆盖
    internal sealed class WorkflowOutputCollector
    {
        private readonly Dictionary<string, List<string>> _bag = new(StringComparer.Ordinal);

        /// <summary>
        /// MafOrchestrator 在 RunToCompletionAsync 的 eventCallback 里调这个。
        /// 同步:收到 <see cref="WorkflowOutputEvent"/> 就消化,其他 event 类型忽略。
        /// </summary>
        public void Ingest(WorkflowEvent @event)
        {
            if (@event is not WorkflowOutputEvent output)
            {
                return;
            }

            // 探 Data 类型,严格按 Plan 规则 #7 —— 走 Is<T>(),不读 .Data 字段
            if (output.Is<List<ChatMessage>>(out var messages))
            {
                var segments = messages
                    .Select(m => m.Text ?? string.Empty)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();
                if (segments.Count > 0)
                {
                    AppendSegments(output.ExecutorId, segments);
                }
                return;
            }

            if (output.Is<AgentResponse>(out var response))
            {
                var segments = response.Messages
                    .Select(m => m.Text ?? string.Empty)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();
                if (segments.Count > 0)
                {
                    AppendSegments(output.ExecutorId, segments);
                }
                return;
            }

            // 兜底:任意对象 .ToString()
            var asText = output.Data?.ToString();
            if (!string.IsNullOrEmpty(asText))
            {
                AppendSegments(output.ExecutorId, [asText]);
            }
        }

        /// <summary>
        /// 调用方在 RunToCompletionAsync 完成后把累计的事件 bag 抄成不可变字典。
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> IntoImmutable()
        {
            return _bag.ToDictionary(
                kv => kv.Key,
                kv => (IReadOnlyList<string>)kv.Value,
                StringComparer.Ordinal);
        }

        /// <summary>收到多少条 distinct key(便于 caller 后续 metrics / log)。</summary>
        public int DistinctAgentCount => _bag.Count;

        private void AppendSegments(string key, IReadOnlyList<string> segments)
        {
            if (!_bag.TryGetValue(key, out var list))
            {
                list = [];
                _bag[key] = list;
            }
            foreach (var s in segments)
            {
                list.Add(s);
            }
        }
    }
}
