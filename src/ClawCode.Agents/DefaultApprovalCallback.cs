using ClawCode.Core.Observability;
using System;
using System.Threading.Tasks;

namespace ClawCode.Agents
{
    /// <summary>
    /// Phase 5 占位实现:任何审批请求都直接放行。
    /// Phase 7 会被 TuiApprovalCallback 替换(走 Spectre.Console 询问用户)。
    /// </summary>
    public class DefaultApprovalCallback : IFrameworkApprovalCallback
    {
        // 通用审批:Phase 7 之前不接 MAF 流,这里直接放行
        public ValueTask<bool> RequestApprovalAsync(
            string toolName,
            string argumentJson,
            CancellationToken cancellationToken)
        {
            return new ValueTask<bool>(true);
        }

        // 越界访问审批:Phase 5-6 直接放行(让 LLM 能读到 workspace 之外的文件)
        // Phase 7 接入 TuiApprovalCallback 后,这里会被替换成"问用户 y/n"
        public ValueTask<ToolApprovalDecision> RequestOutsideWorkspaceAccessAsync(
            string operation,
            string path,
            string? diffPreview = null,
            CancellationToken cancellationToken = default)
        {
            // Approved=true 不带 Reason —— 通过就是通过,无需解释
            // diffPreview 在 DefaultApprovalCallback 下被忽略(没 UI 展示)
            return new ValueTask<ToolApprovalDecision>(new ToolApprovalDecision(true));
        }
    }
}
