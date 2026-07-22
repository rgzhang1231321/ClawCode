using ClawCode.Agents;
using ClawCode.Agents.Extensions;
using ClawCode.Agents.Memory;
using ClawCode.Agents.Orchestration;
using ClawCode.Agents.Scheduling;
using ClawCode.Agents.Skills;
using ClawCode.Agents.Subagent;
using ClawCode.Agents.Team;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Memory;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using ClawCode.Core.Security;
using ClawCode.Host.Checkpoints;
using ClawCode.Host.Configuration;
using ClawCode.Host.Persistence;
using ClawCode.Host.Prompts;
using Microsoft.Extensions.AI;
using OpenAI;
using System;
using System.ClientModel;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Host
{
    /// <summary>
    /// <see cref="AgentHost.BuildAsync"/> 的入参。
    /// 宿主(TUI / 未来 IPC 进程 / 测试)负责构造这些回调/工具实例,然后调 BuildAsync 拿 <see cref="BuiltHost"/>。
    /// </summary>
    /// <remarks>
    /// 设计原则:
    ///   - Host **不**感知 Spectre.Console / AnsiConsole —— 渲染/审批 UI 是宿主侧的事。
    ///   - 所有可注入项(trace / approval / plan approval / extra tools)都用接口抽象,
    ///     让不同宿主各自实现一份,Host 只负责把外部依赖拼成可运行的 BuiltHost。
    ///   - ApiKey 校验失败 / 配置缺失等"启动期错误"通过抛 <see cref="InvalidOperationException"/>
    ///     透传给宿主,宿主(本阶段是 TUI)负责输出友好提示并退出。
    /// </remarks>
    public sealed record AgentHostOptions(
        /// <summary>
        /// 配置目录,通常是 <c>~/.clawcode</c>。用于加载 appsettings.json + 定位 memory/sessions/checkpoints 子目录。
        /// </summary>
        string ConfigDir,
        /// <summary>
        /// 共享 trace。宿主先 new 一个 <see cref="ClawCode.Agents.FrameworkTrace"/> 传进来,
        /// BuildAsync 内部不再 new(避免 TuiApprovalCallback 等需要 trace 的组件拿到空引用)。
        /// </summary>
        IFrameworkTrace Trace,
        /// <summary>
        /// 工具审批回调(TUI 侧传 <c>TuiApprovalCallback</c>,IPC 侧传 IPC 自己的实现)。
        /// 必填 —— 没有审批,主循环就跑不起来。
        /// </summary>
        IFrameworkApprovalCallback ApprovalCallback,
        /// <summary>
        /// Plan 审批回调(TUI 侧传 <c>TuiPlanApprovalCallback</c>,IPC 侧可传自己的 stub)。
        /// 必填 —— ExitPlanMode 工具需要这个才能让用户审 plan。
        /// </summary>
        IPlanApprovalCallback PlanApprovalCallback,
        /// <summary>
        /// 进程内 grant 缓存。宿主在构造 ApprovalCallback 时 new 一个 WorkspaceAccessSession,
        /// 必须把同一个实例传进来,这样 BuildAsync 内部用 + BuiltHost.WorkspaceAccess 暴露的
        /// 是同一个对象,grant 缓存跨调用方/宿主侧能命中。
        /// </summary>
        WorkspaceAccessSession WorkspaceAccess,
        /// <summary>
        /// 宿主专属的额外工具(TUI 侧塞 AskUserQuestion / PushNotification)。
        /// 这些工具依赖控制台 / Spectre,不能放进 Host 默认工具集 —— 由宿主 opt-in 传入。
        /// 顺序:extra tools 排在 MCP 工具之前;MCP 工具检测同名冲突时还会带上它们的 name。
        /// </summary>
        IReadOnlyList<AIFunction>? ExtraTools = null,
        /// <summary>
        /// 用户 home 目录,用于 SkillScanner 定位 ~/.clawcode/skills 和 ~/.agents/skills。
        /// null = <see cref="Environment.SpecialFolder.UserProfile"/>。
        /// </summary>
        string? UserProfile = null
    );

    /// <summary>
    /// <see cref="AgentHost.BuildAsync"/> 的产物 —— 装配完的所有"长期存活"对象。
    /// 宿主拿到 BuiltHost 后,自己用这些字段组装运行期组件(TUI 侧喂给 ChatLoop,IPC 侧喂给 IpcLoop)。
    /// </summary>
    /// <remarks>
    /// BuiltHost 跟 ChatLoop 生命周期对齐:
    ///   - 宿主先 dispose ChatLoop(里面关 agent + trace pump)
    ///   - 再 dispose BuiltHost(关 MCP + 释放 HTTP 客户端)
    /// 跟原 Program.cs 的 finally 顺序保持一致,避免 zombie MCP 子进程 / socket 泄漏。
    /// </remarks>
    public sealed record BuiltHost(
        AgentFactory Factory,
        AgentConfig Config,
        IFrameworkTrace Trace,
        IMemoryStore? MemoryStore,
        SessionStore SessionStore,
        DecisionLogStore? CheckpointStore,
        McpSession McpSession,
        HttpClient WebHttp,
        SummarizationMode Summarization,
        int? MaxTokenCompact,
        WelcomeInfo Welcome,
        ToolsConfig ToolsConfig,
        WorkspaceAccessSession WorkspaceAccess,
        SubagentTaskRegistry SubagentTaskRegistry,
        // Phase 5:调度子系统注册表。SchedulingConfig.Enabled=false 时整个调度子系统不挂,
        //   此处传 null(对应 BuildAsync 内的"跳过装配"分支)。
        //   BuiltHost.DisposeAsync 对 null 短路 —— null 表示整个调度子系统没启用。
        //   Phase 6 接入 TuiAgentInjector / IpcAgentInjector 时仍走非空路径。
        SchedulingRegistry? SchedulingRegistry = null
    ) : IAsyncDisposable
    {
        /// <summary>
        /// 按原 Program.cs:357-368 的顺序清理,Phase 5 起扩展:
        ///   1) SchedulingRegistry(取消所有 cron/wakeup tick + 关闭 monitor 子进程 + 持久化 cron 表)
        ///   2) 子 agent registry(取消所有还在跑的后台 subagent,等 5s 让它们清理)
        ///   3) MCP session(关 stdio 子进程)
        ///   4) HTTP client(释放 socket)
        ///
        /// 顺序理由:
        ///   - 调度先于 subagent:SchedulingRegistry.TickAsync 每秒唤醒,可能触发 Monitor
        ///     子进程;subagent 也可能跑长时间命令。先停调度再清 subagent,避免两边同时
        ///     抢资源、留下孤儿 monitor 子进程。
        ///   - MCP 仍是最后杀:stdio 子进程跟 chat agent 强耦合,放在最后避免依赖它的
        ///     trace pump / approval 流先被切断(同 Phase 18.x 现状)。
        ///
        /// chatLoop.DisposeAsync 由宿主负责(在 host.DisposeAsync 之前),因为 chatLoop 是宿主侧构造的。
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (SchedulingRegistry is not null)
            {
                try
                {
                    await SchedulingRegistry.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[BuiltHost] SchedulingRegistry dispose error: {ex.Message}");
                }
            }
            await SubagentTaskRegistry.DisposeAllAsync().ConfigureAwait(false);
            await McpSession.DisposeAsync().ConfigureAwait(false);
            WebHttp.Dispose();
        }
    }

    /// <summary>
    /// Phase 2 装配入口 —— 把 TUI Program.cs 装配逻辑抽到这里,TUI 跟未来 IPC 共用。
    /// 严格按原 Program.cs 顺序迁移,行为零变化。
    /// </summary>
    public static class AgentHost
    {
        /// <summary>
        /// 装配一个完整的 ClawCode agent 运行时:
        ///   - 配置加载(包含 ApiKey 校验,失败抛 <see cref="InvalidOperationException"/>)
        ///   - LLM 客户端(主模型 + FastModel 摘要器)
        ///   - trace 实例(由宿主传入,Host 不再 new)
        ///   - permission policy / process runner / subagent factory / registry
        ///   - 工具集(file / shell / web / explore / ask-user / push-notify / subagent / todo / plan-mode / read-memory / MCP)
        ///   - skills 扫描 + skillRuntime + 技能目录
        ///   - memory store + ReadMemory 工具
        ///   - identity / workspace context / AgentConfig
        ///   - SessionStore / CheckpointStore
        ///   - WelcomeInfo 填好
        /// 失败兜底:
        ///   - ApiKey 空 -> 抛 <see cref="InvalidOperationException"/>(宿主负责友好提示 + return 1)
        ///   - MCP 加载异常 -> 降级到空 session(不影响其它工具)
        /// </summary>
        public static async Task<BuiltHost> BuildAsync(AgentHostOptions options, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(options.Trace);
            ArgumentNullException.ThrowIfNull(options.ApprovalCallback);
            ArgumentNullException.ThrowIfNull(options.PlanApprovalCallback);
            ArgumentNullException.ThrowIfNull(options.WorkspaceAccess);

            var configDir = options.ConfigDir;
            var userProfile = options.UserProfile
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // ============== 1. 配置加载 + ApiKey 验证 ==============
            // (从原 Program.cs:49-60 抽出,行为不变)
            var appConfig = ConfigurationBootstrapper.Load(configDir);

            if (string.IsNullOrWhiteSpace(appConfig.LLM.ApiKey))
            {
                // 抛异常:让宿主 catch + 输出友好提示 + return 1。
                // 原 Program.cs 是直接 Console.Error.WriteLine + return 1,Host 这里没法 return,
                //   把同样的错误信息塞到异常 Message 里,TUI catch 后用 ex.Message 输出。
                throw new InvalidOperationException(
                    "LLM.ApiKey 未配置。请通过以下任一方式设置:\n" +
                    $"  1) 编辑 {Path.Combine(configDir, "appsettings.json")} 的 LLM.ApiKey 字段\n" +
                    "  2) 设置环境变量 $env:LLM_API_KEY = 'your-key'");
            }

            // ============== 2. 造 IChatClient(OpenAI 兼容端点) ==============
            // (从原 Program.cs:62-77 抽出)
            var clientOptions = new OpenAIClientOptions { Endpoint = new Uri(appConfig.LLM.Endpoint) };
            var openAiClient = new OpenAIClient(new ApiKeyCredential(appConfig.LLM.ApiKey), clientOptions);
            var chatClient = openAiClient.GetChatClient(appConfig.LLM.Model).AsIChatClient();

            var fastModelName = string.IsNullOrWhiteSpace(appConfig.LLM.FastModel)
                ? appConfig.LLM.Model
                : appConfig.LLM.FastModel;
            var summarizerClient = openAiClient.GetChatClient(fastModelName).AsIChatClient();
            var webSummarizer = new WebContentSummarizer(summarizerClient);

            // ============== 3. trace ==============
            // (从原 Program.cs:81 抽出;trace 由宿主传入,BuiltHost.Trace 透传)
            IFrameworkTrace trace = options.Trace;

            // ============== 4. approval + shell policy + process runner ==============
            // (从原 Program.cs:86-98 抽出)
            //   workspaceAccess 由宿主传入(必须是宿主构造 ApprovalCallback 时用的同一个实例,
            //   grant 缓存才能跨调用方 / 宿主侧命中)。BuildAsync 内部不再 new。
            var workspaceAccess = options.WorkspaceAccess;
            IFrameworkApprovalCallback approvalCallback = options.ApprovalCallback;
            ICommandPermissionPolicy shellPolicy = new ConfigurablePermissionPolicy(
                allowRules: appConfig.Tools.Allow,
                denyRules: appConfig.Tools.Deny,
                workspaceRoot: appConfig.Workspace.Root,
                strictMode: appConfig.Workspace.StrictMode);
            IProcessRunner processRunner = new SystemProcessRunner();

            // ============== 5. 造 AgentFactory ==============
            // (从原 Program.cs:104-115 抽出)
            var includeDetailedErrors = appConfig.Debug.IncludeDetailedErrors;
            var retryConfig = appConfig.LLM.Retry ?? new LlmRetryConfig();
            var todoStore = new TodoStore();
            var planModeState = new PlanModeState();
            var factory = new AgentFactory(
                chatClient, trace, approvalCallback, includeDetailedErrors,
                retryConfig: retryConfig, todoStore: todoStore);

            // ============== 6. 造 AgentConfig(含 tools) ==============
            // (从原 Program.cs:118-275 抽出,注意 ExtraTools 插入到 allTools 列表里)
            var workspaceRoot = string.IsNullOrWhiteSpace(appConfig.Workspace.Root)
                ? Environment.CurrentDirectory
                : appConfig.Workspace.Root;

            var sensitiveMatcher = new SensitivePathMatcher(appConfig.Tools.SecuritySensitivePatterns);
            var fileTools = DefaultTools.CreateFileToolSet(
                workspaceRoot: workspaceRoot, approval: approvalCallback, strictMode: appConfig.Workspace.StrictMode,
                permissions: shellPolicy, sensitivePaths: sensitiveMatcher, planMode: planModeState);
            var shellTools = DefaultTools.CreateShellToolSet(
                workspaceRoot: workspaceRoot, approval: approvalCallback, strictMode: appConfig.Workspace.StrictMode,
                permissions: shellPolicy, runner: processRunner, planMode: planModeState);
            var allTools = new List<AIFunction>(fileTools);
            allTools.AddRange(shellTools);

            // RunScript 工具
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

            // Web 工具 + HttpClient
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

            // smart-explore 工具
            allTools.Add(DefaultTools.CreateExploreTool(
                workspaceRoot: workspaceRoot,
                approval: approvalCallback,
                strictMode: appConfig.Workspace.StrictMode,
                sensitivePaths: sensitiveMatcher));

            // NotebookEdit 工具(条件注册:仅当工作区根目录直下存在 .ipynb 才挂)
            //   避免给非 notebook 项目暴露无用工具,符合 Claude Code NotebookEdit 的行为
            if (WorkspaceHasIpynb(workspaceRoot))
            {
                allTools.Add(DefaultTools.CreateNotebookEditTool(
                    workspaceRoot: workspaceRoot,
                    approval: approvalCallback,
                    strictMode: appConfig.Workspace.StrictMode,
                    permissions: shellPolicy,
                    sensitivePaths: sensitiveMatcher,
                    planMode: planModeState));
            }

            // ExtraTools (宿主注入的额外工具,例如 TUI 的 AskUserQuestion / PushNotification)
            // 这两行要在 MCP 加载之前(allTools 已经包含它们 → builtinNames 种子才会带进去)
            if (options.ExtraTools is { Count: > 0 })
            {
                allTools.AddRange(options.ExtraTools);
            }

            // Phase 18/18.x:Subagent 工具(同步批量 + 异步后台)
            var subagentFactory = new SubagentFactory(chatClient, trace, includeDetailedErrors);
            allTools.Add(SubagentTool.Create(subagentFactory, TimeSpan.FromSeconds(60), workspaceRoot));
            allTools.Add(SubagentBatchTool.Create(subagentFactory, TimeSpan.FromSeconds(60), workspaceRoot));

            var subagentTaskRegistry = new SubagentTaskRegistry(trace);
            allTools.Add(SubagentLaunchTool.Create(subagentFactory, subagentTaskRegistry, workspaceRoot));
            allTools.Add(SubagentStatusTool.Create(subagentTaskRegistry));
            allTools.Add(SubagentOutputTool.Create(subagentTaskRegistry));
            allTools.Add(SubagentListTool.Create(subagentTaskRegistry));
            allTools.Add(SubagentStopTool.Create(subagentTaskRegistry));

            // Phase 5:调度子系统装配 —— 紧跟 Subagent 工具注册段,放在 TodoWrite/PlanMode 工具之前。
            //   顺序:Subagent → Scheduling → Workflow/Team → TodoWrite/Plan → MCP → Skills → Memory。
            //   跟 Subagent 同款插入到主流 —— ScheduleWakeup/CronCreate 跟 SubagentLaunch 同属
            //   "后台长跑任务"语义,LLM 选择时按 description 自决,不依赖插入顺序。
            //
            // 装配流程:
            //   1) SchedulingConfig.Enabled=false → 整个调度子系统不挂(BuiltHost.SchedulingRegistry=null)
            //   2) Enabled=true → 构造 CronPersistenceStore(可选)+ SchedulingRegistry + Start() + 工具注册
            //   3) Phase 5 阶段 injector 用 NullAgentInjector —— Phase 6 才接 TuiAgentInjector / IpcAgentInjector
            //
            // 权限策略(Phase 7):调度子系统使用独立的 ConfigurablePermissionPolicy,从
            //   appConfig.Scheduling.Allow / appConfig.Scheduling.Deny 构造。
            //   不再复用 shellPolicy(Tools.Allow/Deny) —— 用户可以独立配置 cron/wakeup/monitor
            //   规则,不会跟 shell/file 规则串台。workspaceRoot / strictMode 跟 shellPolicy 共用
            //   同一份(行为跟 Tools 策略对齐:同样的工作区约束)。
            SchedulingRegistry? schedulingRegistry = null;
            var schedulingConfig = appConfig.Scheduling;
            if (schedulingConfig.Enabled)
            {
                // 持久化文件路径解析:留空 → 默认 ~/.clawcode/{cron,wakeup,monitor}-jobs.json
                var cronPersistPath = string.IsNullOrWhiteSpace(schedulingConfig.CronPersistFile)
                    ? Path.Combine(configDir, "cron-jobs.json")
                    : schedulingConfig.CronPersistFile;
                // Phase 15:wakeup / monitor 持久化路径(同模式,跟 cron 共用 PersistJobs 开关)
                var wakeupPersistPath = string.IsNullOrWhiteSpace(schedulingConfig.WakeupPersistFile)
                    ? Path.Combine(configDir, "wakeup-jobs.json")
                    : schedulingConfig.WakeupPersistFile;
                var monitorPersistPath = string.IsNullOrWhiteSpace(schedulingConfig.MonitorPersistFile)
                    ? Path.Combine(configDir, "monitor-jobs.json")
                    : schedulingConfig.MonitorPersistFile;
                CronPersistenceStore? cronPersistence = schedulingConfig.PersistJobs
                    ? new CronPersistenceStore(cronPersistPath, schedulingConfig.DefaultTimezone)
                    : null;
                WakeupPersistenceStore? wakeupPersistence = schedulingConfig.PersistJobs
                    ? new WakeupPersistenceStore(wakeupPersistPath)
                    : null;
                MonitorPersistenceStore? monitorPersistence = schedulingConfig.PersistJobs
                    ? new MonitorPersistenceStore(monitorPersistPath)
                    : null;

                // Phase 5 阶段用 NullAgentInjector —— fire-and-forget 兜底,不真正注入到 ChatLoop。
                //   Phase 6 才替换为 TuiAgentInjector(TUI) / IpcAgentInjector(IPC),把 prompt
                //   enqueue 到 ChatLoop 输入队列 / 经 IpcProtocolWriter 发 wakeup_event chunk。
                schedulingRegistry = new SchedulingRegistry(
                    config: schedulingConfig,
                    injector: null,            // 内部 default 到 NullAgentInjector.Instance
                    trace: trace,
                    persistence: cronPersistence,
                    wakeupPersistence: wakeupPersistence,
                    monitorPersistence: monitorPersistence);

                try
                {
                    await schedulingRegistry.LoadAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // 加载失败不阻断启动 —— trace 告警 + 空 registry 继续跑
                    Console.Error.WriteLine($"[Scheduling] 持久化加载失败,降级到空 registry: {ex.Message}");
                }
                schedulingRegistry.Start();

                // Phase 7:调度子系统独立权限策略 —— 不再复用 shellPolicy(Tools.Allow/Deny),
                //   用户可以在 Scheduling.Allow/Deny 里只配 cron/wakeup/monitor 规则,不会影响 shell 工具,
                //   反过来 Tools.Allow/Deny 里写 "Bash(rm *)" 也不会误伤 Monitor。
                //   workspaceRoot / strictMode 跟 shellPolicy 共用同一份(行为跟 Tools 策略对齐:同样的工作区约束)。
                var schedulingPolicy = new ConfigurablePermissionPolicy(
                    allowRules: schedulingConfig.Allow,
                    denyRules: schedulingConfig.Deny,
                    workspaceRoot: appConfig.Workspace.Root,
                    strictMode: appConfig.Workspace.StrictMode);

                // 注册 5 个调度工具(CronCreate / CronDelete / CronList / ScheduleWakeup / Monitor)
                //   Phase 7 起:传入独立的 schedulingPolicy(从 Scheduling.Allow/Deny 构造),不再复用 shellPolicy。
                allTools.AddRange(DefaultTools.CreateSchedulingToolSet(
                    registry: schedulingRegistry,
                    config: schedulingConfig,
                    permissions: schedulingPolicy));
            }

            // Phase 1.3:Workflow 工具(Orchestrate)—— 装配命名 agent 字典 + MafOrchestrator。
            //   命名 agent 配置从 appsettings.json 的 Workflow:Agents[] 读,
            //   每条 NamedWorkflowAgent 展开成一个 ChatClientAgent(走同一 factory + tool whitelist),
            //   一次性灌进 NamedAgentRegistry(单例),由 Workflow 和 Phase 2 Team 共享。
            var namedAgents = BuildNamedAgentsFromConfig(factory, appConfig, allTools, chatClient, trace);
            var namedRegistry = new ClawCode.Agents.Factory.NamedAgentRegistry(namedAgents);
            var orchestrator = new MafOrchestrator(namedAgents, trace);
            allTools.Add(OrchestrateTool.Create(
                orchestrator,
                trace,
                defaultTimeout: appConfig.Workflow.DefaultTimeout));

            // Phase 2:Team 工具(SendMessage / Broadcast / ReadInbox / AwaitReply)——
            //   进程内 peer-to-peer 通信。复用 namedRegistry(与 Workflow 共享命名 agent 字典)。
            //   sendToAgent 委托:按名字取命名 agent → RunAsync 跑消息 → 抽最后一条 Assistant 文本。
            //   BackgroundAgentsProvider 不适用(见 project_clawcode_maf_discoveries 第 3 条),
            //   纯 Channel<TeamMessage> 自实现(InProcessTeamBus)。
            var teamInbox = new ChannelTeamInbox();
            var teamBus = new InProcessTeamBus(
                selfAgentName: "Main",
                sendToAgent: async (toName, body, teamCt) =>
                {
                    var agent = (Microsoft.Agents.AI.AIAgent)namedRegistry.GetRequired(toName);
                    var response = await agent.RunAsync(body, session: null, options: null, cancellationToken: teamCt).ConfigureAwait(false);
                    return ExtractAgentText(response);
                },
                inbox: teamInbox,
                knownAgentNames: namedRegistry.Names,
                defaultTimeout: appConfig.Team.DefaultReplyTimeout);
            allTools.Add(SendMessageTool.Create(teamBus, trace));
            allTools.Add(BroadcastTool.Create(teamBus, trace));
            allTools.Add(ReadInboxTool.Create(teamBus, trace));
            allTools.Add(AwaitReplyTool.Create(teamBus, trace, defaultReplyTimeout: appConfig.Team.DefaultReplyTimeout));

            // Phase 4:TodoWrite
            allTools.Add(TodoWriteTool.Create(todoStore));

            // Phase 26:EnterPlanMode / ExitPlanMode
            var planFileStore = new PlanFileStore(Path.Combine(configDir, "plans"));
            allTools.Add(EnterPlanModeTool.Create(planModeState, trace));
            allTools.Add(ExitPlanModeTool.Create(planModeState, options.PlanApprovalCallback, trace, planFileStore));

            // ============== 6.5 加载 MCP 工具(启动期一次性) ==============
            // (从原 Program.cs:233-251 抽出)
            McpSession mcpSession;
            try
            {
                var mcpServerList = appConfig.McpServers.Select(kv => kv.Value with { Name = kv.Key }).ToList();
                var builtinNames = allTools.Select(t => t.Name).ToList();
                mcpSession = await McpToolsExtensions.LoadMcpServersAsync(mcpServerList, builtinNames, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[MCP] 加载阶段异常,降级到无 MCP 工具: {ex.Message}");
                mcpSession = McpSession.Empty;
            }

            allTools.AddRange(mcpSession.Tools);

            // ============== 6.6 加载 Skills ==============
            // (从原 Program.cs:256-273 抽出)
            var skillScanner = new SkillScanner(workspaceRoot, userProfile);
            var skills = appConfig.Skills.Enabled
                ? skillScanner.ScanAll()
                : Array.Empty<SkillDescriptor>();
            var skillToolRegistry = new SkillToolRegistry(allTools);
            var skillRuntime = new SkillRuntime(skillToolRegistry);

            if (skills.Count > 0)
            {
                allTools.Add(AIFunctionFactory.Create(
                    new LoadSkillTool(skills, skillRuntime).LoadSkill));
            }

            var skillCatalog = skillRuntime.BuildCatalog(skills);

            // ============== 6.6.5 长期记忆索引 + ReadMemory 工具 ==============
            // (从原 Program.cs:280-281 抽出)
            var memoryStore = new FileSystemMemoryStore(Path.Combine(configDir, "memory"));
            allTools.Add(AIFunctionFactory.Create(new ReadMemoryTool(memoryStore).ReadMemoryAsync));

            // ============== 6.7 身份 + 工作区上下文 ==============
            // (从原 Program.cs:287-291 抽出)
            var identity = new AgentIdentity();
            var workspaceContext = new WorkspaceContext
            {
                ProjectName = Path.GetFileName(workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            };

            // Phase 20:Summarization 字符串 -> 枚举
            // (从原 Program.cs:295 抽出;ParseSummarization helper 在下面)
            var summarization = ParseSummarization(appConfig.Summarization);
            var maxTokenCompact = appConfig.MaxToken_Compact;

            // ============== 7. AgentConfig + SessionStore + CheckpointStore ==============
            // (从原 Program.cs:305-342 抽出)
            var config = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "ClawCode",
                SystemInstruction = AgentSystemPrompt.Default,
                Identity = identity,
                Workspace = workspaceContext,
                WorkspaceRoot = workspaceRoot,
                SkillCatalog = skills.Count > 0 ? skillCatalog : string.Empty,
                Tools = allTools
            };

            // SessionStore 目录:配置空则用默认 ~/.clawcode/sessions
            var sessionDir = string.IsNullOrWhiteSpace(appConfig.Session.Directory)
                ? Path.Combine(configDir, "sessions")
                : appConfig.Session.Directory;
            var sessionStore = new SessionStore(sessionDir, appConfig.Session.MaxSaved);

            var checkpointStore = new DecisionLogStore(Path.Combine(configDir, "checkpoints"));

            // WelcomeInfo 填充(给宿主渲染欢迎屏用)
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

            return new BuiltHost(
                Factory: factory,
                Config: config,
                Trace: trace,
                MemoryStore: memoryStore,
                SessionStore: sessionStore,
                CheckpointStore: checkpointStore,
                McpSession: mcpSession,
                WebHttp: webHttp,
                Summarization: summarization,
                MaxTokenCompact: maxTokenCompact,
                Welcome: welcome,
                ToolsConfig: appConfig.Tools,
                WorkspaceAccess: workspaceAccess,
                SubagentTaskRegistry: subagentTaskRegistry,
                SchedulingRegistry: schedulingRegistry
            );
        }

        // Phase 20:把 AppConfig.Summarization 字符串("off"/"truncate"/"llm")转成 AgentFactory.SummarizationMode
        //   解析失败(空 / 拼错 / 大小写错)-> 降级到 Truncate(最稳,无 LLM 开销)
        //   不抛:配置错不能阻止 agent 启动
        // (从原 Program.cs:375-385 抽出)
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

        // 仅扫根目录直下(非递归)——启用判断要快,深扫大仓不划算
        //   决策:用户要求"根目录下存在 .ipynb"→ TopDirectoryOnly(非递归)
        //   workspaceRoot 不存在 / 无权限 → 静默返 false(让 NotebookEdit 不注册,不影响其它工具)
        private static bool WorkspaceHasIpynb(string workspaceRoot)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
                {
                    return false;
                }
                return Directory.EnumerateFiles(workspaceRoot, "*.ipynb", SearchOption.TopDirectoryOnly).Any();
            }
            catch
            {
                return false;
            }
        }

        // Phase 1.3:从 appsettings.json 的 Workflow:Agents[] 造命名 agent 字典。
        //   每条 NamedWorkflowAgent 展开成一个 ChatClientAgent(走同一 AgentFactory.Create 路径,
        //   复用 SystemPromptBuilder + pipeline + 工具集,plan §1.5 "只复用不重写")。
        //   Tools 字段 = 工具白名单(从 allTools 按名字挑),null = 用全部 allTools,空数组 = 显式不给任何工具。
        //   Model 字段:Phase 1.3 阶段所有命名 agent 共用全局 IChatClient(每个 agent 单独造 IChatClient
        //   留 Phase 1.4+ / Phase 3 真有多模型路由需求时再做);非空 Model 字段当前阶段忽略(只 log 一次提示)。
        private static IReadOnlyDictionary<string, Microsoft.Agents.AI.AIAgent> BuildNamedAgentsFromConfig(
            AgentFactory factory,
            AppConfig appConfig,
            IReadOnlyList<AIFunction> allTools,
            IChatClient sharedChatClient,
            IFrameworkTrace trace)
        {
            var result = new Dictionary<string, Microsoft.Agents.AI.AIAgent>(StringComparer.Ordinal);
            var configured = appConfig.Workflow?.Agents;
            if (configured is null || configured.Count == 0)
            {
                return result;
            }

            var toolsByName = allTools.ToDictionary(t => t.Name, StringComparer.Ordinal);
            foreach (var named in configured)
            {
                if (string.IsNullOrWhiteSpace(named.Name))
                {
                    continue;
                }
                if (result.ContainsKey(named.Name))
                {
                    continue;
                }

                // 工具白名单解析
                IReadOnlyList<AIFunction> agentTools;
                if (named.Tools is null)
                {
                    // null = 继承默认工具集(主 agent 那套)
                    agentTools = allTools;
                }
                else if (named.Tools.Count == 0)
                {
                    agentTools = Array.Empty<AIFunction>();
                }
                else
                {
                    var picked = new List<AIFunction>(named.Tools.Count);
                    foreach (var toolName in named.Tools)
                    {
                        if (toolsByName.TryGetValue(toolName, out var tool))
                        {
                            picked.Add(tool);
                        }
                        // 找不到的工具名静默跳过(装配期常见:配了 MCP 工具但还没加载,
                        //   named agent 后续使用报错而非启动挂掉)
                    }
                    agentTools = picked;
                }

                var config = new AgentConfig
                {
                    Name = named.Name,
                    // systemPrompt:空 = 走 AgentSystemPrompt.Default;非空 = 用 named agent 自己的提示
                    SystemInstruction = string.IsNullOrWhiteSpace(named.SystemPrompt)
                        ? AgentSystemPrompt.Default
                        : named.SystemPrompt,
                    Tools = agentTools,
                    Workspace = new WorkspaceContext
                    {
                        ProjectName = Path.GetFileName(
                            (appConfig.Workspace.Root ?? string.Empty).TrimEnd(
                                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    }
                };

                IClawAgent clawAgent = factory.Create(config);
                if (clawAgent is not ClawCode.Agents.ClawCode concrete)
                {
                    continue;
                }
                // 用公开的 InnerAgent 属性拿到 MAF AIAgent —— MafOrchestrator / LoopAgent 都需要
                var aiAgent = concrete.InnerAgent;
                if (!string.IsNullOrWhiteSpace(named.Model))
                {
                    // 1.3 阶段所有 agent 共用全局 chatClient,Model 字段留待 1.4+ 真有多模型路由时实现。
                    // 装配期静默:不打 log(避免 chatClient 切换时和 LLM 路由串扰)。
                }
                result[named.Name] = aiAgent;
            }
            return result;
        }

        /// <summary>
        /// 从 <see cref="Microsoft.Agents.AI.AgentResponse"/> 抽取最后一条 Assistant 消息的纯文本。
        /// InProcessTeamBus 的 sendToAgent 委托用它把 worker agent 回复转成 <see cref="TeamMessage.Body"/>。
        /// </summary>
        private static string ExtractAgentText(Microsoft.Agents.AI.AgentResponse response)
        {
            var lastAssistant = response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant);
            if (lastAssistant is null) return string.Empty;
            var sb = new System.Text.StringBuilder();
            foreach (var c in lastAssistant.Contents ?? Enumerable.Empty<AIContent>())
            {
                if (c is TextContent t && !string.IsNullOrEmpty(t.Text))
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(t.Text);
                }
            }
            return sb.ToString();
        }
    }
}