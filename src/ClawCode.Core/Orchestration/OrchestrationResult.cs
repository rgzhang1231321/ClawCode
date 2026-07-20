using System;
using System.Collections.Generic;

namespace ClawCode.Core.Orchestration
{
    /// <summary>
    /// 编排执行结果 —— <see cref="IOrchestrator.RunAsync"/> 的返回。
    /// 失败也以此承载(Success=false + Error),不 throw,与 SubagentResult 一致。
    /// </summary>
    public sealed record OrchestrationResult
    {
        /// <summary>是否成功跑完(无异常、无超时)。</summary>
        public required bool Success { get; init; }

        /// <summary>
        /// 每个 agent 的输出消息列表。key = agent 名字,value = 该 agent 产出的一段或多段文本。
        /// 空字典表示 workflow 未产出任何 agent 输出(通常伴随 Success=false)。
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Outputs { get; init; }
            = new Dictionary<string, IReadOnlyList<string>>();

        /// <summary>整个编排耗时。</summary>
        public TimeSpan Elapsed { get; init; }

        /// <summary>实际迭代 / 轮次数(loop/groupchat/magentic 有意义;其余通常为 1)。</summary>
        public int Iterations { get; init; }

        /// <summary>失败时的错误摘要;Success=true 时为 null。</summary>
        public string? Error { get; init; }
    }
}
