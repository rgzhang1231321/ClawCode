using System.Text;
using ClawCode.Host.Configuration;
using Microsoft.Extensions.Configuration;

namespace ClawCode.Tests.Orchestration;

public class WorkflowOptionsBindingTests
{
    [Fact]
    public void Bind_Full_Workflow_Section_With_Two_Agents()
    {
        using var stream = Json("""
        {"Workflow":{"Agents":[
          {"Name":"Researcher","Model":"model-a","SystemPrompt":"research","Tools":["Read","WebSearch"]},
          {"Name":"Reviewer","Model":null,"SystemPrompt":"review","Tools":[]}
        ],"MaxConcurrent":7,"DefaultTimeout":"00:02:00"}}
        """);
        var options = Bind(stream);

        Assert.NotNull(options.Agents);
        var agents = options.Agents;
        Assert.Equal(2, agents.Count);
        Assert.Equal("Researcher", agents[0].Name);
        Assert.Equal("model-a", agents[0].Model);
        Assert.Equal("research", agents[0].SystemPrompt);
        Assert.Equal(["Read", "WebSearch"], agents[0].Tools);
        Assert.Equal("Reviewer", agents[1].Name);
        Assert.Null(agents[1].Model);
        Assert.Null(agents[1].Tools);
        Assert.Equal(7, options.MaxConcurrent);
        Assert.Equal(TimeSpan.FromMinutes(2), options.DefaultTimeout);
    }

    [Fact]
    public void Bind_Empty_Workflow_Section_Returns_Defaults()
    {
        using var stream = Json("""{"Workflow":{}}""");
        var options = Bind(stream);

        Assert.Null(options.Agents);
        Assert.Equal(4, options.MaxConcurrent);
        Assert.Equal(TimeSpan.FromMinutes(5), options.DefaultTimeout);
    }

    [Fact]
    public void Bind_Null_Agents_Yields_Null()
    {
        using var stream = Json("""{"Workflow":{"Agents":null}}""");
        Assert.Null(Bind(stream).Agents);
    }

    [Fact]
    public void MaxConcurrent_Defaults_To_Reasonable_Value_When_Missing()
    {
        using var stream = Json("""{"Workflow":{"DefaultTimeout":"00:01:00"}}""");
        Assert.InRange(Bind(stream).MaxConcurrent, 1, 10);
    }

    private static WorkflowOptions Bind(Stream json)
    {
        var configuration = new ConfigurationBuilder().AddJsonStream(json).Build();
        var options = new WorkflowOptions();
        configuration.GetSection("Workflow").Bind(options);
        return options;
    }

    private static MemoryStream Json(string json) => new(Encoding.UTF8.GetBytes(json));
}
