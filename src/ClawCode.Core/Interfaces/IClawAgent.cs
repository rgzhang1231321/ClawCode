using ClawCode.Core.Models;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Interfaces
{
    /// <summary>
    /// 一个可用的 agent 实例。所有方法都是 async + CancellationToken 友好。
    /// 实现由 ClawCode.Agents 提供(用 MAF),但这个接口故意不暴露 MAF 类型,
    /// 保持 Core 纯净。
    /// </summary>
    public interface IClawAgent : IAsyncDisposable
    {
        AgentId Id {  get;}
        string Name {  get; }
        SessionId CurrentSessionId { get; }
        /// <summary>
        /// 发送一条用户消息，异步产出 AgentStreamChunk 流。流中可能包含多条消息、工具调用、工具结果等。
        /// 调用方负责消费整个流（直到TurnComplete）,下一次 SendAsync 会开启新的轮次
        ///
        /// 深接入 InputRequest 后:流也可能以 <see cref="AgentStreamChunk.InputRequest"/> 结束(不 yield TurnComplete),
        /// 表示 agent 挂起等待用户审批/输入。调用方此时应:
        ///   1. 渲染审批 UI
        ///   2. 用户决定后调 <see cref="ContinueAsync"/> 带 <see cref="InputResponseContent"/> 恢复
        /// </summary>
        /// <param name="userMessage"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        IAsyncEnumerable<AgentStreamChunk> SendAsync(string userMessage, CancellationToken cancellationToken = default);

        /// <summary>
        /// 当前 agent 是否处于"等待用户输入"的挂起状态。
        /// true = 上一次 SendAsync 以 <see cref="AgentStreamChunk.InputRequest"/> 结束,等待 <see cref="ContinueAsync"/> 恢复。
        /// false = 上一轮已 TurnComplete,下次应走 <see cref="SendAsync"/>。
        /// </summary>
        bool HasPendingInputRequest { get; }

        /// <summary>
        /// 用用户输入的审批响应恢复挂起的 agent,继续产出 AgentStreamChunk 流。
        /// 调用前置:<see cref="HasPendingInputRequest"/> == true,否则抛 InvalidOperationException。
        /// 流可能再次以 <see cref="AgentStreamChunk.InputRequest"/> 结束(多个工具批量审批场景)。
        /// </summary>
        /// <param name="response">MEAI 的 <see cref="AIContent"/> 子类:<see cref="ToolApprovalResponseContent"/>(单次 y/n)
        /// 或 <see cref="AlwaysApproveToolApprovalResponseContent"/>(standing rule,以后都放行)。MAF ToolApprovalAgent
        /// 会把 AlwaysApprove 内的规则抽取到 <see cref="ToolApprovalState"/>,随 session 自动持久化。</param>
        /// <param name="cancellationToken"></param>
        IAsyncEnumerable<AgentStreamChunk> ContinueAsync(AIContent response, CancellationToken cancellationToken = default);
        /// <summary>
        /// 抛弃当前会话历史，开新的session.下次SendAsync是干净的第一句。
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task ResetSessionAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// 序列化当前会话历史为 JSON 字符串(供落盘持久化)。无活跃会话返回 null。
        /// 返回 string 而非 JsonElement:让 Core 不依赖 System.Text.Json 的 MAF 语义,持久化格式由调用方决定。
        /// </summary>
        ValueTask<string?> SerializeSessionAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// 从 JSON 字符串恢复会话历史,替换当前会话。下次 SendAsync 带着历史上下文继续。
        /// 解析失败/格式不符返回 false(不抛,交调用方决定提示用户)。
        /// </summary>
        ValueTask<bool> RestoreSessionAsync(string sessionJson, CancellationToken cancellationToken = default);

        /// <summary>
        /// Phase 20:手动压缩当前会话历史,把"老消息"压成摘要,保留最近 N 条原样。
        /// 调用方拿到 <see cref="CompactResult"/>(before/after/strategy) 决定要不要展示。
        /// 无活跃会话返回 <c>CompactResult(0, 0, "no session")</c>(非错误,刚启动还没聊)。
        /// summarization=off 模式下此方法实现是 no-op(返 (current, current, "off"))。
        /// </summary>
        Task<CompactResult> CompactAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Phase 20:压缩结果值对象。Before / After 是消息数(可用来给用户展示"压了多少");
    /// Strategy 是策略名("truncate" / "llm" / "off" / "no session")。
    /// </summary>
    /// <param name="Before">压缩前消息数。</param>
    /// <param name="After">压缩后消息数。</param>
    /// <param name="Strategy">策略名("truncate" / "llm" / "off" / "no session" / "error")。</param>
    public readonly record struct CompactResult(int Before, int After, string Strategy);
}
