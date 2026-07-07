using System;

namespace ClawCode.Core.Subagent
{
    /// <summary>
    /// 子 agent 一次调用的结果 —— 主 agent 通过 Task 工具的返回值看到的就是这个。
    /// </summary>
    /// <remarks>
    /// 设计取舍(Phase 18):
    ///   - Digest:子 agent 最后一条 Assistant 消息的文本内容。MAF 工具循环结束时,
    ///     messages 列表的最后一条 Assistant 消息就是模型"最终输出",我们直接拿它的 TextContent。
    ///     如果 LLM 在最后一轮没出文本(纯 tool_calls 而不收口)→ fallback 拼一个 [Subagent returned no text] 占位,
    ///     避免主 agent 拿到空串。
    ///   - Iterations:工具调用轮数。从 AgentRunResponse 拿不到这个数 —— 我们用 FunctionCallContent 计数
    ///     (在 RunAsync 里手工累计,见 SubagentHandle.RunAsync)。
    ///   - Elapsed:子 agent 从 prompt 提交到返回的 wall-clock 时间。
    ///   - Success:false 表示子 agent 异常退出 / 超时 / 跑出未捕获异常。
    ///     主 agent 拿到 Success=false 的 Digest 时通常看到 "[Subagent failed: ...]" 形式的占位。
    ///
    /// record 不可变,跨 await 安全;字段全 string/数值,JSON 序列化稳定。
    /// </remarks>
    /// <param name="Digest">子 agent 最后一条 Assistant 消息的文本。失败时 = "[Subagent failed: reason]"。</param>
    /// <param name="Iterations">工具调用轮数。0 = 纯文本回答(没调任何工具)。</param>
    /// <param name="Elapsed">从子 agent 提交 prompt 到收到响应的总耗时。</param>
    /// <param name="Success">true = 正常返回;false = 异常 / 超时 / 跑飞(MaxIterations 截断)。</param>
    public sealed record SubagentResult(
        string Digest,
        int Iterations,
        TimeSpan Elapsed,
        bool Success);
}
