using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using Microsoft.Extensions.AI;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// ExitPlanMode 工具 -- LLM 调用把 plan 交给用户审批。
    /// approve 后退出 plan mode(写工具解锁);reject 保留 active 并附用户反馈,LLM 继续优化。
    /// </summary>
    /// <remarks>
    /// 流程:
    ///   1) 参数校验:plan 非空 + 当前 in plan mode
    ///   2) state.SetPlan(plan) 存计划(供 UI 展示)
    ///   3) <b>PlanFileStore.Write(planId, plan) 落盘</b> -- 把 plan 写到
    ///      <c>~/.clawcode/plans/plan-&lt;planId&gt;.md</c>,LLM 后续可以引用路径
    ///      (失败不阻塞审批流程 -- 但返回值不包含路径,告知 LLM 落盘失败)
    ///   4) publish PlanModeApprovalRequested trace(只记长度 + 60 字符预览,不塞原文)
    ///   5) await IPlanApprovalCallback.ApprovePlanAsync(plan, ct) -- UI 弹审批 prompt
    ///   6) 分支:
    ///      - Approved -> state.Exit() + publish PlanModeExited(true, null) + 返 "[Plan approved]"
    ///        + 落盘成功时附上 plan 文件路径("Plan saved to: &lt;path&gt;")
    ///      - !Approved -> 留 active + publish PlanModeExited(false, feedback) + 返 "[Plan rejected] + feedback"
    ///        + 落盘成功时附上 plan 文件路径(LLM 可读回再优化,虽然 state.GetPlan 也存了)
    ///
    /// 落盘策略(覆盖同文件):同一次 plan mode 会话(Enter 后未 Exit)用同一份 PlanId,
    ///   多次 ExitPlanMode(reject 后重试)写到同一个文件。PlanId 在 PlanModeState.Enter 时生成,
    ///   reject 后再调 ExitPlanMode 不重新生成 -- 已存路径覆盖写。
    ///
    /// OCE 透传:
    ///   审批过程被 Ctrl+C 等取消时,IPlanApprovalCallback 抛 OCE,本工具不 swallow,
    ///   让 ChatLoop 接到 -- plan mode 状态保留(active 不动),下一轮 LLM 可以再调或继续探索。
    /// </remarks>
    public sealed class ExitPlanModeTool
    {
        private readonly PlanModeState _state;
        private readonly IPlanApprovalCallback _approval;
        private readonly PlanFileStore? _store;
        private readonly IFrameworkTrace? _trace;

        public ExitPlanModeTool(
            PlanModeState state,
            IPlanApprovalCallback approval,
            IFrameworkTrace? trace = null,
            PlanFileStore? store = null)
        {
            _state = state ?? throw new ArgumentNullException(nameof(state));
            _approval = approval ?? throw new ArgumentNullException(nameof(approval));
            _trace = trace;
            _store = store;
        }

        public static AIFunction Create(
            PlanModeState state,
            IPlanApprovalCallback approval,
            IFrameworkTrace? trace = null,
            PlanFileStore? store = null)
        {
            return AIFunctionFactory.Create(
                new ExitPlanModeTool(state, approval, trace, store).ExitPlanModeAsync,
                name: "ExitPlanMode",
                description: "Submit your plan for user approval. " +
                    "Pass a complete markdown plan covering: goal, files to modify, implementation steps, verification method, risks. " +
                    "If approved, plan mode exits and write tools (Write/Edit/Bash/PowerShell/RunScript) are unlocked. " +
                    "If rejected, you stay in plan mode and receive user feedback -- refine the plan and call ExitPlanMode again. " +
                    "The plan is persisted to ~/.clawcode/plans/plan-<shortid>.md on submission; the file path is included in the response. " +
                    "Must be in plan mode (call EnterPlanMode first).");
        }

        [Description("Submit plan for user approval. Plan must be a complete markdown document.")]
        public async Task<string> ExitPlanModeAsync(
            [Description("Complete markdown plan: goal, files to modify, steps, verification, risks.")]
            string plan,
            CancellationToken cancellationToken = default)
        {
            // 1) 参数校验
            if (string.IsNullOrWhiteSpace(plan))
            {
                return "[Error] ExitPlanMode requires a non-empty 'plan' argument.";
            }

            // 2) 状态校验 -- 必须 Enter 过
            if (!_state.IsPlanModeActive())
            {
                return "[Error] Not in plan mode. Call EnterPlanMode first.";
            }

            // 3) 存计划(供 UI / state 查询)
            _state.SetPlan(plan);

            // 4) 落盘到 ~/.clawcode/plans/plan-<planId>.md
            //    落盘失败不阻塞审批 -- 用户仍可审 + approve/reject;但返回值不附路径,LLM 知道落盘失败
            //    落盘成功则把路径存到 state,供 UI 展示 + 返回值引用
            var planId = _state.GetPlanId();
            string? planFilePath = null;
            if (_store is not null && !string.IsNullOrEmpty(planId))
            {
                try
                {
                    planFilePath = _store.Write(planId, plan, cancellationToken);
                    _state.SetPlanFilePath(planFilePath);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 落盘失败:不阻塞审批流程,只在返回值里告知 LLM 落盘失败
                    //   trace 也记一下,方便调试
                    planFilePath = null;
                    await PublishTraceAsync(
                        new PlanModeExited(false, $"[plan file save failed: {ex.Message}]"),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            // 5) publish trace -- 不塞原文(plan 可能很长),只记长度 + 60 字符预览
            var preview = plan.Length > 60 ? plan.Substring(0, 60) : plan;
            await PublishTraceAsync(new PlanModeApprovalRequested(plan.Length, preview), cancellationToken).ConfigureAwait(false);

            // 6) 调 UI 审批 -- OCE 透传给 ChatLoop,不 swallow
            PlanApprovalResult result;
            try
            {
                result = await _approval.ApprovePlanAsync(plan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 审批被外部 cancel:不翻状态,让 ChatLoop 决定下一步
                //   trace 记一下,方便调试
                await PublishTraceAsync(new PlanModeExited(false, "[cancelled by user]"), cancellationToken).ConfigureAwait(false);
                throw;
            }

            // 7) 分支处理
            if (result.Approved)
            {
                _state.Exit();
                await PublishTraceAsync(new PlanModeExited(true, null), cancellationToken).ConfigureAwait(false);
                return BuildApprovedResponse(planFilePath);
            }
            else
            {
                // reject -- 留 active,LLM 拿反馈继续优化
                //   反馈为空时兜底:不让 LLM 卡在"我不知道哪里错了"的状态
                var feedback = string.IsNullOrWhiteSpace(result.Feedback)
                    ? "No specific feedback provided. Refine your plan and try again."
                    : result.Feedback!;
                await PublishTraceAsync(new PlanModeExited(false, feedback), cancellationToken).ConfigureAwait(false);
                return BuildRejectedResponse(planFilePath, feedback);
            }
        }

        /// <summary>
        /// 拼接 approve 返回字符串 -- 落盘成功时附 plan 文件路径,
        /// 让 LLM 在后续回复中可以引用"我刚才提交的 plan 文件"具体路径。
        /// </summary>
        private static string BuildApprovedResponse(string? planFilePath)
        {
            var msg = "[Plan approved. Plan mode exited. Write tools (Write/Edit/Bash/PowerShell/RunScript) are now unlocked. " +
                "Proceed with implementation.]";
            if (!string.IsNullOrEmpty(planFilePath))
            {
                msg += $"\n\nPlan saved to: {planFilePath}";
            }
            return msg;
        }

        /// <summary>
        /// 拼接 reject 返回字符串 -- 包含 plan 文件路径(LLM 可读回 + 反馈再优化) + 用户反馈。
        /// 路径放在反馈前面,让 LLM 先看到"我刚改了哪份文件"再读 feedback。
        /// </summary>
        private static string BuildRejectedResponse(string? planFilePath, string feedback)
        {
            var msg = "[Plan rejected. Staying in plan mode.]";
            if (!string.IsNullOrEmpty(planFilePath))
            {
                msg += $"\n\nPlan saved to: {planFilePath}";
            }
            msg += $"\n\nUser feedback: {feedback}\n\n" +
                "Refine your plan based on the feedback, then call ExitPlanMode again with the revised plan.";
            return msg;
        }

        private async Task PublishTraceAsync(FrameworkEvent evt, CancellationToken ct)
        {
            if (_trace is null) return;
            try
            {
                await _trace.PublishAsync(evt, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // trace 失败不影响工具主流程 -- 跟 TuiApprovalCallback 同模式(fire-and-forget)
            }
        }
    }
}