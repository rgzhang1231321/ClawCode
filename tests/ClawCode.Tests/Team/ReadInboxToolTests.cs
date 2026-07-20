using System.Threading;
using System.Threading.Tasks;
using ClawCode.Agents.Team;
using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;
using Xunit;

namespace ClawCode.Tests.Team;

public class ReadInboxToolTests
{
    [Fact]
    public async Task Returns_Empty_Message_For_Agent_With_No_Messages()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox);

        var result = await new ReadInboxTool(bus).RunReadInboxAsync(agentName: "Nobody");

        Assert.Contains("is empty", result);
        Assert.Contains("Nobody", result);
    }

    [Fact]
    public async Task Returns_Formatted_Message_List_When_Inbox_Has_Messages()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox,
            knownAgentNames: ["Main", "W1"]);

        await bus.BroadcastAsync("hello", CancellationToken.None);
        await bus.BroadcastAsync("world", CancellationToken.None);

        var result = await new ReadInboxTool(bus).RunReadInboxAsync(agentName: "W1");

        Assert.Contains("2 message(s)", result);
        Assert.Contains("hello", result);
        Assert.Contains("world", result);
        Assert.Contains("from=Main", result);
    }

    [Fact]
    public async Task Read_Twice_Second_Time_Is_Empty_Due_To_Drain_Semantics()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox,
            knownAgentNames: ["Main", "W1"]);

        await bus.BroadcastAsync("once", CancellationToken.None);
        var tool = new ReadInboxTool(bus);

        var first = await tool.RunReadInboxAsync(agentName: "W1");
        var second = await tool.RunReadInboxAsync(agentName: "W1");

        Assert.Contains("once", first);
        Assert.Contains("is empty", second);
    }

    [Fact]
    public async Task Returns_Error_String_For_Empty_AgentName()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox);

        var result = await new ReadInboxTool(bus).RunReadInboxAsync(agentName: "");

        Assert.StartsWith("[Error]", result);
        Assert.Contains("ReadInbox failed", result);
    }
}
