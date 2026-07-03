using ClawCode.Agents;
using ClawCode.Agents.Extensions;
using ClawCode.Agents.Skills;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.TUI.Approval;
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
            ICommandPermissionPolicy shellPolicy = new ConfigurablePermissionPolicy(
                allowRules: appConfig.Tools.Allow,
                denyRules: appConfig.Tools.Deny);
            IProcessRunner processRunner = new SystemProcessRunner();

            // ============== 5. 造 AgentFactory ==============
            var factory = new AgentFactory(chatClient, trace, approvalCallback);

            // ============== 6. 造 AgentConfig(含 tools) ==============
            // workspaceRoot 优先用配置文件的,空则用当前目录
            var workspaceRoot = string.IsNullOrWhiteSpace(appConfig.Workspace.Root)
                ? Environment.CurrentDirectory
                : appConfig.Workspace.Root;

            // strictMode 直接读配置,不再硬编码 false
            //   true → 工具碰到越界路径直接抛 UnauthorizedAccessException(无人工审批)
            //   false → 工具碰到越界路径走 IFrameworkApprovalCallback 让用户确认
            var fileTools = DefaultTools.CreateFileToolSet(
                workspaceRoot: workspaceRoot, approval: approvalCallback, strictMode: appConfig.Workspace.StrictMode);
            var shellTools = DefaultTools.CreateShellToolSet(
                workspaceRoot: workspaceRoot, approval: approvalCallback, strictMode: appConfig.Workspace.StrictMode,
                permissions: shellPolicy, runner: processRunner);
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
                runner: processRunner).RunScriptAsync));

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

            // ============== 6.4 TUI 专属交互工具 ==============
            // AskUserQuestion:让 LLM 在拿不准时把决策权交回用户(歧义澄清 / 方案选择)
            // PushNotification:长任务完成时弹桌面通知把用户拉回终端
            // 故意不跟 file/shell 混在 CreateFileToolSet/CreateShellToolSet 里 —— 它们依赖 console,
            //   跟内建工具的 workspace/approval 维度不同,放独立两行注册更清晰
            // 这两行要在 MCP 加载之前(allTools 已经包含它们 → builtinNames 种子才会带进去)
            allTools.Add(AIFunctionFactory.Create(new ClawCode.TUI.Tools.AskUserQuestionTool().AskUserQuestionAsync));
            allTools.Add(AIFunctionFactory.Create(new ClawCode.TUI.Tools.PushNotificationTool().PushNotificationAsync));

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
            // 工作区信息:动态拼到系统提示词里,LLM 立刻知道绝对路径和 OS,不用先 pwd 摸索
            //   跟 AgentSystemPrompt.Default 用 const 不同 —— 这段含运行时变量,只能在这里拼
            //   LLM 拿到绝对路径后,自然倾向直接用 ./ 相对路径,不会再尝试 `cd ~` 跳到 WSL 家目录
            var workspaceInfo =
                $"\n\n当前环境:\n" +
                $"- 操作系统: {Environment.OSVersion.VersionString}\n" +
                $"- 工作区根目录(workspaceRoot): {workspaceRoot}\n" +
                $"- 所有文件工具的相对路径都以这个目录为基准;绝对路径也优先用这个目录下的\n" +
                $"- 除非用户有明确要求，否则优先再根目录或者用户指定的安全目录下操作文件";
            var systemInstruction = AgentSystemPrompt.Default + workspaceInfo
                + (skills.Count > 0 ? "\n\n" + skillCatalog : string.Empty);

            var config = new AgentConfig
            {
                Id = AgentId.New(),                                  // 留空也能跑,这里显式生成
                Name = "ClawCode",                                  // 跟 ClawAgent 默认 "ClawAgent" 对齐成项目名
                SystemInstruction = systemInstruction,       // 固化在代码里,Phase 9 之后会从 appsettings 读
                Tools = allTools
            };

            // ============== 7. 造 ChatLoop + display ==============
            // SessionStore:目录空则默认 ~/.clawcode/sessions
            var sessionDir = string.IsNullOrWhiteSpace(appConfig.Session.Directory)
                ? Path.Combine(configDir, "sessions")
                : appConfig.Session.Directory;
            var sessionStore = new Persistence.SessionStore(sessionDir, appConfig.Session.MaxSaved);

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
            var chatLoop = new ChatLoop(factory, display, tracePanel, trace, config, appConfig.Tools, sessionStore, welcome);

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
                await mcpSession.DisposeAsync().ConfigureAwait(false);
                webHttp.Dispose();
            }
            return 0;
        }
    }
}
