using System.Threading;
using System.Threading.Tasks;
using ClawCode.Agents.Team;
using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Core.Team;
using ClawCode.Tests.TestHelpers;
using Xunit;

namespace ClawCode.Tests.Team;

public class SendMessageToolTests
{
    [Fact]
    public async Task Returns_Dispatched_String_With_Ack_Token_On_Success()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult($"echo:{body}"),
            inbox: inbox);

        var result = await new SendMessageTool(bus).RunSendAsync(toAgent: "Worker", body: "hello");

        Assert.StartsWith("[SendMessage dispatched:", result);
        Assert.Contains("to=Worker", result);
        Assert.Contains("ackToken=", result);
    }

    [Fact]
    public async Task Returns_Error_String_For_Empty_Target()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult("x"),
            inbox: inbox);

        var result = await new SendMessageTool(bus).RunSendAsync(toAgent: "", body: "hello");

        Assert.StartsWith("[Error]", result);
        Assert.Contains("SendMessage failed", result);
    }

    [Fact]
    public async Task Returns_Error_String_For_Empty_Body()
    {
        var inbox = new ChannelTeamInbox();
        var bus = new InProcessTeamBus(
            selfAgentName: "Main",
            sendToAgent: (toName, body, ct) => Task.FromResult("x"),
            inbox: inbox);

        var result = await new SendMessageTool(bus).RunSendAsync(toAgent: "Worker", body: "   ");

        Assert.StartsWith("[Error]", result);
        Assert.Contains("'body'", result);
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

        await new SendMessageTool(bus, trace).RunSendAsync(toAgent: "Worker", body: "ping");

        var events = trace.ReadAllPublished();
        Assert.Contains(events, e => e is FrameworkEvent.ToolInvoking ti && ti.ToolName == "SendMessage");
        Assert.Contains(events, e => e is FrameworkEvent.ToolCompleted tc && tc.ToolName == "SendMessage");
    }
}
