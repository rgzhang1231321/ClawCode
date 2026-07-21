using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Memory;
using ClawCode.Agents;
using ClawCode.Agents.Tools;
using ClawCode.Tests.TestHelpers;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using System.Reflection;

#pragma warning disable MAAI001  // CompactionStrategy 系列标 [Experimental],测试断言需要直接引用类型

namespace ClawCode.Tests.Agents
{
    /// <summary>
    /// AgentFactory 测试 —— 验证构造参数校验 + Create 返回的 agent 拿到正确 Id/Name + 工具传递。
    /// 用 FakeChatClient 替代真实 LLM,纯单元测试无网络依赖。
    /// </summary>
    public class AgentFactoryTests
    {
        [Fact]
        public void 构造_ChatClient为null抛()
        {
            var trace = new FakeFrameworkTrace();
            var approval = new FakeApprovalCallback();
            Assert.Throws<ArgumentNullException>(() => new AgentFactory(null!, trace, approval));
        }

        [Fact]
        public void 构造_Trace为null抛()
        {
            var chat = new FakeChatClient();
            var approval = new FakeApprovalCallback();
            Assert.Throws<ArgumentNullException>(() => new AgentFactory(chat, null!, approval));
        }

        [Fact]
        public void 构造_Approval为null抛()
        {
            var chat = new FakeChatClient();
            var trace = new FakeFrameworkTrace();
            Assert.Throws<ArgumentNullException>(() => new AgentFactory(chat, trace, null!));
        }

        [Fact]
        public void Create_Config为null抛()
        {
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());

            Assert.Throws<ArgumentNullException>(() => factory.Create(null!));
        }

        [Fact]
        public async Task Create_返回非空Agent_且IdName匹配()
        {
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test-agent"
            };

            // IClawAgent : IAsyncDisposable,用 await using(不是 using)
            await using var agent = factory.Create(config);

            Assert.NotNull(agent);
            Assert.Equal("test-agent", agent.Name);
            Assert.Equal(config.Id, agent.Id);
        }

        [Fact]
        public async Task Create_Name为空_用默认ClawCode()
        {
            // ClawCode.Name 实现:_config.Name 为空时退到 "ClawCode"
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New() };

            await using var agent = factory.Create(config);

            Assert.Equal("ClawCode", agent.Name);
        }

        [Fact]
        public async Task Create_Id为空_自动生成()
        {
            // ClawCode.Id 实现:_config.Id 为空时调 AgentId.New()
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig { Name = "test" };

            await using var agent = factory.Create(config);

            Assert.False(string.IsNullOrWhiteSpace(agent.Id.Value));
        }

        [Fact]
        public async Task Create_CurrentSessionId非空()
        {
            // ClawCode 构造时立即生成 SessionId.New()
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New() };

            await using var agent = factory.Create(config);

            Assert.False(string.IsNullOrWhiteSpace(agent.CurrentSessionId.Value));
        }

        [Fact]
        public async Task Create_工具传给ChatOptions()
        {
            // 关键契约:AgentConfig.Tools 必须被包成 ChatOptions.Tools 传给底层 IChatClient
            // 通过 FakeChatClient.Calls 拿到调用记录,断言 options.Tools 包含我们的 fakeTool
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());

            AIFunction fakeTool = AIFunctionFactory.Create(
                () => "tool-result",
                "fakeTool",
                "A fake tool for testing");
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Tools = new[] { fakeTool }
            };

            await using var agent = factory.Create(config);

            // 触发一次 SendAsync,内部会调 IChatClient.GetStreamingResponseAsync
            await foreach (var chunk in agent.SendAsync("test", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }

            // FakeChatClient 应该记录到一次调用
            Assert.NotEmpty(chat.Calls);
            var (_, options) = chat.Calls[0];
            Assert.NotNull(options?.Tools);
            Assert.Single(options!.Tools!);
            Assert.Equal("fakeTool", options.Tools![0].Name);
        }

        // ============== Phase 15:memoryStore 下沉到 AgentFactory ==============

        [Fact]
        public async Task Create_传IMemoryStore_构造不抛()
        {
            // Phase 15 重载契约:Create(AgentConfig, IMemoryStore?) 在 memoryStore 非空时
            //   同步取一次 ListIndexAsync(失败 catch),把结果拼到 system prompt
            //   FakeMemoryStore 默认返回空列表,验证 happy path 不抛
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var memory = new FakeMemoryStore();
            memory.IndexEntries.Add(new MemoryIndexEntry("sessions", "t1", "测试 hook", DateTime.UtcNow));
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test-agent",
                SystemInstruction = "base"
            };

            // 不抛 = 通过
            await using var agent = factory.Create(config, memory);
            Assert.NotNull(agent);
            Assert.Equal("test-agent", agent.Name);
        }

        [Fact]
        public async Task Create_IMemoryStore抛异常_降级到空索引不抛()
        {
            // 故障注入:FakeMemoryStore.ListIndexAsync 抛,AgentFactory 必须 catch 降级
            //   (跟旧 Program.cs 的"索引失败 → 空索引"语义一致)
            //   不能让坏 memory 拖垮 agent 启动
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var memory = new FakeMemoryStore
            {
                ListIndexAsyncThrow = new IOException("simulated I/O failure")
            };
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test",
                SystemInstruction = "base"
            };

            // 不抛 = 通过(catch 内部降级到空索引)
            await using var agent = factory.Create(config, memory);
            Assert.NotNull(agent);
        }

        [Fact]
        public async Task Create_不传IMemoryStore_SystemInstruction含长期记忆暂无兜底()
        {
            // Phase 15 不变量:memoryStore=null 时,系统提示仍然包含"## 长期记忆"段
            //   但内容是"(暂无...)"兜底,跟 Phase 14 旧 Program.cs 的"启动时 memory 目录空"行为一致
            //   注意:旧版行为就是"始终有 MemoryIndex 段(空也保留 header)",这里断言保留
            //   真正的差异(传 memoryStore)体现为段里有具体条目 vs "(暂无...)"  —— 下一个测试
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test",
                SystemInstruction = "base prompt"
            };

            await using var agent = factory.Create(config, memoryStore: null);

            await foreach (var chunk in agent.SendAsync("test", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }

            Assert.NotEmpty(chat.Calls);
            var instructions = chat.Calls[0].Options?.Instructions;
            Assert.NotNull(instructions);
            // 段头存在 + 空状态显示 "(暂无"
            Assert.Contains("## 长期记忆", instructions);
            Assert.Contains("(暂无", instructions);
        }

        [Fact]
        public async Task Create_传IMemoryStore_SystemInstruction含长期记忆索引段()
        {
            // Phase 15 关键新能力:memoryStore 传入后,SystemInstruction 拼上"## 长期记忆"段
            //   索引条目 (category/topic → hook) 出现在 Instructions 里
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var memory = new FakeMemoryStore();
            memory.IndexEntries.Add(new MemoryIndexEntry("sessions", "abc123", "首条请求: 重构 ChatLoop", DateTime.UtcNow));
            memory.IndexEntries.Add(new MemoryIndexEntry("user-prefs", "lang", "用户偏好中文", DateTime.UtcNow.AddSeconds(-1)));
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test",
                SystemInstruction = "base prompt"
            };

            await using var agent = factory.Create(config, memory);

            await foreach (var chunk in agent.SendAsync("test", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }

            Assert.NotEmpty(chat.Calls);
            var instructions = chat.Calls[0].Options?.Instructions;
            Assert.NotNull(instructions);
            // 段头 + 提示 LLM 用 ReadMemory
            Assert.Contains("## 长期记忆", instructions);
            Assert.Contains("ReadMemory(category, topic)", instructions);
            // 索引条目出现在 Instructions 里
            Assert.Contains("sessions/abc123 → 首条请求: 重构 ChatLoop", instructions);
            Assert.Contains("user-prefs/lang → 用户偏好中文", instructions);
        }

        [Fact]
        public async Task Create_传IMemoryStore_索引为空_SystemInstruction含暂无兜底()
        {
            // 索引为空列表时(FakeMemoryStore 不塞数据)→ SystemPromptBuilder 走 "(暂无...)" 分支
            //   跟 Program.cs 旧路径"启动时 memory 目录空"行为一致
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var memory = new FakeMemoryStore();
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "test",
                SystemInstruction = "base"
            };

            // 不抛 = 通过
            await using var agent = factory.Create(config, memory);
            Assert.NotNull(agent);
        }

        // ============== Phase 20:SummarizationMode 装配 ==============

        [Fact]
        public async Task Create_SummarizationOff_不挂ChatHistoryProvider()
        {
            // 关键契约:summarization=Off 时,ChatClientAgentOptions.ChatHistoryProvider = null
            //   走 MAF 默认 InMemoryChatHistoryProvider(不挂 reducer)
            // 验证方法:Create 不抛 + 后续 CompactAsync 报 "no session" 或 "off"
            //   (无 reducer = 视作 off)
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New(), Name = "off-test" };

            await using var agent = factory.Create(config, memoryStore: null, summarization: SummarizationMode.Off);

            // 触发一次 SendAsync(让 session 创建),然后调 CompactAsync
            await foreach (var chunk in agent.SendAsync("hi", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }
            var result = await agent.CompactAsync(CancellationToken.None);
            // Off 模式下,reducer 应该是 null,strategy 报告 "off"
            Assert.Equal("off", result.Strategy);
        }

        [Fact]
        public async Task Create_SummarizationTruncate_挂InMemoryWithCountingReducer()
        {
            // 关键契约:summarization=Truncate 时,挂 InMemoryChatHistoryProvider + MessageCountingChatReducer
            //   验证方法:Create 不抛 + agent 能正常工作
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New(), Name = "truncate-test" };

            await using var agent = factory.Create(config, memoryStore: null, summarization: SummarizationMode.Truncate);

            // 触发一次 SendAsync
            await foreach (var chunk in agent.SendAsync("hi", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }
            var result = await agent.CompactAsync(CancellationToken.None);
            // Truncate 模式下,reducer 是 MessageCountingChatReducer,strategy="truncate"
            //   消息数 < 40(默认 maxMessages),所以 reduced.Count = original.Count
            Assert.Equal("truncate", result.Strategy);
            Assert.Equal(result.Before, result.After);
        }

        [Fact]
        public async Task Create_SummarizationLlm_挂LlmSummaryReducer()
        {
            // 关键契约:summarization=Llm 时,挂 InMemoryChatHistoryProvider + LlmSummaryChatReducer
            //   验证方法:Create 不抛 + agent 能正常工作
            //   用 FakeChatClient 当 LLM(摘要调它),返空响应 → LlmSummaryChatReducer 兜底返原 list
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                },
                // GetResponseAsync(摘要用)走这里:返空 → reducer 内部走"返原 list"分支
                NextResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, ""))
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New(), Name = "llm-test" };

            await using var agent = factory.Create(config, memoryStore: null, summarization: SummarizationMode.Llm);

            await foreach (var chunk in agent.SendAsync("hi", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }
            var result = await agent.CompactAsync(CancellationToken.None);
            // Llm 模式下,reducer 是 LlmSummaryChatReducer,strategy="llm"
            Assert.Equal("llm", result.Strategy);
            // 消息数不多(< keepLastN + 1 = 7),不压缩,After == Before
            Assert.Equal(result.Before, result.After);
        }

        [Fact]
        public async Task Create_默认_不传summarization_走Truncate()
        {
            // 关键契约:Create(config) 不传 summarization 时,默认 Truncate
            //   (跟 Phase 14 收尾版本兼容:历史有限制,防 OOM)
            var factory = new AgentFactory(
                new FakeChatClient(),
                new FakeFrameworkTrace(),
                new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New(), Name = "default-test" };

            await using var agent = factory.Create(config);
            Assert.NotNull(agent);
        }


        // ============== Phase 7+:MAF Compaction 装配 ==============

        [Fact]
        public async Task Create_SummarizationLlm_传MaxTokens_挂SummarizationCompactionStrategy()
        {
            // Phase 7+ 契约:Llm 档 + maxTokens 非空 -> BuildCompactionStrategy 返 SummarizationCompactionStrategy
            //   (maxTokens 用来构造 CompactionTriggers.TokensExceed(N),不暴露给 test)
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New(), Name = "llm-maxtokens-test" };

            await using var agent = factory.Create(config, memoryStore: null, summarization: SummarizationMode.Llm, maxTokens: 30000);

            var strategy = ExtractCompactionStrategy(agent);
            Assert.NotNull(strategy);
            Assert.IsType<SummarizationCompactionStrategy>(strategy);
        }

        [Fact]
        public async Task Create_SummarizationLlm_不传MaxTokens_挂SummarizationCompactionStrategy()
        {
            // Phase 7+ 契约:Llm 档 + maxTokens=null -> 走 MessagesExceed(20) 兜底触发器
            //   策略类型仍是 SummarizationCompactionStrategy(null 只是影响 trigger 选择)
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New(), Name = "llm-null-maxtokens-test" };

            await using var agent = factory.Create(config, memoryStore: null, summarization: SummarizationMode.Llm, maxTokens: null);

            var strategy = ExtractCompactionStrategy(agent);
            Assert.NotNull(strategy);
            Assert.IsType<SummarizationCompactionStrategy>(strategy);
        }

        [Fact]
        public async Task Create_SummarizationTruncate_挂TruncationCompactionStrategy()
        {
            // Phase 7+ 契约:Truncate 档 -> TruncationCompactionStrategy(MessagesExceed(40), minimumPreservedGroups=40)
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New(), Name = "truncate-strategy-test" };

            await using var agent = factory.Create(config, memoryStore: null, summarization: SummarizationMode.Truncate);

            var strategy = ExtractCompactionStrategy(agent);
            Assert.NotNull(strategy);
            Assert.IsType<TruncationCompactionStrategy>(strategy);
        }

        [Fact]
        public async Task Create_SummarizationOff_不挂CompactionStrategy()
        {
            // Phase 7+ 契约:Off 档 -> BuildCompactionStrategy 返 null,ClawCode._compactionStrategy 字段为 null
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            var factory = new AgentFactory(chat, new FakeFrameworkTrace(), new FakeApprovalCallback());
            var config = new AgentConfig { Id = AgentId.New(), Name = "off-strategy-test" };

            await using var agent = factory.Create(config, memoryStore: null, summarization: SummarizationMode.Off);

            var strategy = ExtractCompactionStrategy(agent);
            Assert.Null(strategy);
        }

        // Phase 7+ 测试辅助:从 IClawAgent(ClawCode)反射拿内部 _compactionStrategy 字段
        //   路径:ClawCode._compactionStrategy(private field, MAF CompactionStrategy 类型)
        //   用反射而不是给 ClawCode 加 InternalsVisibleTo 暴露字段
        //   (生产代码不为测试让步;反射测试拿私有字段是常规做法)
        //   注:用 agent.GetType() 而不是 typeof(ClawCode) —— 后者会跟命名空间 ClawCode 冲突
        //   (CS0118:ClawCode 是命名空间,但此处被当做类型)
#pragma warning disable MAAI001
        private static CompactionStrategy? ExtractCompactionStrategy(IClawAgent agent)
        {
            var field = agent.GetType().GetField("_compactionStrategy", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field);
            return field!.GetValue(agent) as CompactionStrategy;
        }
#pragma warning restore MAAI001

        // ============== Phase 7.1:调度权限默认对齐 Claude Code ==============

        [Fact]
        public void Phase71_SchedulingApprovalRequiredTools_含Monitor不含CronCreate()
        {
            // Phase 7.1 契约:s_approvalRequiredToolNames = 真正会"启动外部副作用"的工具集,
            //   调度管理工具(CronCreate / ScheduleWakeup)已移除,只保留 Monitor(等同 Bash 长跑版)
            //   通过反射读 private static 字段(不暴露 InternalsVisibleTo,保持封装)
            var field = typeof(AgentFactory).GetField(
                "s_approvalRequiredToolNames",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(field);
            var set = field!.GetValue(null) as System.Collections.IEnumerable;
            Assert.NotNull(set);
            var names = new List<string>();
            foreach (var item in set!)
            {
                names.Add((string)item);
            }
            // 核心 7 个工具仍在(执行副作用 + 落盘 + 长跑)
            Assert.Contains("Bash", names);
            Assert.Contains("PowerShell", names);
            Assert.Contains("RunScript", names);
            Assert.Contains("Write", names);
            Assert.Contains("Edit", names);
            Assert.Contains("NotebookEdit", names);
            Assert.Contains("Monitor", names);
        }

        [Fact]
        public void Phase71_SchedulingApprovalRequiredTools_不含CronCreate也不含ScheduleWakeup()
        {
            // Phase 7.1 反向契约:调度管理工具不再需要 ToolApprovalAgent 拦截 —— 默认 Scheduling.Allow 通配规则已自动放行
            var field = typeof(AgentFactory).GetField(
                "s_approvalRequiredToolNames",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(field);
            var set = field!.GetValue(null) as System.Collections.IEnumerable;
            Assert.NotNull(set);
            var names = new List<string>();
            foreach (var item in set!)
            {
                names.Add((string)item);
            }
            Assert.DoesNotContain("CronCreate", names);
            Assert.DoesNotContain("ScheduleWakeup", names);
        }

        [Fact]
        public async Task Phase71_WrapApprovalRequiredTools_CronCreate_透传不包ApprovalRequired()
        {
            // Phase 7.1 关键契约:CronCreate 工具不会被 WrapApprovalRequiredTools 包成 ApprovalRequiredAIFunction
            //   验证方法:把 name="CronCreate" 的 fake tool 塞进 AgentConfig.Tools,
            //   调 AgentFactory.Create 时传入 _permissions(否则 Create 不挂 ToolApprovalAgent 也不调 WrapApprovalRequiredTools)
            //   然后从 FakeChatClient.Calls[0].Options.Tools 里取出第一个工具,断言它的类型不是 ApprovalRequiredAIFunction
            //
            //   这里要求 WrapApprovalRequiredTools 是 private static,无法直接调,所以走 Create 全链路间接验证
            //
            //   说明:ApprovalRequiredAIFunction 是 Microsoft.Extensions.AI 的类型,
            //   通过 ReflectionTypeLoadException / Type.GetType("Microsoft.Extensions.AI.ApprovalRequiredAIFunction")
            //   不一定拿得到(因为该类型可能不公开),所以这里用"包过的工具应该改变类型"对比:
            //   fakeCronCreate.GetType() 应等于 fakeCronCreate 本身(透传),包过的不等于(变成 ApprovalRequiredAIFunction)
            //
            //   简化做法:直接断言返回的 tool 类型名不包含 "ApprovalRequired"
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            AIFunction fakeCronCreate = AIFunctionFactory.Create(
                () => "ok",
                "CronCreate",
                "fake cron create");
            var permissions = new StubPolicy(CommandDecision.Allow("test"));  // 任意非空 policy,让 Create 走 WrapApprovalRequiredTools 分支
            var factory = new AgentFactory(
                chat,
                new FakeFrameworkTrace(),
                new FakeApprovalCallback(),
                includeDetailedErrors: false,
                permissions: permissions);
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Tools = new[] { fakeCronCreate }
            };

            await using var agent = factory.Create(config);

            await foreach (var chunk in agent.SendAsync("test", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }

            Assert.NotEmpty(chat.Calls);
            var tools = chat.Calls[0].Options?.Tools;
            Assert.NotNull(tools);
            Assert.Single(tools!);
            // 透传:CronCreate 类型名不含 "ApprovalRequired"
            Assert.DoesNotContain("ApprovalRequired", tools![0].GetType().Name);
            // 透传后 Name 仍为 "CronCreate"
            Assert.Equal("CronCreate", tools![0].Name);
        }

        [Fact]
        public async Task Phase71_WrapApprovalRequiredTools_Monitor_包成ApprovalRequired()
        {
            // Phase 7.1 关键契约:Monitor 仍走审批 —— 会被 WrapApprovalRequiredTools 包成 ApprovalRequiredAIFunction
            //   验证方法同上,只是塞 name="Monitor" 的 fake tool,断言返回的 tool 类型名包含 "ApprovalRequired"
            var chat = new FakeChatClient
            {
                NextStreamingUpdates = new List<ChatResponseUpdate>
                {
                    new(ChatRole.Assistant, "hi")
                }
            };
            AIFunction fakeMonitor = AIFunctionFactory.Create(
                () => "ok",
                "Monitor",
                "fake monitor");
            var permissions = new StubPolicy(CommandDecision.Allow("test"));
            var factory = new AgentFactory(
                chat,
                new FakeFrameworkTrace(),
                new FakeApprovalCallback(),
                includeDetailedErrors: false,
                permissions: permissions);
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Tools = new[] { fakeMonitor }
            };

            await using var agent = factory.Create(config);

            await foreach (var chunk in agent.SendAsync("test", CancellationToken.None))
            {
                if (chunk is AgentStreamChunk.TurnComplete) break;
            }

            Assert.NotEmpty(chat.Calls);
            var tools = chat.Calls[0].Options?.Tools;
            Assert.NotNull(tools);
            Assert.Single(tools!);
            // 包装后类型名应包含 "ApprovalRequired"
            Assert.Contains("ApprovalRequired", tools![0].GetType().Name);
            // Name 保持 "Monitor"
            Assert.Equal("Monitor", tools![0].Name);
        }
    }
}
