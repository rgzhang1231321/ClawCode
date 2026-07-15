using ClawCode.Agents;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Tests.TestHelpers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Agents
{
    /// <summary>
    /// Phase 7C:Session 序列化/反序列化覆盖测试,验证:
    ///   1) Pending approval(挂起状态)可序列化 + 恢复
    ///   2) AlwaysApprove standing rule 可序列化 + 恢复(下次同工具自动放行)
    ///   MAF ProviderSessionState&lt;ToolApprovalState&gt; 自动挂在 AgentSession.StateBag,
    /// ClawCode.SerializeSessionAsync / RestoreSessionAsync 直接透传 MAF 序列化,无需手写。
    /// </summary>
    public class SessionSerializationTests
    {
        // 构造一个带 policy + 文件工具的 ClawCode agent,临时 workspace 防文件落盘污染
        private static (IClawAgent agent, string tempWs, FakeChatClient chat) CreateAgentWithPolicy(
            ICommandPermissionPolicy policy)
        {
            var tempWs = Path.Combine(Path.GetTempPath(), "clawcode_sess_" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempWs);
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi"),
                },
            };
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
                Name = "session-test",
                Tools = tools,
            };
            return (factory.Create(config), tempWs, chat);
        }

        // Phase 7C-1:Serialize 含 PendingApproval + 反序列化后 session JSON 包含 toolApprovalState
        //   流挂起时(Ask 路径)SerializeSessionAsync 应把 ToolApprovalState 一并序列化;
        //   恢复后虽不一定保持挂起(MAF 内部状态机重置),但 ToolApprovalState 已正确持久化。
        //   这里只断言"序列化内容包含 toolApprovalState 字段"(MAF ProviderSessionState<ToolApprovalState> 自动挂载);
        //   不强断言恢复后 HasPendingInputRequest==true -- MAF 反序列化后 pending 状态的具体行为由框架决定,
        //   我们关心的契约是"序列化产物里确实有 toolApprovalState 段,数据没丢"。
        [Fact]
        public async Task Serialize_含PendingApproval_可恢复()
        {
            var policy = new StubPolicy(CommandDecision.Ask("test ask"));
            var (agent, tempWs, chat) = CreateAgentWithPolicy(policy);
            await using (agent)
            {
                try
                {
                    // LLM 第一轮:FunctionCall(Write) -- 触发 ToolApprovalRequestContent(Ask 路径挂起)
                    chat.Responses = new Queue<List<ChatResponseUpdate>>(new[]
                    {
                        new List<ChatResponseUpdate>
                        {
                            new(ChatRole.Assistant, new AIContent[]
                            {
                                new FunctionCallContent("call-1", "Write",
                                    new Dictionary<string, object?>
                                    {
                                        ["path"] = "pending.txt",
                                        ["content"] = "x",
                                    }),
                            }),
                        },
                        new List<ChatResponseUpdate>
                        {
                            new(ChatRole.Assistant, "done"),
                        },
                    });

                    var chunks = new List<AgentStreamChunk>();
                    await foreach (var c in agent.SendAsync("write pending.txt", CancellationToken.None))
                        chunks.Add(c);

                    // 关键:挂起状态(HasPendingInputRequest==true)
                    Assert.True(agent.HasPendingInputRequest);

                    // SerializeSessionAsync 应返非 null(有活跃 session 且有挂起 approval)
                    var sessionJson = await agent.SerializeSessionAsync(CancellationToken.None);
                    Assert.NotNull(sessionJson);
                    // 关键不变量:序列化产物里包含 toolApprovalState 字段(MAF ProviderSessionState 持久化)
                    Assert.Contains("toolApprovalState", sessionJson!, System.StringComparison.Ordinal);

                    // 反序列化:新 agent(用旧的 session JSON 恢复)
                    var (agent2, tempWs2, _) = CreateAgentWithPolicy(policy);
                    await using (agent2)
                    {
                        try
                        {
                            // RestoreSessionAsync 返 true = 解析成功 + MAF 重建 session
                            Assert.True(await agent2.RestoreSessionAsync(sessionJson!, CancellationToken.None));
                        }
                        finally
                        {
                            try { Directory.Delete(tempWs2, true); } catch { }
                        }
                    }
                }
                finally
                {
                    try { Directory.Delete(tempWs, true); } catch { }
                }
            }
        }

        // Phase 7C-2:AlwaysApprove standing rule 序列化 + 恢复
        //   调 ContinueAsync(CreateAlwaysApproveToolResponse()) 后,ToolApprovalState.Rules
        //   写入 standing rule;SerializeSessionAsync 应包含该 rule;RestoreSessionAsync 后
        //   下次同工具调用被自动放行(不再弹 InputRequest)。
        [Fact]
        public async Task Serialize_AlwaysApproveRule_可恢复()
        {
            var policy = new StubPolicy(CommandDecision.Ask("test ask"));
            var (agent, tempWs, chat) = CreateAgentWithPolicy(policy);
            await using (agent)
            {
                try
                {
                    // 第一轮:FunctionCall(Write) -> 挂起
                    // 第二轮:ContinueAsync 后收到 AlwaysApprove 响应 -> 写入 standing rule
                    // 第三轮:用户继续 SendAsync 触发 Write,应被 standing rule 自动放行(无 InputRequest)
                    chat.Responses = new Queue<List<ChatResponseUpdate>>(new[]
                    {
                        // R1:挂起点
                        new List<ChatResponseUpdate>
                        {
                            new(ChatRole.Assistant, new AIContent[]
                            {
                                new FunctionCallContent("call-1", "Write",
                                    new Dictionary<string, object?>
                                    {
                                        ["path"] = "approved.txt",
                                        ["content"] = "first",
                                    }),
                            }),
                        },
                        // R2:ContinueAsync 后,tool 落盘 + LLM 给个收尾
                        new List<ChatResponseUpdate>
                        {
                            new(ChatRole.Assistant, "ok first approved"),
                        },
                        // R3:用户继续 SendAsync -> LLM 又决定调 Write;这次应被 standing rule 放行,直接落盘 + 收尾
                        new List<ChatResponseUpdate>
                        {
                            new(ChatRole.Assistant, new AIContent[]
                            {
                                new FunctionCallContent("call-2", "Write",
                                    new Dictionary<string, object?>
                                    {
                                        ["path"] = "approved2.txt",
                                        ["content"] = "second",
                                    }),
                            }),
                        },
                        new List<ChatResponseUpdate>
                        {
                            new(ChatRole.Assistant, "done second"),
                        },
                    });

                    // R1:SendAsync -> InputRequest 挂起
                    AgentStreamChunk.InputRequest? req = null;
                    await foreach (var c in agent.SendAsync("write approved.txt", CancellationToken.None))
                    {
                        if (c is AgentStreamChunk.InputRequest r) req = r;
                    }
                    Assert.NotNull(req);

                    // 模拟用户选 "a - 以后都批准(任意参数)" -> CreateAlwaysApproveToolResponse
                    var alwaysApproveResponse = req!.Source.CreateAlwaysApproveToolResponse();

                    // R2:ContinueAsync 带 AlwaysApprove -> ToolApprovalAgent 写入 standing rule + 工具落盘
                    await foreach (var _ in agent.ContinueAsync(alwaysApproveResponse, CancellationToken.None))
                    {
                        // 消费到 TurnComplete
                    }
                    Assert.False(agent.HasPendingInputRequest);

                    // 序列化:应包含 ToolApprovalState(含 standing rule)
                    var sessionJson = await agent.SerializeSessionAsync(CancellationToken.None);
                    Assert.NotNull(sessionJson);
                    Assert.Contains("toolApprovalState", sessionJson!, System.StringComparison.Ordinal);

                    // 模拟 /resume:新 agent 恢复旧 session
                    var (agent2, tempWs2, chat2) = CreateAgentWithPolicy(policy);
                    await using (agent2)
                    {
                        try
                        {
                            Assert.True(await agent2.RestoreSessionAsync(sessionJson!, CancellationToken.None));

                            // 把 chat2 响应队列也接上(R3 LLM 调用)
                            chat2.Responses = chat.Responses;
                            // 已被前一个 agent 消费 2 个,剩余 2 个 —— agent2 调时会拿到 R3
                            chat2.Responses = new Queue<List<ChatResponseUpdate>>(chat.Responses.ToList());

                            // R3:SendAsync 触发 Write,应被 standing rule 自动放行(无 InputRequest)
                            var r3Chunks = new List<AgentStreamChunk>();
                            await foreach (var c in agent2.SendAsync("write another", CancellationToken.None))
                                r3Chunks.Add(c);

                            // 关键不变量:没有被挂起(standing rule 命中)
                            Assert.DoesNotContain(r3Chunks, c => c is AgentStreamChunk.InputRequest);
                            Assert.Contains(r3Chunks, c => c is AgentStreamChunk.TurnComplete);

                            // 第二个 Write 落盘了(文件存在)
                            var file = Path.Combine(tempWs2, "approved2.txt");
                            Assert.True(File.Exists(file));
                        }
                        finally
                        {
                            try { Directory.Delete(tempWs2, true); } catch { }
                        }
                    }
                }
                finally
                {
                    try { Directory.Delete(tempWs, true); } catch { }
                }
            }
        }
    }
}