using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Orchestration
{
    /// <summary>
    /// 群聊 manager 的 ClawCode 包装 —— 把 spec(<see cref="ClawCode.Core.Orchestration.OrchestrationSpec.Termination"/>
    /// 最大迭代数)映射到 MAF 内置的 <see cref="RoundRobinGroupChatManager"/> 上。
    /// </summary>
    /// <remarks>
    /// MAF 1.13 已自带 <see cref="RoundRobinGroupChatManager"/>(见
    /// <c>D:\code\mafsource\agent-framework\dotnet\src\Microsoft.Agents.AI.Workflows\RoundRobinGroupChatManager.cs</c>)。
    /// Phase 0 report 1 当年说"MAF 给了抽象无默认实现"是 1.13 之前的快照,现在直接复用即可。
    ///
    /// 这里派生覆写仅为两点:(1) 默认 <c>MaximumIterationCount</c> 跟
    /// <see cref="Termination"/> 平移;(2) 把 spec.Termination 当 marker —— history 文本包含
    /// 即终止,否则退回到迭代数兜底(跟 loop kind 的 CompletionMarker 同款语义)。
    ///
    /// Phase 1.2 范围:不引入 manager-side prompt/LLM 决策,只做轮询 + marker。
    /// </remarks>
    [ExcludeFromCodeCoverage] // Phase 1.2 边界 — 后续 test class 覆盖
    public sealed class ClawCodeRoundRobinGroupChatManager : RoundRobinGroupChatManager
    {
        private readonly string? _marker;

        /// <summary>
        /// 构造。轮询 <paramref name="agents"/>;"<paramref name="maxIterations"/>" = 兜底迭代数,
        /// "<paramref name="terminationMarker"/>" = history 包含该串即终止(null = 不启用 marker 终止)。
        /// </summary>
        public ClawCodeRoundRobinGroupChatManager(
            IReadOnlyList<AIAgent> agents,
            int maxIterations,
            string? terminationMarker)
            : base(agents, BuildShouldTerminate(terminationMarker, maxIterations))
        {
            _marker = terminationMarker;
            MaximumIterationCount = maxIterations;
        }

        // 装配 termination 委托:marker 在 history 任一消息里出现即终止。
        // 内置 base.ShouldTerminateAsync 已经检查 MaximumIterationCount,所以这里只增 marker 检查。
        private static Func<RoundRobinGroupChatManager, IEnumerable<ChatMessage>, CancellationToken, ValueTask<bool>>? BuildShouldTerminate(
            string? marker,
            int maxIterations)
        {
            if (string.IsNullOrWhiteSpace(marker))
            {
                // 无 marker -> 退回到 base MaximumIterationCount 兜底,委托返 false 让 base 自己判
                return null;
            }
            return (mgr, history, _) =>
            {
                foreach (ChatMessage msg in history)
                {
                    if (!string.IsNullOrEmpty(msg.Text) && msg.Text.Contains(marker, StringComparison.Ordinal))
                    {
                        return new ValueTask<bool>(true);
                    }
                }
                return new ValueTask<bool>(false);
            };
        }
    }
}
