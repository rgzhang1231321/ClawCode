using ClawCode.Core.Models;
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
        /// </summary>
        /// <param name="userMessage"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        IAsyncEnumerable<AgentStreamChunk> SendAsync(string userMessage, CancellationToken cancellationToken = default);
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
