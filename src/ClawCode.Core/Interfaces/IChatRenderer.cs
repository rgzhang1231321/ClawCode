using ClawCode.Core.Models;

namespace ClawCode.Core.Interfaces
{
    /// <summary>
    /// Agent 流式输出的渲染契约。
    /// TUI 用 Spectre.Console 实现(ChatDisplay);未来 VSCode 扩展 / Gateway SSE / 测试 fake
    /// 各自实现一份 —— 上层(IChatLoop / VSCode webview bridge)只依赖此接口,不绑死 Spectre。
    /// </summary>
    /// <remarks>
    /// 设计原则:只放"吃 chunk 流 → 渲染"这一件事。
    /// 用户输入提示、面板刷新、表格列宽这些 TUI 特有逻辑不进接口 —— 那是终端渲染层的事,
    /// VSCode webview 用不上,塞进来等于把 Spectre 假设泄漏到契约里。
    /// </remarks>
    public interface IChatRenderer
    {
        /// <summary>
        /// 流式渲染一轮 agent 回复。实现负责处理所有 chunk 子类型:
        /// <see cref="AgentStreamChunk.Text"/> / <see cref="AgentStreamChunk.Reasoning"/> /
        /// <see cref="AgentStreamChunk.ToolCall"/> / <see cref="AgentStreamChunk.ToolResult"/> /
        /// <see cref="AgentStreamChunk.Usage"/> / <see cref="AgentStreamChunk.TurnComplete"/>。
        /// </summary>
        Task RenderStreamingAsync(
            IAsyncEnumerable<AgentStreamChunk> stream,
            CancellationToken cancellationToken = default);
    }
}
