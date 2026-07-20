using System;
using ClawCode.Core.Orchestration;

namespace ClawCode.Agents.Orchestration
{
    /// <summary>
    /// Magentic 终止条件的 helper —— 把 <see cref="OrchestrationSpec.MaxIterations"/> /
    /// <see cref="OrchestrationSpec.Termination"/> 翻译成
    /// <see cref="Microsoft.Agents.AI.Workflows.MagenticWorkflowBuilder"/> 的实际限制。
    /// </summary>
    /// <remarks>
    /// 设计真相(跟 Phase 0 report 的"自写委派策略"有差异):
    ///
    /// MAF 1.13 的 <c>MagenticWorkflowBuilder</c> 并**没有**开放的"终止 marker"委托钩子 —
    /// 终止由内部 manager agent 的 ledger(replan/stall/progress)决定,对外可配接口只有
    /// <c>WithMaxRounds</c>/<c>WithMaxResets</c>/<c>WithMaxStalls</c>/
    /// <c>RequirePlanSignoff</c>(见
    /// <c>D:\code\mafsource\agent-framework\dotnet\src\Microsoft.Agents.AI.Workflows\MagenticWorkflowBuilder.cs</c>)。
    ///
    /// 所以本类的角色是:
    ///   1) <see cref="ApplyTo"/> 是**配置器** —— 把 spec 字段映射到 builder 调用,不暴露 delegate;
    ///   2) <see cref="IsMarkerSatisfied"/> 是**事后诊断** —— 当外部拿到 final output 文本后,
    ///      用来判定 user 写的 "<c>[终止标记]</c>" 是否真的出现在 manager 决定里。
    ///
    /// 不向 MAF 注 magic string 是原则:manager 自己生成 ledger,我们只观察 + 用 max rounds/stalls 控制。
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage] // Phase 1.2 边界 — 由后续 test + e2e 覆盖
    public static class MagenticTerminationPolicy
    {
        /// <summary>Magentic 轮数兜底。spec.MaxIterations 为 null 时使用。</summary>
        public const int DefaultMaxRounds = 10;

        /// <summary>Magentic stall 兜底。连续无进展重规划前容忍轮数。</summary>
        public const int DefaultMaxStalls = 3;

        /// <summary>Magentic reset 兜底。每轮允许 plan 重置的最多次数。</summary>
        public const int DefaultMaxResets = 2;

        /// <summary>
        /// 把 <see cref="OrchestrationSpec"/> 的终止字段铺到
        /// <see cref="Microsoft.Agents.AI.Workflows.MagenticWorkflowBuilder"/> 上。无返回值(builder 链式)。
        /// </summary>
        /// <param name="builder">从 <c>AgentWorkflowBuilder.CreateMagenticBuilderWith(managerAgent)</c> 拿到。</param>
        /// <param name="spec">编排 spec。</param>
        public static Microsoft.Agents.AI.Workflows.MagenticWorkflowBuilder ApplyTo(
            Microsoft.Agents.AI.Workflows.MagenticWorkflowBuilder builder,
            OrchestrationSpec spec)
        {
            ArgumentNullException.ThrowIfNull(builder, nameof(builder));
            ArgumentNullException.ThrowIfNull(spec, nameof(spec));

            int rounds = spec.MaxIterations is { } r && r > 0 ? r : DefaultMaxRounds;
            return builder
                .WithMaxRounds(rounds)
                .WithMaxStalls(DefaultMaxStalls)
                .WithMaxResets(DefaultMaxResets)
                .RequirePlanSignoff(false);
        }

        /// <summary>
        /// 诊断用:把 manager-ledger / 终止 marker 文本跟 spec 期望 marker 对齐。
        /// MAF 当前不暴露 marker-based 终止,这是事后判断"manager 是否真按预期"
        /// 的轻量检查(失败不会终止 workflow,只是让我们在 caller 端补记一笔)。
        /// </summary>
        /// <param name="observedOutput">manager agent 在 final output 里产出的文本(若可取到)。</param>
        /// <param name="spec">原 spec。</param>
        /// <returns>true = observed 文本含 spec.Termination 非空 marker;false = 未匹配或 marker 为 null。</returns>
        public static bool IsMarkerSatisfied(string? observedOutput, OrchestrationSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec, nameof(spec));
            if (string.IsNullOrWhiteSpace(spec.Termination))
            {
                return false;
            }
            if (string.IsNullOrEmpty(observedOutput))
            {
                return false;
            }
            return observedOutput.Contains(spec.Termination, StringComparison.Ordinal);
        }
    }
}
