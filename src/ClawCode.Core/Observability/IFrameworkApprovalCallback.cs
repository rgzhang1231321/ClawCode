
using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Observability
{
    /// <summary>
    /// 工具调用审批回调。由 UI/Gateway 层实现。
    /// GateWay 实现走Http 推消息等浏览器回复
    /// Agent 项目不关心怎么实现,只 await 这个接口拿到 true/false 即可
    /// Y4+ 当前用法:
    ///   - RequestApprovalAsync —— 通用工具审批,Bash/PowerShell(走 MAF ToolApprovalRequestContent)用
    ///   - RequestOutsideWorkspaceAccessAsync —— 越界访问审批,Write/Edit 越界写 + Bash/PowerShell cwd 越界用
    ///   读类工具(Read/Glob/Grep)Y4 起直接放行,不调本接口(改由 SensitivePathMatcher 决定是否走 RequestOutsideWorkspaceAccessAsync)
    /// </summary>
    public interface IFrameworkApprovalCallback
    {

        /// <summary>
        /// 通用审批:工具调用时由 MAF ToolApprovalRequestContent 触发。
        /// 当前用在 BashTool / PowerShellTool(policy 决议为 Ask 时必调此方法)。
        /// 再即将调用某个工具钳询问是否放行。返回 true= 继续执行 false=阻断
        /// 实现应该:
        /// 1. 先publish AwaitingApproval 到 IFrameworkTrace(让UI显示”等待审批”)
        /// 2. 等用户决定
        /// 3. publish ApprovalResolved 回去
        /// 4. 返回结果
        /// </summary>
        /// <param name=”toolName”>触发的工具名</param>
        /// <param name=”argumentJson”>工具参数 JSON 字符串</param>
        /// <param name=”cancellationToken”>取消令牌</param>
        /// <returns></returns>
        ValueTask<bool> RequestApprovalAsync(string toolName, string argumentJson, CancellationToken cancellationToken = default);

        /// <summary>
        /// 请求批准访问工作区根目录之外的文件或目录。
        /// 文件工具(Read/Write/Edit/Glob/Grep)在自己的代码里直接调 —— 不走 MAF 流。
        /// </summary>
        /// <param name="operation">操作类型:read / read-sensitive / write / write-sensitive / edit / edit-sensitive / glob-sensitive / grep-sensitive</param>
        /// <param name="path">WorkspacePathResolver 解析后的绝对路径</param>
        /// <param name="diffPreview">
        /// 可选的人类可读 diff 预览(Edit 越界时传),UI 在用户决定前展示"会改成什么样"。
        /// 默认 null(原 5 个工具不传)—— Read/Glob/Grep 不做 diff 预览。
        /// </param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <returns>决策:Approved=true 放行,false 拒绝(Reason 给 LLM 看)</returns>
        ValueTask<ToolApprovalDecision> RequestOutsideWorkspaceAccessAsync(
            string operation,
            string path,
            string? diffPreview = null,
            CancellationToken cancellationToken = default);
    }
    /// <summary>
    /// 一次审批决策。
    /// record class(不是 struct)—— 可能跨 await 传递,值类型在异步栈上不安全。
    /// </summary>
    /// <param name="Approved">是否批准</param>
    /// <param name="Reason">可选的人类可读理由。拒绝时给 LLM 一段文字说明它为什么被拒,方便 LLM 调整策略</param>
    public sealed record ToolApprovalDecision(bool Approved, string? Reason = null);
}
