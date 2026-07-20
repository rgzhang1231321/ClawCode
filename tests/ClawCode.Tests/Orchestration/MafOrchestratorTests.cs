using System.Collections.Generic;
using System.Linq;
using ClawCode.Agents.Orchestration;
using ClawCode.Core.Orchestration;
using ClawCode.Tests.TestHelpers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Orchestration;

public class MafOrchestratorTests
{
    [Fact]
    public async Task Sequential_Runs_TwoAgent_Pipeline()
    {
        var (orchestrator, clients) = CreateOrchestrator(("Alpha", "alpha"), ("Beta", "beta"));
        var result = await orchestrator.RunAsync(Spec(OrchestrationKind.Sequential, ["Alpha", "Beta"]));

        Assert.True(result.Success, result.Error);
        Assert.True(result.Elapsed > TimeSpan.Zero);
        Assert.All(clients.Values, client => Assert.NotEmpty(client.Calls));
    }

    [Fact]
    public async Task Concurrent_Concat_Invokes_Two_Agents()
    {
        var (orchestrator, clients) = CreateOrchestrator(("Alpha", "alpha"), ("Beta", "beta"));
        var result = await orchestrator.RunAsync(Spec(OrchestrationKind.Concurrent, ["Alpha", "Beta"]) with
        {
            Aggregator = AggregationStrategy.Concat,
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, clients.Count(pair => pair.Value.Calls.Count > 0));
        Assert.NotEmpty(result.Outputs);
    }

    [Fact]
    public async Task Handoff_Invokes_AtLeast_One_Agent_With_Termination()
    {
        var (orchestrator, clients) = CreateOrchestrator(("Alpha", "DONE"), ("Beta", "DONE"));
        var result = await orchestrator.RunAsync(Spec(OrchestrationKind.Handoff, ["Alpha", "Beta"]) with
        {
            InitialAgent = "Alpha",
            Termination = "DONE",
        });

        Assert.True(result.Success, result.Error);
        Assert.Contains(clients.Values, client => client.Calls.Count > 0);
    }

    [Fact]
    public async Task GroupChat_Terminates_On_Marker()
    {
        var (orchestrator, clients) = CreateOrchestrator(("Alpha", "STOP"), ("Beta", "continue"));
        var result = await orchestrator.RunAsync(Spec(OrchestrationKind.GroupChat, ["Alpha", "Beta"]) with
        {
            Termination = "STOP",
            MaxIterations = 3,
        });

        Assert.True(result.Success, result.Error);
        Assert.Contains(clients.Values, client => client.Calls.Count > 0);
    }

    [Fact]
    public async Task Magentic_Stops_Within_Max_Rounds()
    {
        var (orchestrator, clients) = CreateOrchestrator(("Manager", "plan complete"), ("Peer", "peer result"));
        var result = await orchestrator.RunAsync(Spec(OrchestrationKind.Magentic, ["Manager", "Peer"]) with
        {
            InitialAgent = "Manager",
            MaxIterations = 2,
        });

        Assert.True(result.Success, result.Error);
        Assert.InRange(result.Iterations, 1, 2);
        Assert.NotEmpty(clients["Manager"].Calls);
    }

    [Fact]
    public async Task Loop_Terminates_First_Iteration_When_Marker_Returned()
    {
        var (orchestrator, clients) = CreateOrchestrator(("Looper", "finished ###END###"));
        var result = await orchestrator.RunAsync(Spec(OrchestrationKind.Loop, ["Looper"]) with
        {
            CompletionMarker = "###END###",
            MaxIterations = 1,
        });

        Assert.True(result.Success, result.Error);
        Assert.Single(clients["Looper"].Calls);
    }

    internal static (MafOrchestrator Orchestrator, Dictionary<string, FakeChatClient> Clients) CreateOrchestrator(
        params (string Name, string Response)[] definitions)
    {
        var clients = new Dictionary<string, FakeChatClient>();
        var agents = new Dictionary<string, AIAgent>();
        foreach (var (name, response) in definitions)
        {
            var client = new FakeChatClient
            {
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, response)),
            };
            clients[name] = client;
            agents[name] = new ChatClientAgent(client, instructions: "Return the configured response.", name: name);
        }
        return (new MafOrchestrator(agents), clients);
    }

    internal static OrchestrationSpec Spec(OrchestrationKind kind, IReadOnlyList<string> agents) => new()
    {
        Kind = kind,
        Agents = agents,
        Input = "ping",
    };
}
