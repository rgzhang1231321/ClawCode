using ClawCode.Agents.Memory;
using ClawCode.Agents.PromptEngineering;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Memory;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ClawCode.Agents
{
    /// <summary>
    /// Phase 20:会话历史压缩策略。决定 <see cref="InMemoryChatHistoryProvider"/> 是否挂 reducer、用哪种。
    /// - <see cref="Off"/>      = 不挂 reducer(MAF 默认行为,所有消息都保留)
    /// - <see cref="Truncate"/> = 挂 <see cref="MessageCountingChatReducer"/>(限条数,丢弃最老)
    /// - <see cref="Llm"/>      = 挂 <see cref="LlmSummaryChatReducer"/>(调 LLM 把老消息压成摘要)
    /// </summary>
    public enum SummarizationMode
    {
        /// <summary>禁用压缩。历史无限增长,适合短会话 / debug。</summary>
        Off,
        /// <summary>滑动窗口截断(默认 40 条)。轻量,无 LLM 开销,适合一般 coding 任务。</summary>
        Truncate,
        /// <summary>LLM 摘要(默认保留 6 条 + 1 段摘要)。长会话保持语义,代价是每次压缩一次 LLM 调用。</summary>
        Llm,
    }

    public sealed class AgentFactory: IAgentFactory
    {
        private readonly IChatClient _chatClient;
        private readonly IFrameworkTrace _trace;
        private readonly IFrameworkApprovalCallback _approvalCallback;
        // 开发/调试开关:把工具异常 stack trace / 内部路径回灌给 LLM
        //   true  -> 方便开发期诊断(LLM 能看到详细错误)
        //   false -> 生产安全(只回简短错误,防泄漏内部结构/路径)
        // 跟 UseFunctionInvocation.IncludeDetailedErrors 直接对应
        private readonly bool _includeDetailedErrors;
        /// <summary>
        /// 创建 <see cref="IClawAgent"/> 实例的工厂。
        /// 把传入的 <see cref="IChatClient"/> 装进 <see cref="ChatClientAgent"/>,
        /// 再包成我们自己的 <see cref="ClawCode"/>。
        ///
        /// Phase 2 最小实现:不挂中间件管线、不挂工具审批(那些是后续 Phase 的事)。
        /// </summary>
        public AgentFactory(IChatClient chatClient, IFrameworkTrace trace, IFrameworkApprovalCallback approvalCallback, bool includeDetailedErrors = false)
        {
            _chatClient = chatClient?? throw new ArgumentNullException(nameof(chatClient));
            _trace = trace?? throw new ArgumentNullException(nameof(trace));
            _approvalCallback = approvalCallback?? throw new ArgumentNullException(nameof(approvalCallback))    ;
            // 默认 false:绝对不要在用户没主动打开的情况下把内部细节喂给 LLM
            _includeDetailedErrors = includeDetailedErrors;
        }

        /// <summary>
        /// 满足 <see cref="IAgentFactory"/> 接口的实现 -- 走新重载,memoryStore 传 null。
        /// 不带 memory = 行为与 Phase 14 收尾版本一致(系统提示不含 MemoryIndex 段)。
        /// summarization 默认 <see cref="SummarizationMode.Truncate"/>。
        /// </summary>
        public IClawAgent Create(AgentConfig agentConfig)
        {
            return Create(agentConfig, memoryStore: null, summarization: SummarizationMode.Truncate);
        }

        /// <summary>
        /// Phase 15 重载 -- 接受可选 <see cref="IMemoryStore"/>。
        /// memoryStore=null + summarization=Truncate = 行为与 Phase 14 收尾版本一致。
        /// </summary>
        public IClawAgent Create(AgentConfig agentConfig, IMemoryStore? memoryStore)
        {
            return Create(agentConfig, memoryStore, SummarizationMode.Truncate);
        }

        /// <summary>
        /// Phase 20 重载 -- 接受 summarization 模式,挂对应的 <see cref="IChatReducer"/>。
        /// summarization:
        ///   - <see cref="SummarizationMode.Off"/>      -> ChatHistoryProvider = null(MAF 默认)
        ///   - <see cref="SummarizationMode.Truncate"/> -> 挂 <see cref="MessageCountingChatReducer"/>(maxMessages=40)
        ///   - <see cref="SummarizationMode.Llm"/>      -> 挂 <see cref="LlmSummaryChatReducer"/>(keepLastN=6,调本 chatClient 摘要)
        /// 选择 IClawAgent 加新重载不改 <see cref="IAgentFactory"/> 接口:
        ///   - 不破坏现有 IAgentFactory 的 mock/test
        ///   - 调用方(Program.cs / ChatLoop)用具体类型拿到新能力
        /// Phase 22:maxTokens 仅对 Llm 档生效 -- 非 null 时按 token 触发压缩,null 走原 keepLastN 消息数触发
        /// Phase 23:改用 LLM 返回的 TotalTokenCount 触发(替代本地 TokenCounter),通过 UsageCapturingChatClient 捕获
        /// </summary>
        public IClawAgent Create(AgentConfig agentConfig, IMemoryStore? memoryStore, SummarizationMode summarization, int? maxTokens = null)
        {
            ArgumentNullException.ThrowIfNull(agentConfig, nameof(agentConfig));

            // 同步取 memory 索引 -- 失败(目录权限/IO/JSON 损坏)不抛,降级到空索引
            //   跟旧 Program.cs 路径同语义,让 LLM 系统提示的"## 长期记忆"段始终存在(空也显示"暂无"兜底)
            IReadOnlyList<MemoryIndexLine>? memoryIndex = null;
            if (memoryStore is not null)
            {
                try
                {
                    var indexEntries = memoryStore.ListIndexAsync(maxEntries: 50).GetAwaiter().GetResult();
                    memoryIndex = indexEntries
                        .Select(e => new MemoryIndexLine(e.Category, e.Topic, e.Hook))
                        .ToList();
                }
                catch
                {
                    // 索引构建失败 -> 空索引 -> SystemPromptBuilder 走"(暂无...)"分支
                    //   不让坏 memory 拖垮 agent 启动
                    memoryIndex = null;
                }
            }

            // 拼完整 SystemInstruction:base + identity + environment + workspace + skillCatalog + memoryIndex
            //   base = agentConfig.SystemInstruction(装配期是 AgentSystemPrompt.Default,纯静态策略)
            //   其它段从 AgentConfig 字段透传(Identity / Workspace / WorkspaceRoot / SkillCatalog)
            //   OsVersion 直接用 Environment.OSVersion.VersionString(运行时,不需要外部注入)
            var systemInstruction = new SystemPromptBuilder().Build(new SystemPromptRequest(
                BasePrompt: agentConfig.SystemInstruction,
                Identity: agentConfig.Identity,
                Workspace: agentConfig.Workspace,
                WorkspaceRoot: agentConfig.WorkspaceRoot ?? string.Empty,
                OsVersion: Environment.OSVersion.VersionString,
                SkillCatalog: agentConfig.SkillCatalog,
                MemoryIndex: memoryIndex));

            var chatOptions = new ChatOptions()
            {
                Instructions = systemInstruction,
            };
            if (agentConfig.Tools is { Count: > 0 })
            {
                chatOptions.Tools = [..agentConfig.Tools];
            }

            // Phase 23:每次 Create 都 new 一个 capturer -- /new、/resume 重建 agent 时
            //   LastTotalTokens 自然重置为 null(第一次请求不靠 usage 判断,走 keepLastN+1 兜底)
            //   capturer 在 pipeline 和 LlmSummaryChatReducer 之间共享:
            //     - 主聊天经过 pipeline 时 capturer 捕获每次响应的 TotalTokenCount
            //     - reducer 读 capturer.LastTotalTokens 判断要不要压缩
            //     - reducer 自己调 LLM 拿摘要也走 capturer,摘要 usage 会立刻被下一次主请求覆盖
            //   不在 AgentFactory 构造里建 -- 那样跨 agent 共享,无法 per-session 重置
            var usageCapturer = new UsageCapturingChatClient(_chatClient);

            // ChatClientAgentOptions 所有字段显式赋值 -- 即便等于默认值,也显式写出
            // 1) 防止 MAF 升级时默认值变化引入行为漂移
            // 2) 代码 review / grep 时一眼看清当前 Agent 的全部行为意图
            // 参考 MAF 1.13 ChatClientAgentOptions:
            //   https://github.com/microsoft/agent-framework/blob/dotnet-1.13.0/dotnet/src/Microsoft.Agents.AI/ChatClient/ChatClientAgentOptions.cs
            //
            // Phase 20:ChatHistoryProvider 不再写死 null -- 按 summarization 决定挂哪个 reducer:
            //   - Off      -> null (MAF 默认 InMemoryChatHistoryProvider,不挂 reducer,history 无限增长)
            //   - Truncate -> 挂 MessageCountingChatReducer(限 40 条非 system 消息,保留最老 system)
            //   - Llm      -> 挂 LlmSummaryChatReducer(老消息压成 summary,保 6 条原样)
            // 触发时机统一 BeforeMessagesRetrieval:每次 SendAsync 拿 history 之前自动跑 reducer
            //   /compact 显式触发走 ClawCode.CompactAsync 路径,跟自动 trigger 不冲突
            var agentOptions = new ChatClientAgentOptions()
            {

                // -- 基础标识 --
                Id = string.IsNullOrWhiteSpace(agentConfig.Id.Value) ? null : agentConfig.Id.Value,
                Name = string.IsNullOrWhiteSpace(agentConfig.Name) ? null : agentConfig.Name,
                Description = null,

                // -- 模型运行时配置 --
                ChatOptions = chatOptions,

                // -- 历史 / Context 提供器 --
                // Phase 20:挂 ChatHistoryProvider(由 summarization 模式决定 null 还是带 reducer 的)
                // Phase 22:maxTokens 仅对 Llm 档生效,透传给 BuildLlmSummarizingProvider
                // Phase 23:usageCapturer 透传 -- Llm 档下 reducer 用它读 LastTotalTokens
                AIContextProviders = null,
                ChatHistoryProvider = BuildChatHistoryProvider(summarization, maxTokens, usageCapturer),

                // -- 关键:方案 B ---
                // 保留下方手写的 UseFunctionInvocation 中间件,告诉 ChatClientAgent
                // "我已经把 function invocation 装饰器手动接进 pipeline 了,不要再默认包一层"
                // 不开这个 -> ChatClientAgent 会调 WithDefaultAgentMiddleware 再包一次,可能两层重复
                UseProvidedChatClientAsIs = true,

                // -- ChatHistoryProvider 冲突处理策略 --
                // ClawCode 配 ChatHistoryProvider(summarization != Off 时也走这条),这三个字段决定
                // 当供应商自己返回 ConversationId(代表它自己管 history)时怎么办:
                //   Clear=true -> 清掉我们的 provider(默认)
                //   Warn=true -> 打 warning(默认)
                //   Throw=true -> 抛异常(默认)
                // OpenAI 协议不返 ConversationId,实际不会触发,这里显式写出来对齐默认值
                ClearOnChatHistoryProviderConflict = true,
                WarnOnChatHistoryProviderConflict = true,
                ThrowOnChatHistoryProviderConflict = true,

                // -- 实验性功能:全关 --
                // RequirePerServiceCallChatHistoryPersistence: 工具调用每轮都持久化(默认 false,在 run 结束持久化)
                // EnableMessageInjection: 允许工具在 function 循环里注入消息(默认 false)
                // EnableNonApprovalRequiredFunctionBypassing: 绕过不需要审批的工具(默认 false)
                // 1.13 标了 [Experimental(MAAI001)],显式设默认值也要压制告警
#pragma warning disable MAAI001
                RequirePerServiceCallChatHistoryPersistence = false,
                EnableMessageInjection = false,
                EnableNonApprovalRequiredFunctionBypassing = false,
#pragma warning restore MAAI001

            };

            // 方案 B: 手写 pipeline + UseFunctionInvocation
            // 1.13 起 ChatClientAgent 默认会调 WithDefaultAgentMiddleware(包含 FunctionInvokingChatClient)
            //   但因为我们设了 UseProvidedChatClientAsIs=true,这一步被跳过,这里手写的中间件就是最终生效的那层
            // 配 UseFunctionInvocation 等于告诉 MAF:"遇到 FunctionCallContent 时,自己找工具去执行,把结果塞回 FunctionResultContent"
            // 没有这一步,LLM 会"决定调工具"但 MAF 不会"真的去调",我们收不到 ToolResult chunk
            // 参见 src/ClawCode.Agents/ClawCode.cs 中 FunctionCallContent / FunctionResultContent 配对消费逻辑
            //
            // Phase 23:pipeline 顶层挂 usageCapturer(包在 _chatClient 外面)
            //   每次主聊天 LLM 调用的响应都会被 capturer 拦截,Usage.TotalTokenCount 存到 LastTotalTokens
            //   工具调用循环里多次 LLM 调用都会更新 capturer,最后一次的值就是基准(包含完整工具链的 token 数)
            var pipeline = usageCapturer
                .AsBuilder()
                .UseFunctionInvocation(configure: cfg =>
                {
                    // 10 轮上限:防 LLM 死循环调工具烧 token(默认 1 太严,40+ 危险)
                    cfg.MaximumIterationsPerRequest = 5;
                    // 同一轮的多个工具串行执行(默认 true,这里显式 false 跟 ReadFileTool 等幂等行为更搭)
                    cfg.AllowConcurrentInvocation = false;
                    // 把工具异常 stack trace 喂回 LLM:开发期打开方便诊断,生产必须关(防泄漏内部结构/路径)
                    // 走 _includeDetailedErrors 开关:默认 false(生产安全),用户在 appsettings.json 的
                    //   "Debug.IncludeDetailedErrors=true" 或 env var DEBUG__INCLUDE_DETAILED_ERRORS=true 才打开
                    cfg.IncludeDetailedErrors = _includeDetailedErrors;
                    // LLM 幻觉调了不存在的工具时,不要终止本轮,让模型自己重试
                    cfg.TerminateOnUnknownCalls = false;
                }).Build();
            var innerAgent = new ChatClientAgent(pipeline, agentOptions);

            return new ClawCode(innerAgent, agentConfig, _trace, _approvalCallback, summarization);
        }

        // Phase 20:按 SummarizationMode 决定挂什么 ChatHistoryProvider
        //   - Off      -> 把 options.ChatHistoryProvider 显式设为"空 InMemoryChatHistoryProvider"
        //                -- 因为 MAF ChatClientAgent 构造里看到 options.ChatHistoryProvider=null 时
        //                会自动 new 一个 InMemoryChatHistoryProvider()(见 MAF 1.13 ChatClientAgent.cs:136)
        //                那个自动建的 provider 没 ChatReducer,行为等价"off"
        //                显式给一个 InMemoryChatHistoryProvider() 不挂 reducer,跟 MAF 默认行为对齐,
        //                但让我们代码里能直接 cast ChatHistoryProvider 到 InMemoryChatHistoryProvider
        //                并识别"它是 off 模式"(ChatReducer=null)
        //   - Truncate -> InMemoryChatHistoryProvider + MessageCountingChatReducer(maxMessages=40)
        //   - Llm      -> InMemoryChatHistoryProvider + LlmSummaryChatReducer(keepLastN=6,调主 chat client 摘要)
        // MessageCountingChatReducer 标了 [Experimental(MEAI001)],跟 MAF 的 MAAI001 一样用 #pragma 抑制
        // Phase 23:加 usageCapturer 参数,Llm 档下透传给 reducer 当 usage 数据源
        private ChatHistoryProvider? BuildChatHistoryProvider(SummarizationMode mode, int? maxTokens, UsageCapturingChatClient usageCapturer)
        {
            return mode switch
            {
                // 不传 null:虽然 MAF 会自动填 InMemoryChatHistoryProvider() 兜底,但我们自己显式给一个
                //   这样 (ChatHistoryProvider as InMemoryChatHistoryProvider) 一定非空,CompactAsync 里
                //   统一通过 ChatReducer==null 识别"off"模式,分支清晰
                SummarizationMode.Off => new InMemoryChatHistoryProvider(),
                SummarizationMode.Truncate => BuildTruncatingProvider(),
                SummarizationMode.Llm => BuildLlmSummarizingProvider(maxTokens, usageCapturer),
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "未知 SummarizationMode"),
            };
        }

        private ChatHistoryProvider BuildTruncatingProvider()
        {
            // MessageCountingChatReducer(maxMessages=40):
            //   限 40 条非 system 消息(老 system 保留),超过丢最老
            //   MEAI 10.7 标 [Experimental(MEAI001)],跟 MAF MAAI001 同样的 #pragma 抑制策略
            //   触发事件 = BeforeMessagesRetrieval(每次 SendAsync 拿 history 前自动跑一次)
#pragma warning disable MEAI001
            return new InMemoryChatHistoryProvider(new InMemoryChatHistoryProviderOptions
            {
                ChatReducer = new MessageCountingChatReducer(targetCount: 40),
                ReducerTriggerEvent = InMemoryChatHistoryProviderOptions.ChatReducerTriggerEvent.BeforeMessagesRetrieval,
            });
#pragma warning restore MEAI001
        }

        private ChatHistoryProvider BuildLlmSummarizingProvider(int? maxTokens, UsageCapturingChatClient usageCapturer)
        {
            // LlmSummaryChatReducer(keepLastN=6):
            //   老消息调 LLM 压成结构化摘要 + 保留最后 6 条原样
            //   摘要用 Assistant role 包成 [Summary] 开头的消息,LLM 知道"这是历史摘要"
            //   失败兜底:LLM 抛异常时返原 list,不破坏 session
            // Phase 22:maxTokens 透传 -- 非 null 时按 token 触发压缩,null 走原 keepLastN 消息数触发
            // Phase 23:usageCapturer 同时作为 client(走 capturer -> 拦截 usage) 和 usageSource(读 LastTotalTokens)
            //   - 第一个参数 client:reducer 调 LLM 拿摘要走 capturer,摘要响应的 usage 也被捕获
            //   - 第二个参数 usageSource:reducer 读主聊天捕获的 LastTotalTokens 判断要不要压
            return new InMemoryChatHistoryProvider(new InMemoryChatHistoryProviderOptions
            {
                ChatReducer = new LlmSummaryChatReducer(usageCapturer, usageCapturer, keepLastN: 10, maxTokens: maxTokens),
                ReducerTriggerEvent = InMemoryChatHistoryProviderOptions.ChatReducerTriggerEvent.BeforeMessagesRetrieval,
            });
        }
    }
}
