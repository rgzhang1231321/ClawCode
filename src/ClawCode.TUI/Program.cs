using ClawCode.Agents;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Host;
using ClawCode.TUI.Approval;
using ClawCode.TUI.Rendering;
using Microsoft.Extensions.AI;
using Spectre.Console;
using System;
using System.Collections.Generic;
using System.Threading;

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

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var configDir = Path.Combine(userProfile, ".clawcode");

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
            var tracePanel = new TracePanel();
            var display = new ChatDisplay();
            var chatLoop = new ChatLoop(
                host.Factory, display, tracePanel, host.Trace, host.Config,
                host.ToolsConfig, host.SessionStore, host.Welcome,
                host.MemoryStore, host.CheckpointStore,
                host.Summarization, host.MaxTokenCompact);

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
    }
}