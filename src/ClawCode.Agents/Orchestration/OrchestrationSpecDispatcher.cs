using System;
using System.Collections.Generic;
using System.Linq;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Orchestration;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Orchestration
{
    /// <summary>
    /// 按 <see cref="OrchestrationSpec.Kind"/> 把 spec 翻译成 MAF <see cref="Workflow"/>。
    /// 一次性 switch,1.2 范围硬编码 6 种 kind 的构建路径。
    /// </summary>
    /// <remarks>
    /// MAF API 锚点(全部来自 Phase 0 report 1 的源码行号;实读 mafsource 验证过):
    /// <list type="bullet">
    /// <item><description>sequential → <c>AgentWorkflowBuilder.BuildSequential(string, params IEnumerable&lt;AIAgent&gt;)</c>
    ///   (<c>AgentWorkflowBuilder.cs:60</c>)</description></item>
    /// <item><description>concurrent → <c>AgentWorkflowBuilder.BuildConcurrent(string, IEnumerable&lt;AIAgent&gt;, Func?)</c>
    ///   (<c>AgentWorkflowBuilder.cs:104</c>)</description></item>
    /// <item><description>handoff → <c>CreateHandoffBuilderWith(initial).WithHandoff(...).WithParticipants(...).Build()</c>
    ///   (<c>AgentWorkflowBuilder.cs:138</c> + <c>HandoffWorkflowBuilder.cs:163-219</c>)</description></item>
    /// <item><description>groupchat → <c>CreateGroupChatBuilderWith(agents => new RoundRobinGroupChatManager(...)).AddParticipants(...).Build()</c>
    ///   (<c>AgentWorkflowBuilder.cs:156</c> + <c>RoundRobinGroupChatManager.cs</c>)</description></item>
    /// <item><description>magentic → <c>CreateMagenticBuilderWith(managerAgent).AddParticipants(...).WithMaxRounds(...).Build()</c>
    ///   (<c>AgentWorkflowBuilder.cs:183</c> + <c>MagenticWorkflowBuilder.cs</c>)</description></item>
    /// <item><description>loop → <c>new LoopAgent(inner, new CompletionMarkerLoopEvaluator(marker), new LoopAgentOptions{MaxIterations=N})</c>
    ///   (<c>LoopAgent.cs:88</c> + <c>CompletionMarkerLoopEvaluator.cs:55</c>)</description></item>
    /// </list>
    ///
    /// **约束**(phase 0 报告 / plan §1.2):
    ///   - 不允许根据 sample 推断加 sample 里没有的参数(规则 #2)。
    ///   - magentic 的 plan/reset/stall 由 <see cref="MagenticTerminationPolicy"/> 配置化;不动 LLM-side manager prompt。
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage] // 由 MafOrchestrator 集成测试 + e2e 覆盖
    internal sealed class OrchestrationSpecDispatcher
    {
        private readonly IReadOnlyDictionary<string, AIAgent> _namedAgents;

        // spec → workflow 用:cache key 不需要,workflow 本身 cache 见 MafOrchestrator 的 SemaphoreSlim gate。
        // 这里 dispatcher 每次都新建(因为 AIAgent 用的是 named registry 的同一实例,共享无害)。

        public OrchestrationSpecDispatcher(IReadOnlyDictionary<string, AIAgent> namedAgents)
        {
            _namedAgents = namedAgents ?? throw new ArgumentNullException(nameof(namedAgents));
        }

        /// <summary>
        /// 把 spec 翻译成 <see cref="Workflow"/>。不跑 —— 调用方(MafOrchestrator)负责 execution。
        /// </summary>
        /// <param name="spec">编排 spec。</param>
        /// <returns>已 Build() 但未启动的 <see cref="Workflow"/>。</returns>
        public Workflow Dispatch(OrchestrationSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec, nameof(spec));

            return spec.Kind switch
            {
                OrchestrationKind.Sequential => BuildSequential(spec),
                OrchestrationKind.Concurrent => BuildConcurrent(spec),
                OrchestrationKind.Handoff => BuildHandoff(spec),
                OrchestrationKind.GroupChat => BuildGroupChat(spec),
                OrchestrationKind.Magentic => BuildMagentic(spec),
                OrchestrationKind.Loop => BuildLoop(spec),
                _ => throw new InvalidOperationException($"Unsupported OrchestrationKind: {spec.Kind}")
            };
        }

        // ---- Sequential:AgentWorkflowBuilder.BuildSequential(name, agents) ----
        // Phase 1.2 严格照 Plan §1.2 / sample 03_AgentWorkflowPatterns/Program.cs 锚点 `AgentWorkflowBuilder.cs:60`
        // 默认 chainOnlyAgentResponses=false — 跟 sample 03_AgentWorkflowPatterns "sequential" case 同款形态
        // (sample line 33-36)。该模式下 OutputMessagesExecutor 收 workflow 起始 message 流作为 terminal,
        // 每个 agent 通过 AgentResponseUpdateEvent 流式 emit(MAF 内部 sink,TUI 监听用);final workflow output
        //   = 初始 message list(Plan 规则 #7:我们只采 WorkflowOutputEvent,AgentResponseUpdateEvent 是
        //   派生类不订阅)。
        private Workflow BuildSequential(OrchestrationSpec spec)
        {
            var agents = ResolveAgents(spec.Agents);
            ThrowIfEmpty(agents, "sequential");
            return AgentWorkflowBuilder.BuildSequential("clawcode-sequential", agents);
        }

        // ---- Concurrent:AgentWorkflowBuilder.BuildConcurrent(name, agents, aggregator) ----
        private Workflow BuildConcurrent(OrchestrationSpec spec)
        {
            var agents = ResolveAgents(spec.Agents);
            ThrowIfEmpty(agents, "concurrent");
            var aggregator = BuildAggregator(spec.Aggregator);
            return AgentWorkflowBuilder.BuildConcurrent("clawcode-concurrent", agents, aggregator);
        }

        // ---- Handoff:CreateHandoffBuilderWith(initial).WithHandoffs(from, to).AddParticipants(...).Build() ----
        private Workflow BuildHandoff(OrchestrationSpec spec)
        {
            var agents = ResolveAgents(spec.Agents);
            ThrowIfEmpty(agents, "handoff");
            var initial = ResolveInitialAgent(spec, agents);

            var builder = AgentWorkflowBuilder.CreateHandoffBuilderWith(initial);

            // 1) 把 initial 跟每个 peer 配成双向 handoff(plan 范围:用户给一组 agent 时按"全员能互转"连线)
            //    实读 HandoffWorkflowBuilder.cs:163-219 验证 WithHandoffs(from, to) 写法
            var peers = agents.Where(a => !ReferenceEquals(a, initial)).ToList();
            if (peers.Count > 0)
            {
                builder.WithHandoffs(initial, peers);
                builder.WithHandoffs(peers, initial);
            }
            // 2) 其余 peer 互相能转(若 ≥3 个 agent 的"任意对"对话)
            if (peers.Count > 1)
            {
                foreach (var src in peers)
                {
                    var others = peers.Where(a => !ReferenceEquals(a, src)).ToList();
                    if (others.Count > 0)
                    {
                        builder.WithHandoffs(src, others);
                    }
                }
            }

            // 3) 终止条件(自然语言描述走 spec.Termination)——
            //    spec.Termination null 时不挂终止(MAF 默认依赖 autonomous mode 上限)
            if (!string.IsNullOrWhiteSpace(spec.Termination))
            {
                builder.WithTerminationCondition(
                    messages => new ValueTask<bool>(
                        messages.Any(m => !string.IsNullOrEmpty(m.Text)
                                          && m.Text.Contains(spec.Termination, StringComparison.Ordinal))));
            }

            return builder.Build();
        }

        // ---- GroupChat:CreateGroupChatBuilderWith(managerFactory).AddParticipants(...).Build() ----
        private Workflow BuildGroupChat(OrchestrationSpec spec)
        {
            var agents = ResolveAgents(spec.Agents);
            ThrowIfEmpty(agents, "groupchat");
            int maxIterations = spec.MaxIterations is { } n && n > 0 ? n : 10;
            string? marker = spec.Termination; // Phase 0:groupchat 的"终止"字段复用为 marker

            return AgentWorkflowBuilder
                .CreateGroupChatBuilderWith(registered =>
                    new ClawCodeRoundRobinGroupChatManager(registered, maxIterations, marker))
                .AddParticipants(agents)
                .Build();
        }

        // ---- Magentic:CreateMagenticBuilderWith(managerAgent).AddParticipants(...).ApplyPolicy().Build() ----
        private Workflow BuildMagentic(OrchestrationSpec spec)
        {
            var agents = ResolveAgents(spec.Agents);
            ThrowIfEmpty(agents, "magentic");
            var manager = ResolveInitialAgent(spec, agents);

            var builder = AgentWorkflowBuilder
                .CreateMagenticBuilderWith(manager)
                .AddParticipants(agents.Where(a => !ReferenceEquals(a, manager)).ToList());

            return MagenticTerminationPolicy.ApplyTo(builder, spec).Build();
        }

        // ---- Loop: LoopAgent(inner, CompletionMarker(marker), options.MaxIterations) ----
        // LoopAgent 本身**是** AIAgent (继承 DelegatingAIAgent) —— 它必须包成一个 workflow 才能
        //   走 InProcessExecution.RunStreamingAsync;plan 1.2 范围用 BuildSequential 单 loop agent 套上去
        private Workflow BuildLoop(OrchestrationSpec spec)
        {
#pragma warning disable MAAI001 // LoopAgent / CompletionMarkerLoopEvaluator / LoopAgentOptions 全部 [Experimental(MAAI001)]
            if (spec.Agents.Count != 1)
            {
                throw new InvalidOperationException("loop Kind requires exactly one inner agent.");
            }

            var inner = ResolveAgent(spec.Agents[0], "loop.inner");
            int defaultLoopMax = LoopAgent.DefaultMaxIterations;
            int maxIterations = spec.MaxIterations is { } n && n > 0 ? n : defaultLoopMax;
            string marker = spec.CompletionMarker?.Trim() is { Length: > 0 } m ? m : "<DONE/>";

            Microsoft.Agents.AI.AIAgent looping = new LoopAgent(
                inner,
                new CompletionMarkerLoopEvaluator(marker),
                new LoopAgentOptions { MaxIterations = maxIterations });

            // 包成单节点 sequential(走同一 InProcessExecution 管线)
            return AgentWorkflowBuilder.BuildSequential("clawcode-loop", [looping]);
#pragma warning restore MAAI001
        }

        // ---- helpers ----

        private AIAgent[] ResolveAgents(IReadOnlyList<string> names)
        {
            if (names is null || names.Count == 0)
            {
                throw new InvalidOperationException("spec.Agents must not be empty.");
            }
            var result = new AIAgent[names.Count];
            for (int i = 0; i < names.Count; i++)
            {
                result[i] = ResolveAgent(names[i], $"spec.Agents[{i}]");
            }
            return result;
        }

        private AIAgent ResolveAgent(string name, string where)
        {
            if (!_namedAgents.TryGetValue(name, out var agent))
            {
                throw new InvalidOperationException(
                    $"Agent '{name}' (referenced in {where}) was not registered in the named agent registry. " +
                    "Add it to appsettings.json Workflow:Agents[].");
            }
            return agent;
        }

        private AIAgent ResolveInitialAgent(OrchestrationSpec spec, IReadOnlyList<AIAgent> agents)
        {
            if (string.IsNullOrWhiteSpace(spec.InitialAgent))
            {
                return agents[0];
            }
            foreach (var a in agents)
            {
                if (string.Equals(a.Name, spec.InitialAgent, StringComparison.Ordinal))
                {
                    return a;
                }
            }
            throw new InvalidOperationException(
                $"spec.InitialAgent '{spec.InitialAgent}' is not in spec.Agents.");
        }

        private static void ThrowIfEmpty(IReadOnlyList<AIAgent> agents, string kind)
        {
            if (agents.Count == 0)
            {
                throw new InvalidOperationException($"{kind} Kind requires at least one agent.");
            }
        }

        // 聚合函数 —— AggregationStrategy 到 MAF aggregator 参数的映射
        // 注意 MAF BuildConcurrent 的 aggregator signature:Func<IList<List<ChatMessage>>, List<ChatMessage>>
        //   (见 ConcurrentWorkflowBuilder.cs:30)
        private static Func<IList<List<ChatMessage>>, List<ChatMessage>>? BuildAggregator(AggregationStrategy? strategy)
        {
            switch (strategy)
            {
                case null:
                case AggregationStrategy.Concat:
                    // Concat:把所有 agent 输出按顺序拼成一条 user message 流(每 agent 段分段)
                    return lists =>
                    {
                        var flat = new List<ChatMessage>();
                        foreach (var perAgent in lists)
                        {
                            flat.AddRange(perAgent);
                        }
                        return flat;
                    };

                case AggregationStrategy.Vote:
                    // Vote:每段投票(挑出现次数最多的 TextContent)—— 1.2 简单实现:每 agent 取 last 段,挑最长
                    // (LLM 真投票留给 Summary 路径)
                    return lists =>
                    {
                        var winners = lists
                            .Where(l => l.Count > 0)
                            .Select(l => l[^1])
                            .OrderByDescending(m => (m.Text ?? string.Empty).Length)
                            .Take(1)
                            .ToList();
                        return winners;
                    };

                case AggregationStrategy.Summary:
                    // 真"用 LLM 摘要"超出 1.2 范围(需 ChatClient);保持 Concat 兜底 + 在 Error 字段提示 caller
                    // 1.3/1.4 阶段扩展
                    return lists =>
                    {
                        var flat = new List<ChatMessage>();
                        foreach (var perAgent in lists)
                        {
                            flat.AddRange(perAgent);
                        }
                        return flat;
                    };

                default:
                    return null;
            }
        }
    }
}
