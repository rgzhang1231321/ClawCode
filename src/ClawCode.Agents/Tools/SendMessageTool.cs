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
    /// SendMessage 工具 —— LLM 用来给 team 里另一个命名 agent 发消息并要求回复。立即返 ack token,
    /// 不阻塞;用 <see cref="AwaitReplyTool"/> 等回复。Phase 2.4 引入,对应 plan §2.4。
    /// </summary>
    /// <remarks>
    /// **失败语义**(对齐 OrchestrateTool):agent 未注册 / body 空 / 内部异常 → 返 <c>"[Error] SendMessage failed: ..."</c>,
    ///   **不抛**。trace 走已有 ToolInvoking / ToolCompleted(plan §不引入新事件类型)。
    /// **多语言定位**(plan 设计原则 #4):description 中英双语。
    /// </remarks>
    public sealed class SendMessageTool
    {
        private readonly ITeamBus _bus;
        private readonly IFrameworkTrace? _trace;

        public SendMessageTool(ITeamBus bus, IFrameworkTrace? trace = null)
        {
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            _trace = trace;
        }

        public static AIFunction Create(ITeamBus bus, IFrameworkTrace? trace = null)
        {
            return AIFunctionFactory.Create(
                new SendMessageTool(bus, trace).RunSendAsync,
                name: "SendMessage",
                description:
                    "Send a message to ANOTHER named agent in the team and request a reply. Returns an ack token IMMEDIATELY " +
                    "(does NOT block); then call AwaitReply(token, timeoutSeconds) to get the reply. The target agent must be " +
                    "registered in appsettings.json Workflow:Agents[]. On failure returns '[Error] SendMessage failed: ...' (never throws).\n" +
                    "向 team 里另一个命名 agent 发送消息并要求回复。立即返回 ack token(不阻塞),随后用 " +
                    "AwaitReply(token, timeoutSeconds) 取回复。目标 agent 必须在 appsettings.json 的 Workflow:Agents[] 里注册。失败返 [Error] 不抛。");
        }

        [Description(
            "Send a message to another named team agent and request a reply. Returns an ack token immediately; " +
            "use AwaitReply(token) to fetch the reply. Never blocks, never throws.\n" +
            "向 team 里另一命名 agent 发消息并要求回复,立即返回 ack token,用 AwaitReply 取回复,不阻塞不抛异常。")]
        public async Task<string> RunSendAsync(
            [Description("接收方 agent 名字,必须在 NamedAgentRegistry / Workflow:Agents[] 里注册过。Target agent name, must be registered.")]
            string toAgent,
            [Description("消息正文。The message body to send.")]
            string body,
            [Description("是否要求回复(几乎总是 true)。Whether a reply is required (almost always true).")]
            bool requireReply = true,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            if (string.IsNullOrWhiteSpace(toAgent))
                return "[Error] SendMessage failed: 'toAgent' must be a non-empty registered agent name.";
            if (string.IsNullOrWhiteSpace(body))
                return "[Error] SendMessage failed: 'body' must be a non-empty message.";

            if (_trace is not null)
                _ = _trace.PublishAsync(new ToolInvoking("SendMessage", $"to={toAgent}, len={body.Length}"), ct);

            try
            {
                var ackToken = await _bus.SendAsync(toAgent, body, requireReply, ct).ConfigureAwait(false);
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("SendMessage", IsError: false, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[SendMessage dispatched: to={toAgent}, ackToken={ackToken}. " +
                       $"Call AwaitReply(\"{ackToken}\", timeoutSeconds) to get the reply.]";
            }
            catch (TeamException tex)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("SendMessage", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Error] SendMessage failed ({tex.Reason}): {tex.Message}";
            }
            catch (Exception ex)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("SendMessage", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Error] SendMessage failed: {ex.GetType().Name}: {ex.Message}";
            }
        }
    }
}
