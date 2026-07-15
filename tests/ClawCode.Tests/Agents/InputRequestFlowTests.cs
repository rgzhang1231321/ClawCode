using ClawCode.Agents;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Agents
{
    /// <summary>
    /// Phase 6:InputRequest 挂起-恢复流端到端测试。
    /// 覆盖 ToolApprovalAgent + AutoApprovalRules 桥接 policy 的三种 verdict:
    ///   - Allow -> AutoApprovalRule 命中,工具直跑,无 InputRequest chunk
    ///   - Deny -> ClawCode.SendAsync 内部构造 ToolApprovalResponseContent(approved=false) 自动恢复
    ///   - Ask  -> yield InputRequest chunk + yield break,等 ContinueAsync 恢复
    /// 测试用 FakeChatClient + StubPolicy + 真实 Write 工具(BashTool 在测试环境没 bash binary,Write 更稳)
    /// </summary>
    public class InputRequestFlowTests
    {
        // 构造一个带 policy 的 ClawCode agent + 临时 workspace
        //   tools = 文件工具集,policy 桥接到 AutoApprovalRules
        //   workspaceRoot = 临时目录,确保 Write 工具能落盘
        private static (IClawAgent agent, string tempWs) CreateAgent(
            FakeChatClient chat,
            ICommandPermissionPolicy policy)
        {
            var tempWs = Path.Combine(Path.GetTempPath(), "clawcode_inputreq_" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempWs);
            var factory = new AgentFactory(
                chat,
                new FakeFrameworkTrace(),
                new FakeApprovalCallback(),
                includeDetailedErrors: false,
                permissions: policy);
            var tools = DefaultTools.CreateFileToolSet(workspaceRoot: tempWs, permissions: policy);
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test-inputreq",
                Tools = tools
            };
            return (factory.Create(config), tempWs);
        }

        // -- 1. policy.Allow -> AutoApprovalRule 命中,工具直跑,无 InputRequest chunk --
        [Fact]
        public async Task SendAsync_policyAllow_工具直跑_无InputRequest()
        {
            var chat = new FakeChatClient
            {
                // 用 Responses 队列(不是 NextStreamingUpdates),让每轮 LLM 调用拿到不同响应:
                //   第 1 轮:FunctionCallContent(Write) -- FICC 转成 ToolApprovalRequest,AutoApprovalRule 放行后执行
                //   第 2 轮:LLM 收到 FunctionResultContent 后给个收尾文本 done
                //   用 NextStreamingUpdates 会让两轮返回相同响应,触发 LLM 死循环调 Write 直到 MaximumIterationsPerRequest
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent("call-1", "Write",
                                new Dictionary<string, object?>
                                {
                                    ["path"] = "test.txt",
                                    ["content"] = "hello"
                                })
                        })
                    },
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "done")
                    }
                })
            };
            var policy = new AllowPolicy();  // 所有调用都 Allow
            var (agent, tempWs) = CreateAgent(chat, policy);
            await using (agent)
            try
            {
                var chunks = new List<AgentStreamChunk>();
                await foreach (var c in agent.SendAsync("write test.txt", CancellationToken.None))
                    chunks.Add(c);

                // 关键不变量:
                // 1) Allow -> AutoApprovalRule 返 true -> 工具直跑,不挂起
                Assert.DoesNotContain(chunks, c => c is AgentStreamChunk.InputRequest);
                // 2) 工具被调用了 -- 至少有一条 ToolCall chunk(Write)
                Assert.Contains(chunks, c => c is AgentStreamChunk.ToolCall tc && tc.ToolName == "Write");
                // 3) 工具执行成功 -- ToolResult IsSuccess=true
                Assert.Contains(chunks, c => c is AgentStreamChunk.ToolResult tr && tr.ToolName == "Write" && tr.IsSuccess);
                // 4) 流正常结束 -- TurnComplete
                Assert.Contains(chunks, c => c is AgentStreamChunk.TurnComplete);
                // 5) 文件真落盘
                var file = Path.Combine(tempWs, "test.txt");
                Assert.True(File.Exists(file), "Write 应该真的写了文件");
                Assert.Equal("hello", File.ReadAllText(file));
                // 6) 没有 pending input request
                Assert.False(agent.HasPendingInputRequest);
            }
            finally
            {
                try { Directory.Delete(tempWs, true); } catch { }
            }
        }

        // -- 2. policy.Ask -> yield InputRequest chunk + yield break,等 ContinueAsync 恢复 --
        [Fact]
        public async Task SendAsync_policyAsk_挂起_ContinueAsync批准后恢复()
        {
            var chat = new FakeChatClient
            {
                // 队列:第一轮 yield FunctionCall(Write);恢复后第二轮 model 收到 tool result,回 done
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent("call-1", "Write",
                                new Dictionary<string, object?>
                                {
                                    ["path"] = "asked.txt",
                                    ["content"] = "approved"
                                })
                        })
                    },
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "done")
                    }
                })
            };
            var policy = new StubPolicy(CommandDecision.Ask("test ask"));
            var (agent, tempWs) = CreateAgent(chat, policy);
            await using (agent)
            try
            {
                var chunks1 = new List<AgentStreamChunk>();
                await foreach (var c in agent.SendAsync("write asked.txt", CancellationToken.None))
                    chunks1.Add(c);

                // 关键不变量:
                // 1) Ask -> yield InputRequest chunk,流挂起(无 TurnComplete)
                var inputReq = chunks1.OfType<AgentStreamChunk.InputRequest>().SingleOrDefault();
                Assert.NotNull(inputReq);
                Assert.Equal("Write", inputReq.ToolName);
                // 2) HasPendingInputRequest == true
                Assert.True(agent.HasPendingInputRequest);
                // 3) 没 TurnComplete(挂起了)
                Assert.DoesNotContain(chunks1, c => c is AgentStreamChunk.TurnComplete);
                // 4) 工具还没被调(被 ToolApprovalAgent 拦了)
                Assert.DoesNotContain(chunks1, c => c is AgentStreamChunk.ToolResult);

                // 用户批准 -> ContinueAsync 恢复
                var response = inputReq.Source.CreateResponse(approved: true, null);
                var chunks2 = new List<AgentStreamChunk>();
                await foreach (var c in agent.ContinueAsync(response, CancellationToken.None))
                    chunks2.Add(c);

                // 5) 工具被调用了
                Assert.Contains(chunks2, c => c is AgentStreamChunk.ToolResult tr && tr.ToolName == "Write" && tr.IsSuccess);
                // 6) 流以 TurnComplete 结束
                Assert.Contains(chunks2, c => c is AgentStreamChunk.TurnComplete);
                // 7) HasPendingInputRequest 已清
                Assert.False(agent.HasPendingInputRequest);
                // 8) 文件真落盘
                var file = Path.Combine(tempWs, "asked.txt");
                Assert.True(File.Exists(file));
                Assert.Equal("approved", File.ReadAllText(file));
            }
            finally
            {
                try { Directory.Delete(tempWs, true); } catch { }
            }
        }

        // -- 3. policy.Ask + 用户拒绝 -> ContinueAsync 后工具不跑,LLM 收到 rejected --
        [Fact]
        public async Task SendAsync_policyAsk_用户拒绝_工具不跑()
        {
            var chat = new FakeChatClient
            {
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent("call-1", "Write",
                                new Dictionary<string, object?>
                                {
                                    ["path"] = "rejected.txt",
                                    ["content"] = "x"
                                })
                        })
                    },
                    // 恢复后第二轮:model 看到 ToolApprovalResponseContent(approved=false) -> 给个收尾
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "ok user said no")
                    }
                })
            };
            var policy = new StubPolicy(CommandDecision.Ask("test ask"));
            var (agent, tempWs) = CreateAgent(chat, policy);
            await using (agent)
            try
            {
                var chunks1 = new List<AgentStreamChunk>();
                await foreach (var c in agent.SendAsync("write rejected.txt", CancellationToken.None))
                    chunks1.Add(c);

                var inputReq = chunks1.OfType<AgentStreamChunk.InputRequest>().SingleOrDefault();
                Assert.NotNull(inputReq);
                Assert.True(agent.HasPendingInputRequest);

                // 用户拒绝
                var response = inputReq.Source.CreateResponse(approved: false, "user denied");
                var chunks2 = new List<AgentStreamChunk>();
                await foreach (var c in agent.ContinueAsync(response, CancellationToken.None))
                    chunks2.Add(c);

                // 工具没真正执行 -- FICC 会塞回 "tool call invocation rejected" 的 ToolResult,
                //   但 IsSuccess=true 只代表 FICC 完成了它的处理(返回拒绝结果给 LLM),不代表 Write 落盘
                //   真实判据:文件不存在(下面断言),ToolResult 是 FICC 标准行为不拦
                // 文件不应该存在
                var file = Path.Combine(tempWs, "rejected.txt");
                Assert.False(File.Exists(file), "用户拒绝后,Write 不应该执行");
                // 流以 TurnComplete 结束(不是再次挂起)
                Assert.Contains(chunks2, c => c is AgentStreamChunk.TurnComplete);
                Assert.False(agent.HasPendingInputRequest);
            }
            finally
            {
                try { Directory.Delete(tempWs, true); } catch { }
            }
        }

        // -- 4. policy.Deny -> ClawCode 自动构造 ToolApprovalResponseContent(approved=false) 内部恢复 --
        //    不 yield InputRequest chunk,流应该走完到 TurnComplete
        [Fact]
        public async Task SendAsync_policyDeny_自动拒_无InputRequest_无工具调用()
        {
            var chat = new FakeChatClient
            {
                Responses = new Queue<List<ChatResponseUpdate>>(new[]
                {
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, new AIContent[]
                        {
                            new FunctionCallContent("call-1", "Write",
                                new Dictionary<string, object?>
                                {
                                    ["path"] = "denied.txt",
                                    ["content"] = "x"
                                })
                        })
                    },
                    // 自动拒后:model 看到 ToolApprovalResponseContent(approved=false) -> 收尾
                    new List<ChatResponseUpdate>
                    {
                        new(ChatRole.Assistant, "denied by policy")
                    }
                })
            };
            var policy = new StubPolicy(CommandDecision.Deny("blocked by test deny rule"));
            var (agent, tempWs) = CreateAgent(chat, policy);
            await using (agent)
            try
            {
                var chunks = new List<AgentStreamChunk>();
                await foreach (var c in agent.SendAsync("write denied.txt", CancellationToken.None))
                    chunks.Add(c);

                // 关键不变量:
                // 1) Deny -> 没有 InputRequest chunk(内部恢复,不问用户)
                Assert.DoesNotContain(chunks, c => c is AgentStreamChunk.InputRequest);
                // 2) 文件不存在(工具没真正落盘 -- FICC 可能塞回 "rejected" 的 ToolResult,但 Write 没执行)
                var file = Path.Combine(tempWs, "denied.txt");
                Assert.False(File.Exists(file));
                // 3) 流以 TurnComplete 结束
                Assert.Contains(chunks, c => c is AgentStreamChunk.TurnComplete);
                // 4) 没有 pending input request
                Assert.False(agent.HasPendingInputRequest);
            }
            finally
            {
                try { Directory.Delete(tempWs, true); } catch { }
            }
        }
    }
}
