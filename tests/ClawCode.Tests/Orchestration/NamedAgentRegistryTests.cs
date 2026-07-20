using ClawCode.Agents.Factory;
using ClawCode.Core.Orchestration;
using ClawCode.Tests.TestHelpers;
using Microsoft.Agents.AI;

namespace ClawCode.Tests.Orchestration;

public class NamedAgentRegistryTests
{
    [Fact]
    public void GetRequired_Returns_Registered_Agent()
    {
        var agent = Agent("alpha");
        var registry = Registry(("alpha", agent));

        Assert.Same(agent, registry.GetRequired("alpha"));
    }

    [Fact]
    public void GetRequired_Throws_AgentNotFoundException_For_Unknown()
    {
        var registry = Registry(("alpha", Agent("alpha")));
        Assert.Throws<AgentNotFoundException>(() => registry.GetRequired("missing"));
    }

    [Fact]
    public void TryGet_Returns_False_For_Unknown()
    {
        var registry = Registry(("alpha", Agent("alpha")));
        Assert.False(registry.TryGet("missing", out var agent));
        Assert.Null(agent);
    }

    [Fact]
    public void Names_Returns_All_Registered_Names()
    {
        var registry = Registry(("alpha", Agent("alpha")), ("beta", Agent("beta")));
        Assert.Equal(["alpha", "beta"], registry.Names.OrderBy(name => name));
    }

    private static NamedAgentRegistry Registry(params (string Name, AIAgent Agent)[] agents) =>
        new(agents.ToDictionary(pair => pair.Name, pair => pair.Agent));

    private static AIAgent Agent(string name) => new ChatClientAgent(
        new FakeChatClient(), instructions: "test", name: name);
}
