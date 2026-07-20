using System;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Agents.Team;
using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;
using Xunit;

namespace ClawCode.Tests.Team;

public class AwaitReplyToolTests
{
    [Fact]
    public async Task Returns_Reply_Text_On_Success()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult($"answer-to:{body}"),
            inbox: inbox);

        var ack = await bus.SendAsync("Worker", "question", requireReply: true, CancellationToken.None);
        var result = await new AwaitReplyTool(bus).RunAwaitReplyAsync(ackToken: ack, timeoutSeconds: 5);

        Assert.StartsWith("[Reply from Worker]:", result);
        Assert.Contains("answer-to:question", result);
    }

    [Fact]
    public async Task Returns_Error_String_For_Empty_AckToken()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox);

        var result = await new AwaitReplyTool(bus).RunAwaitReplyAsync(ackToken: "", timeoutSeconds: 1);

        Assert.StartsWith("[Error]", result);
        Assert.Contains("'ackToken'", result);
    }

    [Fact]
    public async Task Returns_Error_String_On_Timeout()
    {
        var inbox = new ChannelTeamInbox();
        var tcs = new TaskCompletionSource<string>();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => tcs.Task,
            inbox: inbox);

        var ack = await bus.SendAsync("Worker", "hang", requireReply: true, CancellationToken.None);
        var result = await new AwaitReplyTool(bus).RunAwaitReplyAsync(ackToken: ack, timeoutSeconds: 1);

        // timeout 走 TeamException -> 工具 catch 后返 [Error]
        Assert.StartsWith("[Error]", result);
        Assert.Contains("AwaitReply failed", result);
    }

    [Fact]
    public async Task Publishes_ToolInvoking_And_ToolCompleted_Events()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult("ok"),
            inbox: inbox);
        var trace = new FakeFrameworkTrace();

        var ack = await bus.SendAsync("Worker", "ping", requireReply: true, CancellationToken.None);
        await new AwaitReplyTool(bus, trace).RunAwaitReplyAsync(ackToken: ack, timeoutSeconds: 5);

        var events = trace.ReadAllPublished();
        Assert.Contains(events, e => e is FrameworkEvent.ToolInvoking ti && ti.ToolName == "AwaitReply");
        Assert.Contains(events, e => e is FrameworkEvent.ToolCompleted tc && tc.ToolName == "AwaitReply");
    }
}
