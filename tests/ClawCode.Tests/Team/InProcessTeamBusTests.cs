using System.Threading;
using System.Threading.Tasks;
using ClawCode.Agents.Team;
using ClawCode.Core.Team;
using Xunit;

namespace ClawCode.Tests.Team;

public class InProcessTeamBusTests
{
    [Fact]
    public async Task SendAsync_Returns_Ack_Token_Immediately_And_Delivers_Reply_To_Inbox()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult($"echo:{body}"),
            inbox: inbox);

        var ack = await bus.SendAsync("Worker", "ping", requireReply: true, CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(ack));
        // 后台 sendToAgent 跑完后把回复投递到 self inbox。给它点时间。
        TeamMessage? reply = null;
        for (var i = 0; i < 50; i++)
        {
            var drained = await bus.ReadInboxAsync("Main", CancellationToken.None);
            if (drained.Count > 0) { reply = drained[0]; break; }
            await Task.Delay(20);
        }
        Assert.NotNull(reply);
        Assert.True(reply!.IsReply);
        Assert.Equal("Worker", reply.From);
        Assert.Equal("Main", reply.To);
        Assert.Equal("echo:ping", reply.Body);
        Assert.Equal(ack, reply.AckToken);
        Assert.Equal(ack, reply.ReplyToAckToken);
    }

    [Fact]
    public async Task AwaitReplyAsync_Returns_Reply_When_Target_Completes()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult($"answer:{body}"),
            inbox: inbox);

        var ack = await bus.SendAsync("Worker", "hello", requireReply: true, CancellationToken.None);
        var reply = await bus.AwaitReplyAsync(ack, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(reply.IsReply);
        Assert.Equal("answer:hello", reply.Body);
        Assert.Equal(ack, reply.ReplyToAckToken);
    }

    [Fact]
    public async Task AwaitReplyAsync_Throws_TeamException_Timeout_On_Timeout()
    {
        var inbox = new ChannelTeamInbox();
        var tcs = new TaskCompletionSource<string>();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => tcs.Task, // 永不完成
            inbox: inbox);

        var ack = await bus.SendAsync("Worker", "hang", requireReply: true, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<TeamException>(() =>
            bus.AwaitReplyAsync(ack, TimeSpan.FromMilliseconds(100), CancellationToken.None));
        Assert.Equal(TeamFailureReason.Timeout, ex.Reason);
    }

    [Fact]
    public async Task AwaitReplyAsync_Throws_TeamException_AgentNotFound_For_Unknown_Token()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult("x"),
            inbox: inbox);

        var ex = await Assert.ThrowsAsync<TeamException>(() =>
            bus.AwaitReplyAsync("bogus-token", TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Equal(TeamFailureReason.AgentNotFound, ex.Reason);
    }

    [Fact]
    public async Task BroadcastAsync_Delivers_To_All_Known_Agents_Except_Self()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox,
            knownAgentNames: ["Main", "Worker1", "Worker2"]);

        await bus.BroadcastAsync("ann1", CancellationToken.None);

        var w1 = await bus.ReadInboxAsync("Worker1", CancellationToken.None);
        var w2 = await bus.ReadInboxAsync("Worker2", CancellationToken.None);
        var self = await bus.ReadInboxAsync("Main", CancellationToken.None);

        Assert.Single(w1);
        Assert.Equal("ann1", w1[0].Body);
        Assert.False(w1[0].IsReply);
        Assert.Equal("Main", w1[0].From);

        Assert.Single(w2);
        Assert.Equal("ann1", w2[0].Body);

        Assert.Empty(self); // broadcast 不给自己
    }

    [Fact]
    public async Task ReadInboxAsync_Drains_Messages_Read_Twice_Returns_Second_Batch_Only()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox,
            knownAgentNames: ["Main", "W1"]);

        await bus.BroadcastAsync("first", CancellationToken.None);
        await bus.BroadcastAsync("second", CancellationToken.None);

        var firstRead = await bus.ReadInboxAsync("W1", CancellationToken.None);
        Assert.Equal(2, firstRead.Count);

        await bus.BroadcastAsync("third", CancellationToken.None);
        var secondRead = await bus.ReadInboxAsync("W1", CancellationToken.None);
        Assert.Single(secondRead);
        Assert.Equal("third", secondRead[0].Body);
    }

    [Fact]
    public async Task ReadInboxAsync_Returns_Empty_List_When_No_Messages()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox);

        var result = await bus.ReadInboxAsync("NobodyHome", CancellationToken.None);
        Assert.Empty(result);
    }

    [Fact]
    public async Task SendAsync_Throws_TeamException_AgentNotFound_For_Empty_Target()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult("x"),
            inbox: inbox);

        var ex = await Assert.ThrowsAsync<TeamException>(() =>
            bus.SendAsync("", "body", true, CancellationToken.None));
        Assert.Equal(TeamFailureReason.AgentNotFound, ex.Reason);
    }
}
