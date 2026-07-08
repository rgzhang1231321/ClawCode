using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Models
{
    /// <summary>
    /// agent 流式输出的一帧。TUI 拼到屏幕,Gateway 转 SSE 推到浏览器。
    /// </summary>
    public abstract record AgentStreamChunk
    {
        /// <summary>
        /// 一段文本(模型输出的一个字/词/token)。
        /// </summary>
        /// <param name="Content"></param>
        public sealed record Text(string Content) : AgentStreamChunk;

        /// <summary>
        /// 推理/思考内容(模型 chain-of-thought 流式片段)。
        /// DeepSeek 等模型把思考塞进 TextContent 的 &lt;think&gt;...&lt;/think&gt; 标签里,
        /// backend 解析后单独走这条 chunk,渲染层可以折叠/灰显。
        /// VSCode 扩展等第三方渲染器可据此做真正的可折叠区块。
        /// </summary>
        public sealed record Reasoning(string Content) : AgentStreamChunk;

        /// <summary>
        /// Token 用量增量或汇总(取决于 provider,MAF 每帧可能带累加值也可能带增量)。
        /// 渲染层实时显示 in/out token,会话累计由渲染层自己维护。
        /// </summary>
        public sealed record Usage(int InputTokens, int OutputTokens,int total_tokens) : AgentStreamChunk;
        /// <summary>
        /// 决定调用某个工具，等待执行结果
        /// </summary>
        /// <param name="Content"></param>
        public sealed record ToolCall(string ToolName,string ArgumentsJson) : AgentStreamChunk;
        /// <summary>
        /// 工具执行完，结果回来了
        /// </summary>
        /// <param name="ToolName"></param>
        /// <param name="ResultText"></param>
        /// <param name="IsError"></param>
        public sealed record ToolResult(string ToolName, string ResultText,bool IsSuccess) : AgentStreamChunk;
        /// <summary>
        /// 本轮(一次user 输入) 结束，流终止。
        /// </summary>
        public sealed record TurnComplete:AgentStreamChunk;

        /// <summary>
        /// 模型刚才把工具调用泄漏成 native XML,运行时合成失败 ToolResult 后正通知 LLM 重试。
        /// 渲染层显示 "[Auto-Retry]" 状态条,告诉用户发生了什么。
        /// Reason 简述为什么会重试(首轮泄漏 / 第二次仍泄漏 等),不携带 LLM 原始内容(已剥)。
        /// </summary>
        public sealed record AutoRetry(string Reason) : AgentStreamChunk;
    }

}
