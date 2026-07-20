using System.Collections.Generic;

namespace ClawCode.Core.Orchestration
{
    /// <summary>
    /// 编排类型 —— 一一对应 MAF AgentWorkflowBuilder 的六种构建方式(映射在 MafOrchestrator 内)。
    /// 放 Core 用中性 enum,而不是直接暴露 MAF 的 builder 方法,保持分层隔离。
    /// </summary>
    public enum OrchestrationKind
    {
        /// <summary>顺序执行:agent[0] 输出喂给 agent[1],依次串下去。</summary>
        Sequential,

        /// <summary>并行执行:所有 agent 拿同一输入并发跑,结果按 <see cref="OrchestrationSpec.Aggregator"/> 聚合。</summary>
        Concurrent,

        /// <summary>交接:从 <see cref="OrchestrationSpec.InitialAgent"/> 起,由 agent 自行决定转交给谁。</summary>
        Handoff,

        /// <summary>群聊:多 agent 轮流发言,由 manager 决定顺序与终止。</summary>
        GroupChat,

        /// <summary>Magentic:manager agent 编排一组 worker,动态规划任务。</summary>
        Magentic,

        /// <summary>循环:单个内层 agent 反复跑,直到命中 <see cref="OrchestrationSpec.CompletionMarker"/> 或达上限。</summary>
        Loop
    }

    /// <summary>
    /// 并发编排的结果聚合策略(仅 <see cref="OrchestrationKind.Concurrent"/> 用)。
    /// </summary>
    public enum AggregationStrategy
    {
        /// <summary>直接拼接所有 agent 的输出。</summary>
        Concat,

        /// <summary>投票 / 择多:选出现最多的结论。</summary>
        Vote,

        /// <summary>用一个 LLM 步骤把所有输出摘要成一份。</summary>
        Summary
    }

    /// <summary>
    /// 编排规格 —— 一份自包含的描述,交给 <see cref="IOrchestrator.RunAsync"/> 即可跑。
    /// 纯 record,不含任何 MAF 类型:LLM 传来的 JSON 与配置层都能反序列化到它。
    /// </summary>
    public sealed record OrchestrationSpec
    {
        /// <summary>编排类型,决定用哪种 workflow 构建方式。</summary>
        public required OrchestrationKind Kind { get; init; }

        /// <summary>
        /// 参与的 agent 名字列表(按 name 从命名 agent registry 查,不传类型/实例)。
        /// sequential/concurrent/groupchat 用整个列表;handoff/magentic 可配合 <see cref="InitialAgent"/>。
        /// </summary>
        public required IReadOnlyList<string> Agents { get; init; }

        /// <summary>发给 workflow 的初始输入(用户任务描述)。</summary>
        public required string Input { get; init; }

        /// <summary>
        /// 起始 / 管理 agent 名字。handoff = 首个接手者;groupchat/magentic = manager。
        /// 其余 kind 忽略。null = 由实现选 <see cref="Agents"/> 的第一个。
        /// </summary>
        public string? InitialAgent { get; init; }

        /// <summary>并发结果聚合策略,仅 <see cref="OrchestrationKind.Concurrent"/> 有意义。null = 默认 Concat。</summary>
        public AggregationStrategy? Aggregator { get; init; }

        /// <summary>
        /// 终止条件描述(handoff/groupchat)。自然语言或标记串,由实现映射到 manager 的终止判断。
        /// null = 用实现默认(如轮询满一圈或达迭代上限)。
        /// </summary>
        public string? Termination { get; init; }

        /// <summary>最大迭代次数,仅 loop/magentic 有意义。null = 用实现默认。</summary>
        public int? MaxIterations { get; init; }

        /// <summary>
        /// 循环完成标记(仅 <see cref="OrchestrationKind.Loop"/>)。内层 agent 输出包含该串即视为完成。
        /// null = 只靠 <see cref="MaxIterations"/> 截断。
        /// </summary>
        public string? CompletionMarker { get; init; }
    }
}
