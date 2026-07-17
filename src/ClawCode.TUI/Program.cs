using ClawCode.Agents;
using ClawCode.Agents.Extensions;
using ClawCode.Agents.Memory;
using ClawCode.Agents.Skills;
using ClawCode.Agents.Subagent;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Memory;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using ClawCode.Core.Security;
using ClawCode.TUI.Approval;
using ClawCode.TUI.Checkpoints;
using ClawCode.TUI.Configuration;
using ClawCode.TUI.Rendering;
using Microsoft.Extensions.AI;
using OpenAI;
using Spectre.Console;
using System;
using System.ClientModel;
using System.Collections.Generic;
using System.Threading;

namespace ClawCode.TUI
{
    /// <remarks>
    /// ClawCode.TUI 入口 —— 装配 + 运行。
    /// 装配:配置 / IChatClient / trace / approval / factory / AgentConfig / ChatLoop
    /// 运行:调 chatLoop.RunAsync(cts.Token),finally 兜底 DisposeAsync
    /// 故意不持有 agent / trace pump / 主循环 —— 那些都是 ChatLoop 的运行期状态
    /// </remarks>
    public class Program
    {
        private static async Task<int> Main(string[] args)
        {
            // ============== 0. 控制台编码(必须在第一行,先于任何 Console.Error.WriteLine)==============
            // 中文 Windows CMD 默认 codepage 936(GBK),Spectre.Console 输出 CJK / emoji 会乱码
            //   显式 UTF-8 后,后续 Console.Error.WriteLine("[错误] LLM.ApiKey 未配置...") 也能正常显示
            //   try/catch 吞异常:某些终端(管道 / 重定向)不支持改编码,不能因此阻断启动
            try
            {
                Console.OutputEncoding = System.Text.Encoding.UTF8;
                Console.InputEncoding = System.Text.Encoding.UTF8;
            }
            catch { /* broken terminal - don't block startup */ }

            // ============== 1. 配置加载 + ApiKey 验证 ==============
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var configDir = Path.Combine(userProfile, ".clawcode");
            var appConfig = ConfigurationBootstrapper.Load(configDir);

            // Bootstrapper 已经自动创建了文件 —— 空 ApiKey 时引导用户编辑或用 env var,别让黑盒报错
            if (string.IsNullOrWhiteSpace(appConfig.LLM.ApiKey))
            {
                Console.Error.WriteLine("[错误] LLM.ApiKey 未配置。请通过以下任一方式设置:");
                Console.Error.WriteLine("  1) 编辑 " + Path.Combine(configDir, "appsettings.json") + " 的 LLM.ApiKey 字段");
                Console.Error.WriteLine("  2) 设置环境变量 $env:LLM_API_KEY = 'your-key'");
                return 1;
            }

            // ============== 2. 造 IChatClient(OpenAI 兼容端点) ==============
            // OpenAIClientOptions 只设 Endpoint;DeepSeek / Moonshot / Ollama 都走 OpenAI 协议,这套代码通吃
            var options = new OpenAIClientOptions { Endpoint = new Uri(appConfig.LLM.Endpoint) };

            var openAiClient = new OpenAIClient(new ApiKeyCredential(appConfig.LLM.ApiKey), options);

            var chatClient = openAiClient.GetChatClient(appConfig.LLM.Model).AsIChatClient();

            // FastModel:Web 工具二次摘要用的便宜模型;留空则降级用主 Model
            //   跟主 client 同一个 openAiClient(共用 Endpoint + ApiKey),只是 model 名不同
            //   裸 IChatClient(不挂 UseFunctionInvocation)—— 摘要是纯文本生成,不需要工具循环
            var fastModelName = string.IsNullOrWhiteSpace(appConfig.LLM.FastModel)
                ? appConfig.LLM.Model
                : appConfig.LLM.FastModel;
            var summarizerClient = openAiClient.GetChatClient(fastModelName).AsIChatClient();
            var webSummarizer = new ClawCode.Agents.Tools.WebContentSummarizer(summarizerClient);

            // ============== 3. trace + TracePanel(ChatLoop 启 pump) ==============
            // 共享 trace:factory 构造用一份,ChatLoop 启 pump 订阅用同一份(它俩是同一个对象)
            IFrameworkTrace trace = new FrameworkTrace();
            // TracePanel 默认 Enabled=false —— 流式期间不打印,跟 LLM 输出不交错
            var tracePanel = new TracePanel();

            // ============== 4. approval + shell policy + process runner ==============
            var workspaceAccess = new WorkspaceAccessSession();   // 进程内 grant 记录
            // 把 trace 一起传进去 —— 审批前后 publish AwaitingApproval/ApprovalResolved 事件
            //   trace panel 看得到"等待审批"和"审批结果",用户视角上下文更完整
            IFrameworkApprovalCallback approvalCallback = new TuiApprovalCallback(workspaceAccess, trace);
            // Phase Y1:policy 加 workspaceRoot 注入
            //   通配规则 "Write(*)" / "Edit(*)" 会自动要求目标路径在 workspace 内
            //   用户配 "Write(/etc/**)" / "Write(/tmp/foo)" 这种精确规则不受影响
            ICommandPermissionPolicy shellPolicy = new ConfigurablePermissionPolicy(
                allowRules: appConfig.Tools.Allow,
                denyRules: appConfig.Tools.Deny,
                workspaceRoot: appConfig.Workspace.Root,
                strictMode: appConfig.Workspace.StrictMode);
            IProcessRunner processRunner = new SystemProcessRunner();

            // ============== 5. 造 AgentFactory ==============
            // IncludeDetailedErrors 走配置开关(默认 false,生产安全)
            //   开发期可设 "Debug": { "IncludeDetailedErrors": true } 打开
            //   或 env var: $env:DEBUG__INCLUDE_DETAILED_ERRORS=true
            var includeDetailedErrors = appConfig.Debug.IncludeDetailedErrors;
            // LLM 重试配置:appConfig.LLM.Retry 默认 new()(LLMConfig 字段 init = new()),null 时兜底再 new()
            //   覆盖范围只主 Agent(Subagent / WebContentSummarizer 各自有降级路径)
            var retryConfig = appConfig.LLM.Retry ?? new LlmRetryConfig();
            // Phase 4:TodoStore 单例 -- TodoWriteTool(写)+ ClawCode(读,每轮 reminder)共享同一份
            //   TodoWrite 改 store,下一轮 SendAsync 从 store 读出全量,拼成 <system-reminder> 注入 LLM
            //   跟 ChatLoop 生命周期一致(进程内,不持久化)
            var todoStore = new TodoStore();
            // Phase 26:PlanModeState 单例 -- EnterPlanMode/ExitPlanMode 翻状态 + 写工具门禁查状态
            //   跟 TodoStore 同模式(进程内,不持久化),跟 ChatLoop 生命周期一致
            var planModeState = new PlanModeState();
            var factory = new AgentFactory(chatClient, trace, approvalCallback, includeDetailedErrors, retryConfig: retryConfig, todoStore: todoStore);

            // ============== 6. 造 AgentConfig(含 tools) ==============
            // workspaceRoot 优先用配置文件的,空则用当前目录
            var workspaceRoot = string.IsNullOrWhiteSpace(appConfig.Workspace.Root)
                ? Environment.CurrentDirectory
                : appConfig.Workspace.Root;

            // strictMode 直接读配置,不再硬编码 false
            //   true → 工具碰到越界路径直接抛 UnauthorizedAccessException(无人工审批)
            //   false → 工具碰到越界路径走 IFrameworkApprovalCallback 让用户确认
            // sensitiveMatcher:把 SecuritySensitivePatterns(用户配置)并入默认列表(SSH key / .env / id_rsa 等)
            //   命中时无论是否越界,文件工具都走 approval(写更敏感,严格模式直接抛)
            var sensitiveMatcher = new SensitivePathMatcher(appConfig.Tools.SecuritySensitivePatterns);
            var fileTools = DefaultTools.CreateFileToolSet(
                workspaceRoot: workspaceRoot, approval: approvalCallback, strictMode: appConfig.Workspace.StrictMode,
                permissions: shellPolicy, sensitivePaths: sensitiveMatcher, planMode: planModeState);
            var shellTools = DefaultTools.CreateShellToolSet(
                workspaceRoot: workspaceRoot, approval: approvalCallback, strictMode: appConfig.Workspace.StrictMode,
                permissions: shellPolicy, runner: processRunner, planMode: planModeState);
            var allTools = new List<AIFunction>(fileTools);
            allTools.AddRange(shellTools);

            // ============== 6.2.5 RunScript 工具(白名单受控的脚本执行) ==============
            // AllowedInterpreters 从配置读,留空 = 拒绝所有解释器(等价于禁用 RunScript)
            //   默认 ["python3", "node", "pwsh"] 在 RunScriptConfig 的 C# 默认值里,
            //   用户可在 appsettings.json 的 Tools.RunScript.AllowedInterpreters 覆盖
            allTools.Add(AIFunctionFactory.Create(new RunScriptTool(
                workspaceRoot: workspaceRoot,
                approval: approvalCallback,
                strictMode: appConfig.Workspace.StrictMode,
                allowedInterpreters: appConfig.Tools.RunScript.AllowedInterpreters,
                defaultTimeoutMs: appConfig.Tools.RunScript.DefaultTimeoutMs,
                maxTimeoutMs: appConfig.Tools.RunScript.MaxTimeoutMs,
                previewLines: appConfig.Tools.RunScript.PreviewLines,
                runner: processRunner,
                planMode: planModeState).RunScriptAsync));

            // ============== 6.3 Web 工具(WebFetch + WebSearch) ==============
            // 共享 HttpClient —— 每次 new HttpClient 会耗尽 socket,生产级硬要求
            //   Timeout 用 appConfig.Web.TimeoutMs(默认 15s)
            //   User-Agent 设个像样的,有些站会拒裸 HttpClient 默认 UA
            var webHttp = new HttpClient { Timeout = TimeSpan.FromMilliseconds(appConfig.Web.TimeoutMs) };
            webHttp.DefaultRequestHeaders.UserAgent.ParseAdd("ClawCode/1.0 (+https://github.com/clawcode)");
            var webTools = DefaultTools.CreateWebToolSet(
                http: webHttp,
                summarizer: webSummarizer,
                searchProviderName: appConfig.Web.SearchProvider,
                searchApiKey: appConfig.Web.SearchApiKey,
                searchEndpoint: appConfig.Web.SearchEndpoint,
                maxContentLength: appConfig.Web.MaxContentLength);
            allTools.AddRange(webTools);

            // ============== 6.3.5 smart-explore 工具(Phase 19:tree-sitter 视图) ==============
            //   跟 ReadFile 同款模板,共用 sensitivePaths(避免越界 / 敏感路径绕过)
            //   LLM 用 explore 先看骨架,再按需 ReadFile 读细节 —— 节省 context
            allTools.Add(DefaultTools.CreateExploreTool(
                workspaceRoot: workspaceRoot,
                approval: approvalCallback,
                strictMode: appConfig.Workspace.StrictMode,
                sensitivePaths: sensitiveMatcher));

            // ============== 6.4 TUI 专属交互工具 ==============
            // AskUserQuestion:让 LLM 在拿不准时把决策权交回用户(歧义澄清 / 方案选择)
            // PushNotification:长任务完成时弹桌面通知把用户拉回终端
            // 故意不跟 file/shell 混在 CreateFileToolSet/CreateShellToolSet 里 —— 它们依赖 console,
            //   跟内建工具的 workspace/approval 维度不同,放独立两行注册更清晰
            // 这两行要在 MCP 加载之前(allTools 已经包含它们 → builtinNames 种子才会带进去)
            allTools.Add(AIFunctionFactory.Create(new ClawCode.TUI.Tools.AskUserQuestionTool().AskUserQuestionAsync));
            allTools.Add(AIFunctionFactory.Create(new ClawCode.TUI.Tools.PushNotificationTool().PushNotificationAsync));

            // ============== 6.4.5 Phase 18:Subagent 工具(隔离子 agent) ==============
            //   SubagentFactory 共享主 agent 的 chatClient(同底层 HTTP 连接) + trace(子 agent 事件能上 trace panel)
            //   Subagent 工具走 ReadOnlyToolSet(只读工具白名单),子 agent 不能写文件/执行 shell
            //   配默认 60s timeout,防止子 agent 跑飞挂住主 agent
            //   includeDetailedErrors 走主配置开关(跟主 agent 一致,默认 false)
            var subagentFactory = new SubagentFactory(chatClient, trace, includeDetailedErrors);
            allTools.Add(SubagentTool.Create(subagentFactory, TimeSpan.FromSeconds(60), workspaceRoot));
            // Phase 18.x:SubagentBatch 工具(并发批量派发只读子 agent)
            //   复用同一个 subagentFactory(共享 chatClient + trace),不 new 第二个
            //   跟 SubagentTool 共用 ReadOnlyToolSet(子 agent 工具白名单),区别只是并发跑 + 给每个传唯一 Name
            allTools.Add(SubagentBatchTool.Create(subagentFactory, TimeSpan.FromSeconds(60), workspaceRoot));

            // ============== 6.4.7 Async Background Subagent 工具族(Phase 4-6) ==============
            //   5 个工具:SubagentLaunch / SubagentStatus / SubagentOutput / SubagentList / SubagentStop
            //   跟同步版 Subagent/SubagentBatch 并存 -- 默认用同步,需要并行才用 Launch
            //   registry 单例:跟 ChatLoop 生命周期一致,5 个工具共享同一份
            //   默认 5 min timeout(后台任务通常更重),可被 SubagentLaunch 的 timeoutSeconds 参数覆盖
            var subagentTaskRegistry = new SubagentTaskRegistry(trace);
            allTools.Add(SubagentLaunchTool.Create(subagentFactory, subagentTaskRegistry, workspaceRoot));
            allTools.Add(SubagentStatusTool.Create(subagentTaskRegistry));
            allTools.Add(SubagentOutputTool.Create(subagentTaskRegistry));
            allTools.Add(SubagentListTool.Create(subagentTaskRegistry));
            allTools.Add(SubagentStopTool.Create(subagentTaskRegistry));

            // ============== 6.4.6 Phase 4:TodoWrite 工具(任务清单管理) ==============
            //   覆盖式更新 todo 列表,ClawCode 在下一轮 SendAsync 自动注入 <system-reminder>
            //   todoStore 跟 SubagentFactory 同款:单例,跟 ChatLoop 生命周期一致
            //   注入点:agentFactory 已在 Section 5 new 时拿到同一份 todoStore(透传给 ClawCode)
            allTools.Add(TodoWriteTool.Create(todoStore));

            // ============== 6.4.8 Phase 26:EnterPlanMode / ExitPlanMode 工具 ==============
            //   EnterPlanMode 翻 planModeState.active=true,5 个写工具门禁开始拒执行
            //   ExitPlanMode 调 TuiPlanApprovalCallback 让用户审 plan,approve 后翻 active=false
            //   跟 TodoWrite 一样单例工具,顺序无所谓(注册完即可用)
            // Phase 26.5:PlanFileStore -- 把 plan markdown 落盘到 ~/.clawcode/plans/plan-<shortid>.md
            //   同 configDir 下(跟 session / memory / checkpoints 同根),目录在 store ctor 内创建
            //   LLM 后续可读回 plan 文件 / 引用具体路径,用户也方便手动管理
            var planApproval = new TuiPlanApprovalCallback(trace);
            var planFileStore = new PlanFileStore(Path.Combine(configDir, "plans"));
            allTools.Add(EnterPlanModeTool.Create(planModeState, trace));
            allTools.Add(ExitPlanModeTool.Create(planModeState, planApproval, trace, planFileStore));

            // ============== 6.5 加载 MCP 工具(启动期一次性) ==============
            // McpServers 是 Dictionary<string, McpServerConfig>,key 是 server 名字
            //   转成 List 时用 with 表达式把 key 填进 Name 字段(record 不可变,with 拷贝一份)
            //   失败的 server 在 LoadMcpServersAsync 内部已 catch + 打 stderr,这里不抛

            McpSession mcpSession;

            try
            {
                var mcpServerList = appConfig.McpServers.Select(kv => kv.Value with { Name = kv.Key }).ToList();
                // 把已装好的内建工具名当种子传进去 —— MCP 工具跟内建工具同名时才能检测到冲突并跳过
                //   不传的话 MCP 会静默注册同名工具,LLM 调用哪个由 SDK 决定,行为不可控
                var builtinNames = allTools.Select(t => t.Name).ToList();
                mcpSession = await McpToolsExtensions.LoadMcpServersAsync(mcpServerList, builtinNames, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 极端情况(LINQ 抛 / OOM):降级到空 session,内建工具照常跑
                Console.Error.WriteLine($"[MCP] 加载阶段异常,降级到无 MCP 工具: {ex.Message}");
                mcpSession = McpSession.Empty;   // 空会话,DisposeAsync 是空操作
            }


            allTools.AddRange(mcpSession.Tools);

            // ============== 6.6 加载 Skills(扫描说明书 + 资产,执行仍走 allTools) ==============
            // 只扫描三处: <workspaceRoot>/.clawcode/skills、~/.clawcode/skills、~/.agents/skills。
            // 不访问 .claude;不扫项目子目录;同名优先级 ProjectLocal > UserGlobal > SharedAgents。
            var skillScanner = new SkillScanner(workspaceRoot, userProfile);
            var skills = appConfig.Skills.Enabled
                ? skillScanner.ScanAll()
                : Array.Empty<SkillDescriptor>();
            var skillToolRegistry = new SkillToolRegistry(allTools);
            var skillRuntime = new SkillRuntime(skillToolRegistry);

            // 注册 LoadSkill 工具给 LLM:LLM 从系统提示词里的技能目录判断哪些技能有用,
            //   再调用此工具加载完整技能说明,不靠代码匹配
            if (skills.Count > 0)
            {
                allTools.Add(AIFunctionFactory.Create(
                    new LoadSkillTool(skills, skillRuntime).LoadSkill));
            }

            // 构造技能目录并追加到 SystemInstruction:让 LLM 知道有哪些技能可用,
            //   以及如何通过 LoadSkill 工具加载
            var skillCatalog = skillRuntime.BuildCatalog(skills);

            // ============== 6.6.5 Phase B:长期记忆索引 + ReadMemory 工具 ==============
            // Phase 15 后:memoryStore 不再在 Program.cs 拼索引/拼 prompt
            //   索引构造 + 拼到 system prompt 的"## 长期记忆"段 都下沉到 AgentFactory.Create(config, memoryStore)
            //   失败降级(空索引/暂无兜底)由工厂内部处理
            // ReadMemory 工具只要 memoryStore 不为 null 就注册 —— 没记忆也允许 LLM 探查(返回 [Memory Not Found])
            var memoryStore = new FileSystemMemoryStore(Path.Combine(configDir, "memory"));
            allTools.Add(AIFunctionFactory.Create(new ReadMemoryTool(memoryStore).ReadMemoryAsync));

            // ============== 6.7 身份 + 工作区上下文 ==============
            // Phase A:用默认 AgentIdentity + 自动检测 ProjectName(从 workspaceRoot 目录名)
            //   不引入 identity.json,不做 env var 覆盖(留 Phase A+ 扩展)
            //   两个字段进入 AgentConfig,后续 /status 等命令也能读
            var identity = new AgentIdentity();
            var workspaceContext = new WorkspaceContext
            {
                ProjectName = Path.GetFileName(workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            };

            // Phase 20:把 AppConfig.Summarization 字符串("off"/"truncate"/"llm")转成枚举
            //   解析失败(空 / 拼错)→ 降级到 Truncate(最稳,无 LLM 开销)
            var summarization = ParseSummarization(appConfig.Summarization);
            // Phase 22:MaxToken_Compact 从 AppConfig 透传给 AgentFactory
            //   null = 不启用 token 触发,Llm 档走原 keepLastN 逻辑
            //   非 null = 启用 token 触发(非系统消息 token 数 > 该值时压缩)
            var maxTokenCompact = appConfig.MaxToken_Compact;

            // Phase 15:不再在 Program.cs 直接调 SystemPromptBuilder.Build 拼 system instruction
            //   AgentConfig.SystemInstruction 改成"base prompt" (AgentSystemPrompt.Default)
            //   其它动态段(identity / workspace / skillCatalog / memoryIndex)由 AgentFactory.Create 内部拼
            //   这样 memoryStore 才能下沉到 Agent 层"看得到"索引 —— Phase 15 的核心收益
            var config = new AgentConfig
            {
                Id = AgentId.New(),                                  // 留空也能跑,这里显式生成
                Name = "ClawCode",                                  // 跟 ClawAgent 默认 "ClawAgent" 对齐成项目名
                SystemInstruction = AgentSystemPrompt.Default,      // base 提示,AgentFactory 内拼动态段
                Identity = identity,                          // Phase A 注入
                Workspace = workspaceContext,                 // Phase A 注入
                WorkspaceRoot = workspaceRoot,                // 装配期算出,工厂内拼到 Environment 段
                SkillCatalog = skills.Count > 0 ? skillCatalog : string.Empty,   // 技能目录,空 = 不附加段
                Tools = allTools
            };

            // ============== 7. 造 ChatLoop + display ==============
            // SessionStore:目录空则默认 ~/.clawcode/sessions
            var sessionDir = string.IsNullOrWhiteSpace(appConfig.Session.Directory)
                ? Path.Combine(configDir, "sessions")
                : appConfig.Session.Directory;
            var sessionStore = new Persistence.SessionStore(sessionDir, appConfig.Session.MaxSaved);

            // memoryStore 在 6.6.5 段已构造(本段之前),这里直接复用

            var display = new ChatDisplay();
            // 欢迎屏上下文:workspaceRoot/model/endpoint 都是装配期已知的值,tools 用最终合并后的数量
            var welcome = new WelcomeInfo
            {
                AppName = config.Name,
                WorkspaceRoot = workspaceRoot,
                Model = appConfig.LLM.Model,
                Endpoint = appConfig.LLM.Endpoint,
                ToolCount = allTools.Count,
                McpServerCount = mcpSession.ClientCount,
                McpToolCount = mcpSession.Tools.Count,
                SkillCount = skills.Count
            };
            // Phase 20:决策日志存储 —— /checkpoint 命令落盘位置
            //   默认 ~/.clawcode/checkpoints/,每个 checkpoint 一个 markdown 文件
            //   跟 SessionStore/MemoryStore 同源(都在 configDir 下),逻辑边界清晰
            var checkpointStore = new DecisionLogStore(Path.Combine(configDir, "checkpoints"));
            var chatLoop = new ChatLoop(factory, display, tracePanel, trace, config, appConfig.Tools, sessionStore, welcome, memoryStore, checkpointStore, summarization, maxTokenCompact);

            // ============== 8. Ctrl+C 用 CancellationToken 转发 ==============
            // 不用 exitRequested 标志位的原因:ct 能透传到 SendAsync,LLM 流能立即中断
            //   标志位做不到 —— 只能等 while 下一轮检查时才生效,流期间会卡住
            var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;     // 阻止 .NET 默认强杀进程
                cts.Cancel();         // 通知 ChatLoop while 退出 + LLM 流取消
                AnsiConsole.MarkupLine("[grey]\n(收到 Ctrl+C,准备退出)[/]");
            };

            // ============== 9. 跑 + 兜底 dispose ==============
            try
            {
                await chatLoop.RunAsync(cts.Token).ConfigureAwait(false);
            }
            finally
            {
                await chatLoop.DisposeAsync().ConfigureAwait(false);
                // Phase 7:取消所有还在跑的后台 subagent + 等 5s 让它们清理,防进程退出后 zombie
                await subagentTaskRegistry.DisposeAllAsync().ConfigureAwait(false);
                await mcpSession.DisposeAsync().ConfigureAwait(false);
                webHttp.Dispose();
            }
            return 0;
        }

        // Phase 20:把 AppConfig.Summarization 字符串("off"/"truncate"/"llm")转成 AgentFactory.SummarizationMode
        //   解析失败(空 / 拼错 / 大小写错)→ 降级到 Truncate(最稳,无 LLM 开销)
        //   不抛:配置错不能阻止 agent 启动
        private static SummarizationMode ParseSummarization(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return SummarizationMode.Truncate;
            return raw.Trim().ToLowerInvariant() switch
            {
                "off" => SummarizationMode.Off,
                "truncate" => SummarizationMode.Truncate,
                "llm" => SummarizationMode.Llm,
                _ => SummarizationMode.Truncate,   // 兜底:未知值走 Truncate,稳
            };
        }
    }
}
