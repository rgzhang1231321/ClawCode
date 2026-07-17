using ClawCode.Core.Observability;
using Spectre.Console;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.TUI.Rendering
{
    public sealed class TracePanel
    {
        private const int MaxEnvents = 200; // 环形缓冲上限,防长会话把内存撑爆
        private readonly ConcurrentQueue<FrameworkEvent> _evevnt = new();
        public bool Enabled { get; set; } = false;     // 默认 false(不打扰),/trace on 打开
        private int _totalReceived;
        public int TotalReceived => Volatile.Read(ref _totalReceived);  // 累计总数(不受 MaxEvents 截断),给 /trace 状态行显示
        /// <summary>
        ///trace pump 每收到一条事件调一次(在后台线程)
        /// </summary>
        /// <param name="env"></param>
        public void Append(FrameworkEvent env)
        {
            Interlocked.Increment(ref _totalReceived);
            _evevnt.Enqueue(env);
            while (_evevnt.Count > MaxEnvents && _evevnt.TryDequeue(out _))
            {

            }
            if (Enabled)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine(FormatLine(env));
            }
        }
        /// <summary>
        /// Phase C:/checkpoint 命令用 —— 从缓冲里抓出所有 DecisionRecorded(顺序:enqueue 顺序)
        /// ConcurrentQueue.ToArray 是线程安全的快照,不会跟 Append 撞
        ///   注意:环形缓冲上限 200 条,长会话里老决策可能已经被挤掉了(预期行为,checkpoint 看的是"最近一段")
        /// </summary>
        public IReadOnlyList<FrameworkEvent.DecisionRecorded> SnapshotDecisions()
        {
            return _evevnt
                .ToArray()
                .OfType<FrameworkEvent.DecisionRecorded>()
                .ToList();
        }
        /// <summary>
        /// /trace 或 /trace snapshot 调:把缓冲里的事件一次性渲染成表格
        /// </summary>
        public void RenderSnapshot()
        {
            lock (ConsoleGate.Sync)
            {
                var snapshot = _evevnt.ToArray();
                if (snapshot.Length == 0)
                {
                    AnsiConsole.MarkupLine("[grey]暂无 trace 事件[/]");
                    return;
                }
                var table = new Table()
                    .Border(TableBorder.Rounded)
                    .BorderColor(Color.Grey)
                    .AddColumn(new TableColumn("[grey]#[/]").Width(5))
                    .AddColumn(new TableColumn("[grey]时间[/]").Width(14))
                    .AddColumn(new TableColumn("[grey]事件[/]").Width(18))
                    .AddColumn(new TableColumn("[grey]详情[/]"));

                for (int i = 0; i < snapshot.Length; i++)
                {
                    var (kind, detail) = FormatKindAndDetail(snapshot[i]);
                    table.AddRow(
                        (i + 1).ToString(),
                        snapshot[i].Timestamp.ToLocalTime().ToString("HH:mm:ss.fff"),
                        Markup.Escape(kind),                        // Escape:事件名虽是常量,但养成习惯,防未来含 [ ]
                        Markup.Escape(detail));                     // detail 含 LLM 文本/路径,必须 Escape
                }
                AnsiConsole.Write(table);
            }
        }

        // 单行格式(实时追加用):[时间] 事件名 详情,带颜色
        private static string FormatLine(FrameworkEvent evt)
        {
            var (kind, detail) = FormatKindAndDetail(evt);
            return $"[dim]{evt.Timestamp.ToLocalTime():HH:mm:ss.fff}[/] [yellow]{Markup.Escape(kind)}[/] [grey]{Markup.Escape(detail)}[/]";
        }

        // 把我们的 7 种 FrameworkEvent 各映射成 (事件名, 详情串)
        //   你 Phase 8 publish 的就这 6 种 + Phase C 的 DecisionRecorded,跟 FrameworkEvent.cs 一一对应
        //   Truncate 防超长 text/args 把表格/行撑爆
        private static (string kind, string detail) FormatKindAndDetail(FrameworkEvent evt) => evt switch
        {
            SessionStarted s => ("session.started", $"agent={s.AgentId.Value} session={s.SessionId.Value}"),
            TextEmitted t => ("text.emitted", Truncate(t.Content, 60)),
            ToolInvoking t => ("tool.invoking", $"{t.ToolName}({Truncate(t.ArgumentsJson, 40)})"),
            ToolCompleted t => ("tool.completed", $"{t.ToolName} ok={!t.IsError} {t.ElapsedMs}ms"),
            AwaitingApproval a => ("approval.await", a.ToolName),
            ApprovalResolved r => ("approval.resolved", $"{r.ToolName} approved={r.Approved}"),
            DecisionRecorded d => ("decision", $"{d.Decision} → {d.Outcome} | {Truncate(d.Context, 50)}{(d.DurationMs > 0 ? $" ({d.DurationMs}ms)" : "")}"),
            InputRequestEmitted i => ("input.request", $"{i.ToolName} req={Truncate(i.RequestId, 12)}"),
            InputRequestResolved r => ("input.resolved", $"req={Truncate(r.RequestId, 12)} outcome={r.Outcome}"),
            BackgroundTaskLaunched l => ("bg.task.launched", $"id={l.TaskId} {Truncate(l.Description, 50)}"),
            BackgroundTaskCompleted c => ("bg.task.completed", $"id={c.TaskId} status={c.Status} {c.ElapsedMs}ms"),
            PlanModeEntered e => ("plan.entered", e.Reason is null ? "(no reason)" : Truncate(e.Reason, 50)),
            PlanModeApprovalRequested r => ("plan.approval.requested", $"len={r.PlanLength} preview={Truncate(r.PlanPreview, 40)}"),
            PlanModeExited x => ("plan.exited", $"approved={x.Approved}{(x.Feedback is not null ? " feedback=" + Truncate(x.Feedback, 40) : "")}"),
            _ => (evt.GetType().Name, ""),         // 兜底:未来加新事件不漏
        };

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
    }
}
