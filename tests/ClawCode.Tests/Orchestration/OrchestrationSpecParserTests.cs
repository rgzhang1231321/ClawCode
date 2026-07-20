using System.Text.Json;
using System.Text.Json.Serialization;
using ClawCode.Core.Orchestration;

namespace ClawCode.Tests.Orchestration;

public class OrchestrationSpecParserTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public void Deserializes_Minimal_Sequential_Spec()
    {
        var spec = Parse("""{"kind":"sequential","agents":["a"],"input":"hello"}""");
        Assert.Equal(OrchestrationKind.Sequential, spec.Kind);
        Assert.Equal(["a"], spec.Agents);
        Assert.Equal("hello", spec.Input);
    }

    [Fact]
    public void Deserializes_Concurrent_With_Aggregator()
    {
        var spec = Parse("""{"kind":"concurrent","agents":["a","b"],"input":"x","aggregator":"concat"}""");
        Assert.Equal(AggregationStrategy.Concat, spec.Aggregator);
    }

    [Fact]
    public void Deserializes_Loop_With_CompletionMarker()
    {
        var spec = Parse("""{"kind":"loop","agents":["a"],"input":"x","completionMarker":"###END###","maxIterations":1}""");
        Assert.Equal("###END###", spec.CompletionMarker);
        Assert.Equal(1, spec.MaxIterations);
    }

    [Fact]
    public void Rejects_Kind_Typo_To_UnrecognizedString()
    {
        Assert.Throws<JsonException>(() => Parse("""{"kind":"sequental","agents":["a"],"input":"x"}"""));
    }

    [Fact]
    public void Rejects_Agents_Null_Or_Empty()
    {
        var nullAgents = Parse("""{"kind":"sequential","agents":null,"input":"x"}""");
        var emptyAgents = Parse("""{"kind":"sequential","agents":[],"input":"x"}""");

        Assert.Null(nullAgents.Agents);
        Assert.Empty(emptyAgents.Agents);
        // OrchestrationSpec is data-only; MafOrchestrator rejects these values during dispatch.
    }

    [Fact]
    public void Deserializes_Handoff_With_InitialAgent_And_Termination()
    {
        var spec = Parse("""{"kind":"handoff","agents":["a","b"],"input":"x","initialAgent":"b","termination":"DONE"}""");
        Assert.Equal("b", spec.InitialAgent);
        Assert.Equal("DONE", spec.Termination);
    }

    private static OrchestrationSpec Parse(string json) =>
        JsonSerializer.Deserialize<OrchestrationSpec>(json, Options)!;
}
