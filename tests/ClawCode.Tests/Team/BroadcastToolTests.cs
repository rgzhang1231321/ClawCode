using System.Threading;
using System.Threading.Tasks;
using ClawCode.Agents.Team;
using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Tests.TestHelpers;
using Xunit;

namespace ClawCode.Tests.Team;

public class BroadcastToolTests
{
    [Fact]
    public async Task Returns_Delivered_String_On_Success()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox,
            knownAgentNames: ["Main", "W1", "W2"]);

        var result = await new BroadcastTool(bus).RunBroadcastAsync(body: "announcement");

        Assert.StartsWith("[Broadcast delivered", result);
        Assert.EndsWith("ms).]", result);
    }

    [Fact]
    public async Task Returns_Error_String_For_Empty_Body()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox);

        var result = await new BroadcastTool(bus).RunBroadcastAsync(body: "");

        Assert.StartsWith("[Error]", result);
        Assert.Contains("Broadcast failed", result);
        Assert.Contains("'body'", result);
    }

    [Fact]
    public async Task Publishes_ToolInvoking_And_ToolCompleted_Events()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult(""),
            inbox: inbox,
            knownAgentNames: ["Main", "W1"]);
        var trace = new FakeFrameworkTrace();

        await new BroadcastTool(bus, trace).RunBroadcastAsync(body: "hi");

        var events = trace.ReadAllPublished();
        Assert.Contains(events, e => e is FrameworkEvent.ToolInvoking ti && ti.ToolName == "Broadcast");
        Assert.Contains(events, e => e is FrameworkEvent.ToolCompleted tc && tc.ToolName == "Broadcast");
    }
}
