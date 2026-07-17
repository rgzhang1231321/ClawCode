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
    /// EnterPlanMode 工具 -- LLM 在非平凡实现任务前主动调,进入 plan mode(只读探索阶段)。
    /// </summary>
    /// <remarks>
    /// 行为:
    ///   1) 调 <see cref="PlanModeState.Enter"/> 翻 active=true(幂等:已 active 只刷新时间)
    ///   2) publish <see cref="FrameworkEvent.PlanModeEntered"/> trace 事件
    ///   3) 返回提示字符串,告知 LLM 哪些工具仍可用(只读) + 怎么退出(调 ExitPlanMode)
    ///
    /// 跟 <see cref="ExitPlanModeTool"/> 配对:Enter 进,Exit 出(带 plan 等用户审批)。
    /// 写工具门禁由 5 个工具自己检查 <see cref="PlanModeState.IsPlanModeActive"/>,本工具只翻状态。
    /// </remarks>
    public sealed class EnterPlanModeTool
    {
        private readonly PlanModeState _state;
        private readonly IFrameworkTrace? _trace;

        public EnterPlanModeTool(PlanModeState state, IFrameworkTrace? trace = null)
        {
            _state = state ?? throw new ArgumentNullException(nameof(state));
            _trace = trace;
        }

        public static AIFunction Create(PlanModeState state, IFrameworkTrace? trace = null)
        {
            return AIFunctionFactory.Create(
                new EnterPlanModeTool(state, trace).EnterPlanModeAsync,
                name: "EnterPlanMode",
                description: "Enter plan mode for non-trivial implementation tasks (multi-file changes, architecture decisions, unclear requirements). " +
                    "While in plan mode, write tools (Write/Edit/Bash/PowerShell/RunScript) are BLOCKED -- you can only use read-only tools (Read/Glob/Grep/Explore/Subagent) to investigate. " +
                    "When your plan is ready, call ExitPlanMode(plan) to request user approval. " +
                    "Do NOT enter plan mode for trivial tasks (typo fix, single-line change, clear instructions).");
        }

        [Description("Enter plan mode. Returns instructions on what tools are available and how to exit.")]
        public Task<string> EnterPlanModeAsync(
            [Description("Short reason for entering plan mode (e.g. 'implementing feature X', 'refactoring auth module'). For trace/UI display.")]
            string? reason = null,
            CancellationToken cancellationToken = default)
        {
            var wasActive = _state.IsPlanModeActive();
            _state.Enter();

            // fire-and-forget trace publish -- 跟 TuiApprovalCallback 同模式
            //   不 await:trace 不应阻塞工具返回;trace 实现内部已有缓冲,丢失可接受
            if (_trace is not null)
            {
                _ = _trace.PublishAsync(new PlanModeEntered(reason), cancellationToken);
            }

            if (wasActive)
            {
                return Task.FromResult(
                    "[Already in plan mode. Time refreshed.] " +
                    "Read-only tools (Read/Glob/Grep/Explore/Subagent) available. " +
                    "Call ExitPlanMode(plan) when ready for user approval.");
            }

            return Task.FromResult(
                "[Plan mode entered.] " +
                "Read-only tools (Read/Glob/Grep/Explore/Subagent) available. " +
                "Write tools (Write/Edit/Bash/PowerShell/RunScript) are BLOCKED until you exit plan mode. " +
                "Investigate the codebase, then call ExitPlanMode(plan) with a complete markdown plan for user approval.");
        }
    }
}