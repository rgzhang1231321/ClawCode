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
    /// AwaitReply 工具 —— LLM 用来阻塞等待某个 SendMessage 的回复,最多等 timeoutSeconds 秒。Phase 2.4 引入。
    /// </summary>
    /// <remarks>
    /// 配合 SendMessage 使用:SendMessage 返 ack token → AwaitReply(token) 拿回复文本。
    /// 超时 / agent 挂了 → 返 <c>"[Error] AwaitReply failed: ..."</c>,不抛。description 中英双语(plan 设计原则 #4)。
    /// </remarks>
    public sealed class AwaitReplyTool
    {
        private readonly ITeamBus _bus;
        private readonly IFrameworkTrace? _trace;
        private readonly TimeSpan _defaultReplyTimeout;

        public AwaitReplyTool(ITeamBus bus, IFrameworkTrace? trace = null, TimeSpan? defaultReplyTimeout = null)
        {
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            _trace = trace;
            _defaultReplyTimeout = defaultReplyTimeout ?? TimeSpan.FromSeconds(60);
        }

        public static AIFunction Create(ITeamBus bus, IFrameworkTrace? trace = null, TimeSpan? defaultReplyTimeout = null)
        {
            return AIFunctionFactory.Create(
                new AwaitReplyTool(bus, trace, defaultReplyTimeout).RunAwaitReplyAsync,
                name: "AwaitReply",
                description:
                    "Block and wait for the reply to a prior SendMessage, up to timeoutSeconds. Pass the ack token that SendMessage " +
                    "returned. Returns the reply body on success. On timeout / target failure returns '[Error] AwaitReply failed: ...' " +
                    "(never throws). Use this only AFTER SendMessage.\n" +
                    "阻塞等待某个 SendMessage 的回复,最多等 timeoutSeconds 秒。传 SendMessage 返回的 ack token。成功返回回复正文。" +
                    "超时 / 目标 agent 失败返 [Error] 不抛。只在 SendMessage 之后使用。");
        }

        [Description(
            "Block and wait for the reply to a prior SendMessage (by ack token), up to timeoutSeconds. Returns reply body. Never throws.\n" +
            "凭 ack token 阻塞等待 SendMessage 的回复,最多等 timeoutSeconds 秒,返回回复正文,不抛异常。")]
        public async Task<string> RunAwaitReplyAsync(
            [Description("SendMessage 返回的 ack token。The ack token returned by SendMessage.")]
            string ackToken,
            [Description("最多等多少秒,默认 60。Max seconds to wait, default 60.")]
            int timeoutSeconds = 60,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            if (string.IsNullOrWhiteSpace(ackToken))
                return "[Error] AwaitReply failed: 'ackToken' must be non-empty (get it from SendMessage).";

            var timeout = timeoutSeconds > 0
                ? TimeSpan.FromSeconds(Math.Min(timeoutSeconds, 3600))
                : _defaultReplyTimeout;

            if (_trace is not null)
                _ = _trace.PublishAsync(new ToolInvoking("AwaitReply", $"ack={ackToken}, timeout={timeout.TotalSeconds:F0}s"), ct);

            try
            {
                var reply = await _bus.AwaitReplyAsync(ackToken, timeout, ct).ConfigureAwait(false);
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("AwaitReply", IsError: false, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Reply from {reply.From}]: {reply.Body}";
            }
            catch (TeamException tex)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("AwaitReply", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Error] AwaitReply failed ({tex.Reason}): {tex.Message}";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("AwaitReply", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return "[Error] AwaitReply failed: operation cancelled by caller.";
            }
            catch (Exception ex)
            {
                sw.Stop();
                if (_trace is not null)
                    _ = _trace.PublishAsync(new ToolCompleted("AwaitReply", IsError: true, sw.ElapsedMilliseconds), CancellationToken.None);
                return $"[Error] AwaitReply failed: {ex.GetType().Name}: {ex.Message}";
            }
        }
    }
}
