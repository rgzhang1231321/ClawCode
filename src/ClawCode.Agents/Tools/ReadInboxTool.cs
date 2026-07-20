using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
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
    /// ReadInbox 工具 —— LLM 用来读取指定 agent 的未读收件箱。drain 语义:读后清空。Phase 2.4 引入。
    /// </summary>
    /// <remarks>
    /// 读走的是"现在已在通道里"的消息(含 Broadcast 投递 + SendMessage 的回复),不等新消息。
    /// 失败返 <c>"[Error] ReadInbox failed: ..."</c>,不抛。description 中英双语(plan 设计原则 #4)。
    /// </remarks>
    public sealed class ReadInboxTool
    {
        private readonly ITeamBus _bus;
        private readonly IFrameworkTrace? _trace;

        public ReadInboxTool(ITeamBus bus, IFrameworkTrace? trace = null)
        {
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            _trace = trace;
        }

        public static AIFunction Create(ITeamBus bus, IFrameworkTrace? trace = null)
        {
            return AIFunctionFactory.Create(
                new ReadInboxTool(bus, trace).RunReadInboxAsync,
                name: "ReadInbox",
                description:
                    "Read (and clear) the unread inbox for a given agent. Drain semantics: after reading, the inbox is emptied, " +
                    "so the next ReadInbox only shows messages that arrived since. Returns the messages (broadcasts + replies) as text. " +
                    "On failure returns '[Error] ReadInbox failed: ...' (never throws).\n" +
                    "读取指定 agent 的未读收件箱。drain 语义:读后清空,下次 Read 只看到新到的。返回收到的消息" +
                    "(广播 + 回复)的文本。失败返 [Error] 不抛。");
        }

        [Description(
            "Read and clear the unread inbox for a given agent (drain: read once, then emptied). Returns messages as text. Never throws.\n" +
            "读取并清空指定 agent 的未读收件箱(drain:读一次后清空),返回消息文本,不抛异常。")]
        public async Task<string> RunReadInboxAsync(
            [Description("agent 名字。The agent name whose inbox to read.")]
            string agentName,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            if (string.IsNullOrWhiteSpace(agentName))
                return "[Error] ReadInbox failed: 'agentName' must be non-empty.";

            if (_trace is not null)
                _ = _trace.PublishAsync(new ToolInvoking("ReadInbox", $"agent={agentName}"), ct);

            try
            {
                var messages = await _bus.ReadInboxAsync(agentName, ct).ConfigureAwait(false);
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("ReadInbox", IsError: false, sw.ElapsedMilliseconds), CancellationToken.None);

                if (messages.Count == 0)
                    return $"[Inbox for '{agentName}' is empty (no unread messages).]";

                var sb = new StringBuilder();
                sb.Append($"[Inbox for '{agentName}': {messages.Count} message(s)]\n");
                int i = 1;
                foreach (var m in messages)
                {
                    var kind = m.IsReply ? "reply" : "message";
                    sb.Append($"  {i++}. [{kind}] from={m.From} at {m.SentAt:HH:mm:ss}: {m.Body}\n");
                }
                return sb.ToString();
            }
            catch (TeamException tex)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("ReadInbox", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Error] ReadInbox failed ({tex.Reason}): {tex.Message}";
            }
            catch (Exception ex)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("ReadInbox", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Error] ReadInbox failed: {ex.GetType().Name}: {ex.Message}";
            }
        }
    }
}
