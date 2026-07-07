using ClawCode.Core.Observability;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.TestHelpers
{
    /// <summary>
    /// 假的审批回调:不弹窗,只记录调用 + 返回预设决策。
    /// 测试 ReadFileTool 越界流程时用 —— 模拟"用户批准/拒绝"两种路径。
    /// </summary>
    public sealed class FakeApprovalCallback : IFrameworkApprovalCallback
    {
        // 记录通用审批调用(Phase 7 才会真用,这里先记录)
        public List<(string ToolName, string ArgsJson)> ApprovalCalls { get; } = new();

        // 记录越界访问审批调用:ReadFileTool 主要走这个
        // 含可选 diffPreview:Edit 越界传,其它工具 null
        public List<(string Operation, string Path, string? DiffPreview)> WorkspaceCalls { get; } = new();

        // 预设决策:测试可以改这两个值模拟"用户批准/拒绝"
        public ToolApprovalDecision NextWorkspaceDecision { get; set; } = new(true, "fake-approve");
        public bool NextApprovalResult { get; set; } = true;

        public ValueTask<bool> RequestApprovalAsync(string toolName, string argumentJson, CancellationToken cancellationToken = default)
        {
            ApprovalCalls.Add((toolName, argumentJson));
            return ValueTask.FromResult(NextApprovalResult);
        }

        public ValueTask<ToolApprovalDecision> RequestOutsideWorkspaceAccessAsync(
            string operation,
            string path,
            string? diffPreview = null,
            CancellationToken cancellationToken = default)
        {
            WorkspaceCalls.Add((operation, path, diffPreview));
            return ValueTask.FromResult(NextWorkspaceDecision);
        }
    }
}
