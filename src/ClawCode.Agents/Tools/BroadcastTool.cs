using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.Team;
using Microsoft.Extensions.AI;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// Broadcast 工具 —— LLM 用来给 team 里所有命名 agent 广播一条消息,不要求回复。Phase 2.4 引入。
    /// </summary>
    /// <remarks>
    /// 广播消息落进每个 agent 的 inbox,由各自 ReadInbox 拉取。失败返 <c>"[Error] Broadcast failed: ..."</c>,不抛。
    /// description 中英双语(plan 设计原则 #4)。
    /// </remarks>
    public sealed class BroadcastTool
    {
        private readonly ITeamBus _bus;
        private readonly IFrameworkTrace? _trace;

        public BroadcastTool(ITeamBus bus, IFrameworkTrace? trace = null)
        {
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            _trace = trace;
        }

        public static AIFunction Create(ITeamBus bus, IFrameworkTrace? trace = null)
        {
            return AIFunctionFactory.Create(
                new BroadcastTool(bus, trace).RunBroadcastAsync,
                name: "Broadcast",
                description:
                    "Broadcast a message to ALL named agents in the team WITHOUT requesting a reply. Each agent receives it in " +
                    "its inbox and can pull it via ReadInbox(agentName). Use for announcements / shared context, not for Q&A " +
                    "(use SendMessage for that). On failure returns '[Error] Broadcast failed: ...' (never throws).\n" +
                    "向 team 里所有命名 agent 广播一条消息,不要求回复。每个 agent 在自己的 inbox 收到,用 ReadInbox(agentName) 拉取。" +
                    "适合公告 / 共享上下文,问答请用 SendMessage。失败返 [Error] 不抛。");
        }

        [Description(
            "Broadcast a message to all named team agents without requesting a reply. Each agent gets it in its inbox. Never throws.\n" +
            "向 team 里所有命名 agent 广播一条消息,不要求回复,每个 agent 在 inbox 收到,不抛异常。")]
        public async Task<string> RunBroadcastAsync(
            [Description("广播消息正文。The broadcast message body.")]
            string body,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            if (string.IsNullOrWhiteSpace(body))
                return "[Error] Broadcast failed: 'body' must be a non-empty message.";

            if (_trace is not null)
                _ = _trace.PublishAsync(new ToolInvoking("Broadcast", $"len={body.Length}"), ct);

            try
            {
                await _bus.BroadcastAsync(body, ct).ConfigureAwait(false);
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("Broadcast", IsError: false, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Broadcast delivered to all team agents ({sw.ElapsedMilliseconds}ms).]";
            }
            catch (TeamException tex)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("Broadcast", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Error] Broadcast failed ({tex.Reason}): {tex.Message}";
            }
            catch (Exception ex)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("Broadcast", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Error] Broadcast failed: {ex.GetType().Name}: {ex.Message}";
            }
        }
    }
}
