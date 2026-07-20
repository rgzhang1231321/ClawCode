using System.Threading.Channels;
using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Core.Orchestration;
using ClawCode.Tests.TestHelpers;

namespace ClawCode.Tests.Orchestration;

public class OrchestrateToolTests
{
    [Fact]
    public async Task Returns_Success_String_For_Valid_Spec()
    {
        var (orchestrator, _) = MafOrchestratorTests.CreateOrchestrator(("Alpha", "alpha"));
        var result = await new OrchestrateTool(orchestrator).RunOrchestrateAsync(
            """{"kind":"sequential","agents":["Alpha"],"input":"ping"}""");

        Assert.StartsWith("[Orchestration completed:", result);
    }

    [Fact]
    public async Task Returns_Error_String_For_Unknown_Kind()
    {
        var (orchestrator, _) = MafOrchestratorTests.CreateOrchestrator(("Alpha", "alpha"));
        var result = await new OrchestrateTool(orchestrator).RunOrchestrateAsync(
            """{"kind":"unknown","agents":["Alpha"],"input":"ping"}""");

        Assert.StartsWith("[Error]", result);
    }

    [Fact]
    public async Task Returns_Error_String_For_Unknown_Agent()
    {
        var (orchestrator, _) = MafOrchestratorTests.CreateOrchestrator(("Alpha", "alpha"));
        var result = await new OrchestrateTool(orchestrator).RunOrchestrateAsync(
            """{"kind":"sequential","agents":["Missing"],"input":"ping"}""");

        Assert.StartsWith("[Error]", result);
        Assert.Contains("not registered", result);
    }

    [Fact]
    public async Task Returns_Error_String_For_Malformed_JSON()
    {
        var (orchestrator, _) = MafOrchestratorTests.CreateOrchestrator(("Alpha", "alpha"));
        var result = await new OrchestrateTool(orchestrator).RunOrchestrateAsync("{bad json");

        Assert.StartsWith("[Error]", result);
    }

    [Fact]
    public async Task Times_Out_After_DefaultTimeout_When_Orchestrator_Hangs()
    {
        var hanging = new HangingOrchestrator(stopAfter: null);
        var tool = new OrchestrateTool(hanging, defaultTimeout: TimeSpan.FromMilliseconds(50));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await tool.RunOrchestrateAsync(
            """{"kind":"sequential","agents":["Alpha"],"input":"ping"}""");
        sw.Stop();

        Assert.StartsWith("[Error]", result);
        Assert.Contains("OperationCanceledException", result);
        // 启发式:50ms 超时,真实执行应小于 5s,留足余量给 Windows scheduler
        Assert.True(sw.ElapsedMilliseconds < 5_000,
            $"Timeout branch should fire fast, but took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task ToolInvoking_And_Completed_Events_Published()
    {
        var (orchestrator, _) = MafOrchestratorTests.CreateOrchestrator(("Alpha", "alpha"));
        var trace = new FakeFrameworkTrace();
        var result = await new OrchestrateTool(orchestrator, trace).RunOrchestrateAsync(
            """{"kind":"sequential","agents":["Alpha"],"input":"ping"}""");

        Assert.StartsWith("[Orchestration completed:", result);
        var events = trace.ReadAllPublished();
        Assert.Contains(events, evt => evt is FrameworkEvent.ToolInvoking invoking && invoking.ToolName == "Orchestrate");
        Assert.Contains(events, evt => evt is FrameworkEvent.ToolCompleted completed && completed.ToolName == "Orchestrate");
    }

    private sealed class HangingOrchestrator : IOrchestrator
    {
        private readonly TaskCompletionSource<bool>? _stopAfter;

        public HangingOrchestrator(TaskCompletionSource<bool>? stopAfter) => _stopAfter = stopAfter;

        public async Task<OrchestrationResult> RunAsync(OrchestrationSpec spec, CancellationToken ct)
        {
            try
            {
                if (_stopAfter is null)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                else
                {
                    await Task.WhenAny(_stopAfter.Task, Task.Delay(Timeout.Infinite, ct));
                }
            }
            catch (OperationCanceledException)
            {
                throw; // 让 OrchestrateTool catch OCE 走 timeout 分支
            }
            return new OrchestrationResult { Success = true };
        }
    }
}
