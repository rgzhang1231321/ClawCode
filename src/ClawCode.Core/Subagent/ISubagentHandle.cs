using System;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Core.Subagent
{
    /// <summary>
    /// 子 agent 的执行句柄 —— 主 agent 工具拿到这个就能跑一个隔离子 agent 任务。
    /// </summary>
    /// <remarks>
    /// 为什么需要这个抽象(而不是直接 return ChatClientAgent):
    ///   1) 隔离:主 agent 看到 ISubagentHandle 不知道底下是 MAF,不能误调 .NET-only 的方法
    ///   2) 单方法:RunAsync 是唯一入口,模型只看到"传 prompt 拿 result"一个动作
    ///   3) 包装 session/工厂/trace 等全部内部状态,主 agent 不用关心
    ///
    /// 实现类(SubagentFactory 内部)负责:
    ///   - 每次 RunAsync 构造全新的 ChatClientAgent + 全新 session(MAF 推荐不复用 session)
    ///   - 应用工具白名单(只读工具集)
    ///   - 应用 MaxIterations 截断(默认 8,Phase 18 设计决策)
    ///   - 把 LLM 的 FunctionCallContent 计数算成 Iterations
    ///
    /// 取消语义:传 cancellationToken 会在最外层终止 RunAsync,但 MAF 内部的 LLM 流可能已经发出
    /// 工具调用 —— 不保证"中断工具执行",只保证"不再把结果喂回 LLM"。这是 MAF 的限制,不是我们的。
    /// </remarks>
    public interface ISubagentHandle
    {
        /// <summary>
        /// 让子 agent 跑一段 prompt,返回结构化结果。
        /// 实现保证:即使子 agent 内部异常/超时,也返回 SubagentResult(Success=false)而不是 throw。
        /// 主 agent 永远拿到 result —— 异常/超时等"失败"也以 result 形式承载,方便主 agent 决定下一步。
        /// </summary>
        /// <param name="prompt">子 agent 收到的完整 prompt(自包含,不需要上下文)。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        Task<SubagentResult> RunAsync(string prompt, CancellationToken cancellationToken = default);
    }
}
