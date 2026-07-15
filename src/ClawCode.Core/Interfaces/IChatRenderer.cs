using ClawCode.Core.Models;
using Microsoft.Extensions.AI;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Core.Interfaces
{
    /// <summary>
    /// Agent 流式输出的渲染契约。
    /// TUI 用 Spectre.Console 实现(ChatDisplay);未来 VSCode 扩展 / Gateway SSE / 测试 fake
    /// 各自实现一份 -- 上层(IChatLoop / VSCode webview bridge)只依赖此接口,不绑死 Spectre。
    /// </summary>
    /// <remarks>
    /// 设计原则:只放"吃 chunk 流 -> 渲染"这一件事。
    /// 用户输入提示、面板刷新、表格列宽这些 TUI 特有逻辑不进接口 -- 那是终端渲染层的事,
    /// VSCode webview 用不上,塞进来等于把 Spectre 假设泄漏到契约里。
    /// </remarks>
    public interface IChatRenderer
    {
        /// <summary>
        /// 流式渲染一轮 agent 回复。实现负责处理所有 chunk 子类型:
        /// <see cref="AgentStreamChunk.Text"/> / <see cref="AgentStreamChunk.Reasoning"/> /
        /// <see cref="AgentStreamChunk.ToolCall"/> / <see cref="AgentStreamChunk.ToolResult"/> /
        /// <see cref="AgentStreamChunk.Usage"/> / <see cref="AgentStreamChunk.AutoRetry"/> /
        /// <see cref="AgentStreamChunk.InputRequest"/> / <see cref="AgentStreamChunk.TurnComplete"/>。
        /// 遇到 <see cref="AgentStreamChunk.InputRequest"/> 时流会结束(无 TurnComplete),
        /// 实现应渲染审批 UI,缓存该 chunk 以便 <see cref="GetLastPendingInputRequestAsync"/> 取出,
        /// 然后由 ChatLoop 调 <see cref="ReadApprovalAsync"/> + IClawAgent.ContinueAsync 恢复。
        /// </summary>
        Task RenderStreamingAsync(
            IAsyncEnumerable<AgentStreamChunk> stream,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// 取出最近一次渲染的 InputRequest chunk(由 RenderStreamingAsync 缓存)。
        /// 调用方(ChatLoop)在 _agent.HasPendingInputRequest==true 时调这个拿到 req,
        /// 再调 <see cref="ReadApprovalAsync"/> 读用户 y/n。
        /// </summary>
        Task<AgentStreamChunk.InputRequest?> GetLastPendingInputRequestAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// 读用户审批响应。实现渲染选项菜单(单次 Approve / Always approve any args /
        /// Always approve these args / Deny),返回对应 <see cref="AIContent"/> 子类:
        ///   - <see cref="ToolApprovalResponseContent"/> -- 单次 y/n
        ///   - <see cref="AlwaysApproveToolApprovalResponseContent"/> -- standing rule(以后都放行)
        /// ChatLoop 拿到 response 后调 IClawAgent.ContinueAsync 恢复挂起的 agent。
        /// </summary>
        Task<AIContent> ReadApprovalAsync(
            AgentStreamChunk.InputRequest req,
            CancellationToken cancellationToken = default);
    }
}
