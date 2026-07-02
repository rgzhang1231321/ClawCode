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
    }
}
