using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ClawCode.Agents.Orchestration;
using ClawCode.Core.Orchestration;
using ClawCode.Tests.TestHelpers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Orchestration;

/// <summary>
/// Phase 1.2 smoke test —— 验证 MafOrchestrator 接到 sequential spec + 2 个 stub ChatClientAgent
/// 真跑一次 InProcessExecution.RunStreamingAsync pipeline,确认三层 wiring 全通:
///   1) OrchestrationSpecDispatcher.BuildSequential 生成有效 Workflow
///   2) InProcessExecution.RunStreamingAsync + StreamingRun.WatchStreamAsync 能跑完
///   3) WorkflowOutputCollector 从 WatchStreamAsync 真收到 WorkflowOutputEvent + MafOrchestrator
///      把 events 解析成 OrchestrationResult.Outputs
/// 不依赖真实 LLM:用 <see cref="FakeChatClient"/>。
///
/// Phase 1.2 范围内的 sequential workflow 验证:
///   - Plan 规则 #7 严格禁订阅 AgentResponseUpdateEvent 派生类,只采 WorkflowOutputEvent 基类
///   - sequential 默认 chainOnlyAgentResponses=false 模式下 MAF terminal 输出是 initial message 流
///     (见 SequentialWorkflowBuilder.cs:54 ChainOnlyAgentResponses 注释)
///   - 调用方如果需要 agent 增量文本,Phase 3+ 改用 `Workflow.AsAIAgent().RunStreamingAsync()` 路径
///     (sample 04_MultiModelService.cs:55-76) 或保留 AgentResponseUpdateEvent 流
/// 这一步只要证明 wiring 不脱钩 + Result 解析正确。
/// </summary>
public class MafOrchestratorSmoke
{
    [Fact]
    public async Task Sequential_TwoAgents_WiringEndToEnd()
    {
        // 1) 两个 ChatClientAgent,各带自己的 stub ChatClient
        //   Plan 规则禁止 Orchestration/Agents 层自己造 IChatClient 之外的 LLM stub,
        //   但测试可以借 Tests/TestHelpers/FakeChatClient 替代。
        var chat1 = new FakeChatClient { NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "alpha")) };
        var chat2 = new FakeChatClient { NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "beta")) };
        var a1 = new ChatClientAgent(
            chat1,
            instructions: "echo alpha",
            name: "AlphaAgent",
            description: "agent A");

        var a2 = new ChatClientAgent(
            chat2,
            instructions: "echo beta",
            name: "BetaAgent",
            description: "agent B");

        var named = new Dictionary<string, AIAgent>
        {
            ["AlphaAgent"] = a1,
            ["BetaAgent"] = a2,
        };

        // 2) MafOrchestrator + sequential spec
        var orch = new MafOrchestrator(named);
        var spec = new OrchestrationSpec
        {
            Kind = OrchestrationKind.Sequential,
            Agents = new[] { "AlphaAgent", "BetaAgent" },
            Input = "ping",
        };

        var result = await orch.RunAsync(spec);

        // 3) 验证三层 wiring
        Assert.True(result.Success, $"orchestrator failed: {result.Error}");
        Assert.True(result.Elapsed > System.TimeSpan.Zero);

        // (a) Dispatcher + MAF pipeline 接通 —— 每个 ChatClientAgent 都至少被 invoke 过一次
        //     (即使 OutputMessagesExecutor 不 forward agent outputs,agent 本身仍会通过
        //      AIAgentHostExecutor.TakeTurnAsync -> this._agent.RunAsync 调用 LLM。
        //      chat1.Calls/chat2.Calls 是 PersistentCounter-style 累计,只要 ≥1 即证明 wiring)
        Assert.True(chat1.Calls.Count >= 1, $"agent Alpha not invoked (calls={chat1.Calls.Count})");
        Assert.True(chat2.Calls.Count >= 1, $"agent Beta not invoked (calls={chat2.Calls.Count})");

        // (b) WorkflowOutputCollector 收到 WorkflowOutputEvent + MafOrchestrator 解析成 Result
        //     sequential default 模式下 OutputMessagesExecutor 至少 yield 一次(initial user msg "ping")
        Assert.NotEmpty(result.Outputs);

        // (c) 单个 WorkflowOutputEvent 的 .Data 是 List<ChatMessage>,Collector 提取出文本含 "ping"
        //     —— 这证明 collector 真在消化 WorkflowOutputEvent 的 typed data,不只是 .ToString()
        var allText = string.Join("\n---\n", result.Outputs.Select(kv => $"[{kv.Key}] " + string.Join(" | ", kv.Value)));
        Assert.Contains("ping", allText);
    }
}
