using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using Spectre.Console;
using System;
using System.Threading;
using System.Threading.Tasks;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.TUI.Approval
{
    /// <summary>
    /// <see cref="IPlanApprovalCallback"/> 的 TUI 实现 -- 把 plan 展示给用户,问 approve / reject,
    /// reject 时强制收集反馈(给 LLM 优化)。
    /// </summary>
    /// <remarks>
    /// 设计要点:
    ///   1) 用 Spectre.Console(Panel + SelectionPrompt + TextPrompt),跟 <see cref="AskUserQuestionTool"/> 同款
    ///      -- 不走 <see cref="TuiApprovalCallback"/> 的 Console.WriteLine + ReadLine,plan 是结构化文本,
    ///      用 Panel 渲染更清晰
    ///   2) 不持 <c>ConsoleGate.Sync</c> 跨 await -- 跟 AskUserQuestionTool 一致,roadmap 明确警告 Task.Run
    ///      内持锁死锁。Spectre.Console 自己有控制台锁
    ///   3) Ctrl+C -> ShowAsync 抛 OCE -> 透传给 ExitPlanModeTool(它 trace 一下 [cancelled by user] 然后抛)
    ///   4) 不 publish plan 原文到 trace -- 可能很长,只让 UI 在面板里展示
    /// </remarks>
    public sealed class TuiPlanApprovalCallback : IPlanApprovalCallback
    {
        private readonly IFrameworkTrace? _trace;

        public TuiPlanApprovalCallback(IFrameworkTrace? trace = null)
        {
            _trace = trace;
        }

        public async ValueTask<PlanApprovalResult> ApprovePlanAsync(string plan, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(plan))
            {
                // ExitPlanModeTool 已经做过参数校验,这里是防御性兜底
                return new PlanApprovalResult(false, "Plan is empty.");
            }

            // 1) 用 Panel 展示 plan(完整内容,不截断 -- Spectre Panel 支持滚动)
            //   Markup.Escape 防 plan 里的 [ 触发 Spectre 标记解析
            //   长 plan 用 Panel 会被截断到控制台高度 -- 留个 follow-up:后续加分页器
            var panel = new Panel(Markup.Escape(plan))
                .Header("[yellow]Plan[/]")
                .Border(BoxBorder.Rounded)
                .Expand();
            AnsiConsole.Write(panel);

            // 2) SelectionPrompt 让用户选 approve / reject
            //   选项用 Markup.Escape 转义,虽然我们的字符串不含特殊字符,保持一致
            var choice = await new SelectionPrompt<string>()
                .Title("[bold]Approve this plan?[/]")
                .AddChoices("approve", "reject (with feedback)")
                .UseConverter(Markup.Escape)
                .ShowAsync(AnsiConsole.Console, cancellationToken)
                .ConfigureAwait(false);

            if (choice == "approve")
            {
                await PublishTraceAsync(new PlanModeExited(true, null), cancellationToken).ConfigureAwait(false);
                return new PlanApprovalResult(true, null);
            }

            // 3) reject -- 强制收集反馈(不让 LLM 拿空反馈卡住)
            //   Validate 强制非空 + 非纯空白
            string feedback;
            try
            {
                feedback = await new TextPrompt<string>("[red]Feedback[/] (why rejected / what to change):")
                    .Validate(s => !string.IsNullOrWhiteSpace(s), "Feedback cannot be empty -- give the agent something to refine.")
                    .ShowAsync(AnsiConsole.Console, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 用户在反馈输入阶段 Ctrl+C -- 视作 reject + cancelled 反馈
                //   ExitPlanModeTool 收到 OCE 透传,直接抛给 ChatLoop
                throw;
            }

            await PublishTraceAsync(new PlanModeExited(false, feedback), cancellationToken).ConfigureAwait(false);
            return new PlanApprovalResult(false, feedback);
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
                // trace 失败不影响主流程
            }
        }
    }
}