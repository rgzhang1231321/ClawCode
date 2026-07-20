using System.Reflection;
using ClawCode.Agents.Orchestration;
using ClawCode.Tests.TestHelpers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Orchestration;

public class RoundRobinGroupChatManagerTests
{
    [Fact]
    public async Task SelectNextAgent_Rotates_And_Wraps_For_Three_Agents()
    {
        AIAgent[] agents = [Agent("a"), Agent("b"), Agent("c")];
        var manager = new ClawCodeRoundRobinGroupChatManager(agents, 10, null);
        List<ChatMessage> history = [];

        Assert.Same(agents[0], await SelectNext(manager, history));
        Assert.Same(agents[1], await SelectNext(manager, history));
        Assert.Same(agents[2], await SelectNext(manager, history));
        Assert.Same(agents[0], await SelectNext(manager, history));
    }

    [Fact]
    public async Task ShouldTerminateAsync_Returns_True_When_Marker_Appears()
    {
        var manager = new ClawCodeRoundRobinGroupChatManager([Agent("a"), Agent("b")], 10, "DONE");
        List<ChatMessage> history = [new(ChatRole.Assistant, "work DONE")];

        Assert.True(await ShouldTerminate(manager, history));
    }

    [Fact]
    public async Task ShouldTerminateAsync_Falls_Back_To_Maximum_Iterations()
    {
        var manager = new ClawCodeRoundRobinGroupChatManager([Agent("a"), Agent("b")], 2, null);
        SetIterationCount(manager, 2);

        Assert.True(await ShouldTerminate(manager, []));
    }

    private static async Task<AIAgent> SelectNext(
        ClawCodeRoundRobinGroupChatManager manager,
        IReadOnlyList<ChatMessage> history)
    {
        var method = typeof(Microsoft.Agents.AI.Workflows.RoundRobinGroupChatManager)
            .GetMethod("SelectNextAgentAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (ValueTask<AIAgent>)method.Invoke(manager, [history, CancellationToken.None])!;
        return await task;
    }

    private static async Task<bool> ShouldTerminate(
        ClawCodeRoundRobinGroupChatManager manager,
        IReadOnlyList<ChatMessage> history)
    {
        var method = typeof(Microsoft.Agents.AI.Workflows.RoundRobinGroupChatManager)
            .GetMethod("ShouldTerminateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (ValueTask<bool>)method.Invoke(manager, [history, CancellationToken.None])!;
        return await task;
    }

    private static void SetIterationCount(ClawCodeRoundRobinGroupChatManager manager, int count)
    {
        var field = typeof(Microsoft.Agents.AI.Workflows.GroupChatManager)
            .GetField("<IterationCount>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(manager, count);
    }

    private static AIAgent Agent(string name) => new ChatClientAgent(
        new FakeChatClient(), instructions: "test", name: name);
}
