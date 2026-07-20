using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Core.Team;

namespace ClawCode.Agents.Team
{
    /// <summary>
    /// <see cref="ITeamBus"/> 的进程内实现 —— 用 <see cref="ChannelTeamInbox"/>(per-agent bounded channel)
    /// 做 mailbox,用 <see cref="TaskCompletionSource{TResult}"/> 表做 ack → reply 匹配。Phase 2 引入。
    /// </summary>
    /// <remarks>
    /// **为什么自实现而不用 MAF**(project_clawcode_maf_discoveries 第 3 条):
    ///   <c>BackgroundAgentsProvider</c> 不是 callable API,无法从代码直接 send to peer。
    ///   本类**完全不碰** BackgroundAgentsProvider,只用 BCL(Channel / ConcurrentDictionary / TCS / Func)。
    ///
    /// **selfAgentName**:构造时绑定 —— "这个 bus 代表 agent X 的视角"。SendAsync 隐含 from=self,
    ///   回复投递到 self 的 inbox。ClawCode 进程通常只跑 1 个主 agent,self 就是它("Main")。
    ///
    /// **sendToAgent 委托**:把"给某命名 agent 跑一段消息、拿回复文本"这个动作注入进来 ——
    ///   装配层(AgentHost)传入 <c>NamedAgentRegistry.GetRequired(name)</c> + <c>agent.RunAsync</c> 的 lambda。
    ///   本类不引 <c>Microsoft.Agents.AI</c>(MAF 类型全在 lambda 里,由装配层持有),保持解耦。
    ///
    /// **SendAsync 不阻塞**:立即返 ack token;目标 agent 推理在 <see cref="Task.Run"/> 里后台跑,
    ///   完成后把回复 Deliver 到 self inbox + SetResult 唤醒等待的 <see cref="AwaitReplyAsync"/>。
    ///   sendToAgent 抛异常时 ack 永不来,AwaitReplyAsync 靠 timeout 收口(SendAsync 自身不抛)。
    /// </remarks>
    public sealed class InProcessTeamBus : ITeamBus
    {
        private readonly ChannelTeamInbox _inbox;
        private readonly string _selfAgentName;
        // (toAgentName, body, ct) -> replyText。装配层注入,内部调 named agent 的 RunAsync。
        private readonly Func<string, string, CancellationToken, Task<string>> _sendToAgent;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<TeamMessage>> _pendingAcks =
            new(StringComparer.Ordinal);
        // 已知 agent 名单 —— broadcast 时遍历投递。send 时把目标名加进来(动态发现)。
        private readonly ConcurrentDictionary<string, byte> _knownAgentNames =
            new(StringComparer.Ordinal);
        private readonly TimeSpan _defaultTimeout;

        /// <summary>
        /// 构造。
        /// </summary>
        /// <param name="selfAgentName">本 bus 代表的 agent 名字(回复投递目标)。</param>
        /// <param name="sendToAgent">给指定 agent 跑消息 + 返回回复文本的委托(装配层注入,内部走 MAF RunAsync)。</param>
        /// <param name="inbox">per-agent channel 收件箱容器。</param>
        /// <param name="knownAgentNames">可选:预注册的已知 agent 名单(供 broadcast 遍历);null = 只按 send 动态发现。</param>
        /// <param name="defaultTimeout">AwaitReply 未显式给超时时用;null = 60s。</param>
        public InProcessTeamBus(
            string selfAgentName,
            Func<string, string, CancellationToken, Task<string>> sendToAgent,
            ChannelTeamInbox inbox,
            IEnumerable<string>? knownAgentNames = null,
            TimeSpan? defaultTimeout = null)
        {
            if (string.IsNullOrWhiteSpace(selfAgentName))
                throw new ArgumentException("selfAgentName must be non-empty.", nameof(selfAgentName));
            _selfAgentName = selfAgentName;
            _sendToAgent = sendToAgent ?? throw new ArgumentNullException(nameof(sendToAgent));
            _inbox = inbox ?? throw new ArgumentNullException(nameof(inbox));
            _defaultTimeout = defaultTimeout ?? TimeSpan.FromSeconds(60);
            _knownAgentNames.TryAdd(_selfAgentName, 0);
            if (knownAgentNames is not null)
            {
                foreach (var n in knownAgentNames)
                {
                    if (!string.IsNullOrWhiteSpace(n)) _knownAgentNames.TryAdd(n, 0);
                }
            }
        }

        /// <inheritdoc />
        public Task<string> SendAsync(string toAgentName, string body, bool requireReply, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(toAgentName))
                throw TeamException.AgentNotFound(toAgentName ?? string.Empty);

            _knownAgentNames.TryAdd(toAgentName, 0);

            var ackToken = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<TeamMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingAcks[ackToken] = tcs;

            // 后台跑目标 agent,拿回复文本 → 包成 reply TeamMessage → Deliver 到 self inbox + 唤醒 await。
            //   不 await —— SendAsync 立即返 ack token,不阻塞调用方。
            _ = Task.Run(async () =>
            {
                try
                {
                    var replyText = await _sendToAgent(toAgentName, body, ct).ConfigureAwait(false);
                    var reply = new TeamMessage
                    {
                        From = toAgentName,
                        To = _selfAgentName,
                        Body = replyText,
                        AckToken = ackToken,
                        IsReply = true,
                        ReplyToAckToken = ackToken,
                    };
                    _inbox.Deliver(reply);
                    if (_pendingAcks.TryGetValue(ackToken, out var pending))
                    {
                        pending.TrySetResult(reply);
                    }
                }
                catch (Exception ex)
                {
                    // sendToAgent 挂了 —— 不能让 SendAsync 抛(它已返回)。把异常挂到 TCS,
                    //   AwaitReplyAsync 会拿到它(或在此之前先 timeout)。
                    if (_pendingAcks.TryGetValue(ackToken, out var pending))
                    {
                        pending.TrySetException(ex);
                    }
                }
            }, ct);

            return Task.FromResult(ackToken);
        }

        /// <inheritdoc />
        public Task BroadcastAsync(string body, CancellationToken ct)
        {
            foreach (var name in _knownAgentNames.Keys)
            {
                if (string.Equals(name, _selfAgentName, StringComparison.Ordinal))
                {
                    continue; // 不给自己广播
                }
                _inbox.Deliver(new TeamMessage
                {
                    From = _selfAgentName,
                    To = name,
                    Body = body,
                    AckToken = null,
                    IsReply = false,
                });
            }
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task<IReadOnlyList<TeamMessage>> ReadInboxAsync(string agentName, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(agentName))
                throw TeamException.AgentNotFound(agentName ?? string.Empty);
            return Task.FromResult(_inbox.DrainUnread(agentName));
        }

        /// <inheritdoc />
        public async Task<TeamMessage> AwaitReplyAsync(string ackToken, TimeSpan timeout, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(ackToken) || !_pendingAcks.TryGetValue(ackToken, out var tcs))
            {
                throw new TeamException(TeamFailureReason.AgentNotFound,
                    $"Unknown ack token '{ackToken}'. It must come from a prior SendMessage call in this session.");
            }

            var effectiveTimeout = timeout > TimeSpan.Zero ? timeout : _defaultTimeout;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                // Task.Delay 做超时臂 —— 谁先完成谁赢。
                var delayTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);
                var completed = await Task.WhenAny(tcs.Task, delayTask).ConfigureAwait(false);
                if (completed == tcs.Task)
                {
                    _pendingAcks.TryRemove(ackToken, out _);
                    return await tcs.Task.ConfigureAwait(false); // 若 TCS 是异常,这里 rethrow 给上层 Tool catch
                }

                // delayTask 先完成 —— 区分是用户取消还是超时
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                throw TeamException.Timeout(ackToken, effectiveTimeout);
            }
            finally
            {
                // 不再需要唤醒了(拿到 / 超时都清掉),避免 pending 表泄漏
                _pendingAcks.TryRemove(ackToken, out _);
            }
        }
    }
}
