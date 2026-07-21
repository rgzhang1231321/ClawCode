using ClawCode.Agents;
using ClawCode.Agents.Scheduling;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Host;
using ClawCode.Host.Ipc;
using ClawCode.TUI.Approval;
using ClawCode.TUI.Rendering;
using ClawCode.TUI.Scheduling;
using Microsoft.Extensions.AI;
using Spectre.Console;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.TUI
{
    /// <remarks>
    /// ClawCode.TUI 入口 -- TUI 专属装配 + 运行。
    ///
    /// Phase 2 之前:整个装配链(配置 / IChatClient / trace / approval / factory / AgentConfig /
    ///   Tools / MCP / Skills / Memory / SessionStore / WelcomeInfo)都塞在 Main 里,~330 行。
    /// Phase 2 之后:装配链抽到 <see cref="ClawCode.Host.AgentHost.BuildAsync"/>,
    ///   TUI 只保留"必须依赖 Spectre / 控制台"的组件:
    ///     - FrameworkTrace 实例(共享给 TuiApprovalCallback + TracePanel)
    ///     - WorkspaceAccessSession(共享给 TuiApprovalCallback + BuiltHost)
    ///     - TuiApprovalCallback + TuiPlanApprovalCallback
    ///     - AskUserQuestion / PushNotification 工具(作为 ExtraTools 传给 Host)
    ///     - TracePanel + ChatDisplay + ChatLoop(Spectre 渲染 + REPL)
    ///     - Ctrl+C -> CancellationTokenSource(终端独有)
    ///   其余都在 Host 里,TUI 跟未来 IPC 共用同一份装配代码。
    /// </remarks>
    public class Program
    {
        private static async Task<int> Main(string[] args)
        {
            // ============== -1. IPC 模式分支(Phase 3)==============
            // 检测 --ipc stdio 或 --ipc=stdio -- 走完全独立的 IPC 装配路径,不依赖 Spectre / 控制台
            //   必须在其他配置/装配之前分流,避免不小心去读 stdin 触发阻塞
            //   IPC 模式所有诊断日志走 stderr;stdout 严格只走 NDJSON
            //   (注意:IPC 模式不修改 Console.InputEncoding -- 改 stdio 编码会跟 piped binary 不兼容)
            if (IsIpcMode(args))
            {
                return await RunIpcModeAsync().ConfigureAwait(false);
            }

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

            var (userProfile, configDir) = ResolveConfigPaths();

            // ============== 1. TUI 专属装配(都依赖 console / Spectre)==============
            // trace + workspaceAccess + approvalCallback:三者必须共享同一份
            //   trace 给 TuiApprovalCallback(审批前后 publish 事件)+ TracePanel(订阅渲染)用
            //   workspaceAccess 给 TuiApprovalCallback(进程内 grant 缓存)+ BuiltHost(透传给宿主侧)用
            //   approvalCallback / planApprovalCallback 由 Host 装配时透传给工具集
            IFrameworkTrace trace = new FrameworkTrace();
            var workspaceAccess = new WorkspaceAccessSession();
            IFrameworkApprovalCallback approvalCallback = new TuiApprovalCallback(workspaceAccess, trace);
            var planApprovalCallback = new TuiPlanApprovalCallback(trace);

            // TUI 专属交互工具:依赖 console / Spectre,不能放进 Host 默认工具集
            //   AskUserQuestion:让 LLM 在拿不准时把决策权交回用户(歧义澄清 / 方案选择)
            //   PushNotification:长任务完成时弹桌面通知把用户拉回终端
            var extraTools = new List<AIFunction>
            {
                AIFunctionFactory.Create(new ClawCode.TUI.Tools.AskUserQuestionTool().AskUserQuestionAsync),
                AIFunctionFactory.Create(new ClawCode.TUI.Tools.PushNotificationTool().PushNotificationAsync),
            };

            // ============== 2. 调 AgentHost.BuildAsync 装配 ==============
            // 装配逻辑全在 Host:配置 / IChatClient / 工厂 / AgentConfig / Tools / MCP / Skills /
            //   Memory / SessionStore / CheckpointStore / WelcomeInfo -- TUI 零感知
            BuiltHost host;
            try
            {
                host = await AgentHost.BuildAsync(
                    new AgentHostOptions(
                        ConfigDir: configDir,
                        Trace: trace,
                        ApprovalCallback: approvalCallback,
                        PlanApprovalCallback: planApprovalCallback,
                        WorkspaceAccess: workspaceAccess,
                        ExtraTools: extraTools,
                        UserProfile: userProfile),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                // ApiKey 未配置等"启动期错误":Host 抛 InvalidOperationException,TUI 输出友好提示 + return 1
                //   跟原 Program.cs:54-60 的行为一致(Console.Error.WriteLine + return 1)
                Console.Error.WriteLine("[错误] " + ex.Message);
                return 1;
            }

            // ============== 3. TUI 专属运行期装配(TracePanel + ChatDisplay + ChatLoop)==============
            // TracePanel 默认 Enabled=false -- 流式期间不打印,跟 LLM 输出不交错
            // Phase 6:chatLoop 装配完后立刻 SetInjector -- 让 SchedulingRegistry 的 cron/wakeup fire
            //   走 TuiAgentInjector -> ChatLoop._externalPrompts -> 横幅渲染。
            //   BuildAsync 内部 Start SchedulingRegistry 时还没 chatLoop,先用 NullAgentInjector 起跑,
            //   这里两阶段补齐(竞态窗口:~10ms,首次 tick 还没到 -> 不会丢 fire)。
            var tracePanel = new TracePanel();
            var display = new ChatDisplay();
            var chatLoop = new ChatLoop(
                host.Factory, display, tracePanel, host.Trace, host.Config,
                host.ToolsConfig, host.SessionStore, host.Welcome,
                host.MemoryStore, host.CheckpointStore,
                host.Summarization, host.MaxTokenCompact);
            // Phase 6:把 SchedulingRegistry 的 fire 桥接到 ChatLoop 输入队列
            //   SchedulingConfig.Enabled=false 时 host.SchedulingRegistry 是 null,?. 短路安全
            host.SchedulingRegistry?.SetInjector(new TuiAgentInjector(chatLoop));

            // ============== 4. Ctrl+C 用 CancellationToken 转发 ==============
            // 不用 exitRequested 标志位的原因:ct 能透传到 SendAsync,LLM 流能立即中断
            //   标志位做不到 -- 只能等 while 下一轮检查时才生效,流期间会卡住
            var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;     // 阻止 .NET 默认强杀进程
                cts.Cancel();         // 通知 ChatLoop while 退出 + LLM 流取消
                AnsiConsole.MarkupLine("[grey]\n(收到 Ctrl+C,准备退出)[/]");
            };

            // ============== 5. 跑 + 兜底 dispose ==============
            // 顺序:chatLoop.DisposeAsync(关 agent + trace pump)-> host.DisposeAsync(关 MCP + HTTP + registry)
            //   跟原 Program.cs:361-368 的清理顺序保持一致,防 zombie MCP 子进程 / socket 泄漏
            try
            {
                await chatLoop.RunAsync(cts.Token).ConfigureAwait(false);
            }
            finally
            {
                await chatLoop.DisposeAsync().ConfigureAwait(false);
                await host.DisposeAsync().ConfigureAwait(false);
            }
            return 0;
        }

        // ============================================================
        // Phase 3:IPC 模式分支(--ipc stdio)
        // ============================================================

        /// <summary>
        /// 检测 args 是否带 --ipc(或 --ipc=stdio):true = 走 IPC 模式,false = 走 TUI 模式。
        /// </summary>
        private static bool IsIpcMode(string[] args)
        {
            if (args is null || args.Length == 0) return false;
            foreach (var a in args)
            {
                if (string.IsNullOrEmpty(a)) continue;
                // --ipc 或 --ipc stdio 或 --ipc=stdio 都触发 IPC 模式
                if (a == "--ipc" || a == "--ipc=stdio" || a == "--ipc=stdio")
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Phase 3:IPC 模式入口 -- 完全独立于 TUI 装配路径,不依赖 Spectre / Console(除了 stderr 诊断)。
        /// 严格按 docs/ipc-protocol.md §8.1 启动流程:
        ///   1. 装配 BuiltHost(走 AgentHost.BuildAsync,跟 TUI 共用)
        ///   2. 构造 IPC 专属组件(IpcProtocolReader / Writer / SourceCache / PendingResponsePool / IpcChatRenderer / IpcApprovalCallback)
        ///   3. 装配 IpcLoop,跑主循环(stdin 读 -> 路由 -> stdout NDJSON)
        ///   4. 兜底 dispose:顺序跟 TUI 一致(ipcLoop -> host)
        /// </summary>
        private static async Task<int> RunIpcModeAsync()
        {
            var (userProfile, configDir) = ResolveConfigPaths();

            // IPC 专属装配:trace + workspaceAccess + approvalCallback(IpcApprovalCallback)
            //   跟 TUI 共用 BuiltHost,但 approvalCallback / planApprovalCallback 是 IPC 自己的
            //   不传 AskUserQuestion / PushNotification(它们依赖 console,IPC 模式不能用)
            IFrameworkTrace trace = new FrameworkTrace();
            var workspaceAccess = new WorkspaceAccessSession();

            // IPC 专属的 writer / reader / pool / source cache(都通过这些实例串联审批流)
            var writer = new IpcProtocolWriter();
            var reader = new IpcProtocolReader();
            var sourceCache = new SourceCache();
            var approvalPool = new PendingResponsePool<Microsoft.Extensions.AI.AIContent>();
            var commandApprovalPool = new PendingResponsePool<bool>();

            // IPC 专属 renderer + approval callback(走 NDJSON 双向)
            var renderer = new IpcChatRenderer(writer, sourceCache, approvalPool);
            var approvalCallback = new IpcApprovalCallback(
                workspaceAccess, trace, writer, commandApprovalPool);
            var planApprovalCallback = new IpcPlanApprovalCallback(trace);

            BuiltHost host;
            try
            {
                host = await AgentHost.BuildAsync(
                    new AgentHostOptions(
                        ConfigDir: configDir,
                        Trace: trace,
                        ApprovalCallback: approvalCallback,
                        PlanApprovalCallback: planApprovalCallback,
                        WorkspaceAccess: workspaceAccess,
                        ExtraTools: null,           // IPC 不传 TUI 专属工具
                        UserProfile: userProfile),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                // ApiKey 未配置等启动期错误:走 stderr(不能走 stdout,会破坏 NDJSON 协议)
                Console.Error.WriteLine("[fatal] " + ex.Message);
                return 1;
            }

            var ipcLoop = new IpcLoop(
                host, reader, writer, sourceCache,
                approvalPool, commandApprovalPool, renderer);

            // Phase 6:把 SchedulingRegistry 的 fire 桥接到 IPC stdout
            //   IpcAgentInjector 拿到 writer -> 写 WakeupEventMessage 顶层事件
            //   SchedulingConfig.Enabled=false 时 host.SchedulingRegistry 是 null,?. 短路安全
            host.SchedulingRegistry?.SetInjector(new IpcAgentInjector(writer));

            // Ctrl+C 转 cts(跟 TUI 一致),让 IpcLoop 能优雅退出
            //   注意:IPC 模式不写 AnsiConsole.MarkupLine -- stdout 严禁人类日志
            var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            try
            {
                await ipcLoop.RunAsync(cts.Token).ConfigureAwait(false);
            }
            finally
            {
                await ipcLoop.DisposeAsync().ConfigureAwait(false);
                await host.DisposeAsync().ConfigureAwait(false);
            }
            return 0;
        }

        // ============================================================
        // 配置目录解析(共享 helper)
        // ============================================================

        /// <summary>
        /// 解析配置目录,优先级:
        ///   1) <c>CLAWCODE_CONFIG_DIR</c> 环境变量(非空时直接用,生产 + 测试都靠它隔离)
        ///   2) 否则 <c>%UserProfile%/.clawcode</c> / <c>$HOME/.clawcode</c>(原行为)
        /// 同时返回解析后的 userProfile:被 env 覆盖时仍以 system <see cref="Environment.SpecialFolder.UserProfile"/>
        /// 为准(<c>userProfile</c> 给 SkillScanner 定位 ~/.clawcode/skills / ~/.agents/skills 用);
        /// 测试场景下也通常希望 skill 扫描沿用系统路径,不属于"配置重定向"语义。
        ///
        /// 为什么需要这个 helper:Windows 下 <c>USERPROFILE</c> env 写入子进程不可靠
        /// (.NET 一旦 cache 了 user profile 目录就不重读),而 <see cref="ConfigurationBootstrapper.Load"/>
        /// 完全靠传入的 <c>configDir</c> 决定 appsettings.json 路径。TUI + IPC 入口都要走同一个解析,
        /// 测试只需要设一次 env var。
        /// </summary>
        internal static (string UserProfile, string ConfigDir) ResolveConfigPaths()
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var configDir = Environment.GetEnvironmentVariable("CLAWCODE_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(configDir))
            {
                configDir = Path.Combine(userProfile, ".clawcode");
            }
            return (userProfile, configDir);
        }
    }
}
