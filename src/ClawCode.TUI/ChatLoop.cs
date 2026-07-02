using ClawCode.Agents;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.TUI.Approval;
using ClawCode.TUI.Configuration;
using ClawCode.TUI.Persistence;
using ClawCode.TUI.Rendering;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using Spectre.Console;
using System;
using System.ClientModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace ClawCode.TUI
{
    /// <remarks>
    /// 主 REPL 循环 + 命令分发 + trace pump 的持有者。
    /// Program.cs 只负责装配,运行期所有状态在这里。
    /// IAsyncDisposable:agent + trace pump 都在 DisposeAsync 里清理,Program 的 finally 只调它一次。
    /// </remarks>
    public sealed class ChatLoop : IAsyncDisposable
    {

        // ---- 构造注入的依赖(运行期不变) ----
        private readonly IAgentFactory _factory;
        private readonly ChatDisplay _display;
        private readonly TracePanel _tracePanel;
        private readonly IFrameworkTrace _trace;
        private readonly AgentConfig _config;
        private readonly ToolsConfig _toolsConfig;   // /tools 展示相关(MaxListRows / ShowDescriptionInList)
        private readonly SessionStore _sessionStore; // 会话持久化(/save /sessions /resume)
        private readonly WelcomeInfo _welcome;        // 启动欢迎屏要展示的上下文(Program 装配期填好)

        // ---- 运行期状态(InitializeAgent / DisposeAsync 管理) ----
        private IClawAgent? _agent;                 // 延迟创建,InitializeAgent 里赋值
        private bool _running;                       // /exit 标志位;Ctrl+C 走 ct,不靠它
        private CancellationTokenSource? _traceCts; // trace pump 自己的 cts(跟主循环解耦:主循环退时由 DisposeAsync 一并 cancel)
        private Task? _tracePumpTask;               // 后台订阅任务,DisposeAsync 里 await
        private bool _disposed;                     // 防 DisposeAsync 被重复调用
        // 当前会话文件 id:启动时 = SessionId.New(),/resume 后 = 加载的 id,保证后续 auto-save 覆盖同文件
        private string _currentSessionId = "";
        // 当前会话名(/save <name> 设置,/resume 恢复原名),auto-save 时写入信封
        private string _currentSessionName = "";

        public ChatLoop(IAgentFactory factory, ChatDisplay display, TracePanel tracePanel, IFrameworkTrace trace, AgentConfig config, ToolsConfig toolsConfig, SessionStore sessionStore, WelcomeInfo welcome)
        {
            _factory = factory;
            _display = display;
            _tracePanel = tracePanel;
            _trace = trace;
            _config = config;
            _toolsConfig = toolsConfig;
            _sessionStore = sessionStore;
            _welcome = welcome;
        }
        public async Task RunAsync(CancellationToken ct = default)
        {
            _running = true;
            // 启动欢迎屏 —— 对标 Claude Code CLI,进 REPL 前先给用户一个上下文全景
            _display.RenderWelcome(_welcome);
            // 启动时分配一个新 session id:auto-save 落盘的文件名;若 /resume 则会被覆盖
            _currentSessionId = SessionId.New().Value;
            InitializeAgent();

            // 双退出条件:用户 /exit(走 _running) | Ctrl+C(走 ct)
            // while 条件用 && 短路:任一为 false 就退出
            while (_running && !ct.IsCancellationRequested)
            {
                try
                {
                    var input = (await _display.PromptUserInput(ct).ConfigureAwait(false)).Trim();
                    if (string.IsNullOrWhiteSpace(input))
                    {
                        continue;
                    }

                    if (input.StartsWith("/"))
                    {
                        // 命令分发
                        await HandleCommandAsync(input, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // 普通输入 → 交给 agent 处理
                        await HandleMessageAsync(input, ct).ConfigureAwait(false);
                        // 每轮用户消息后自动持久化:防止 Ctrl+C 突然退出丢上下文
                        //   失败不抛(Save 内部已吞),最多打一句提示
                        await TryAutoSaveAsync(ct).ConfigureAwait(false);
                    }

                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Ctrl+C 触发的取消 —— 静默退出 while,不让"未处理取消"冒泡
                    break;
                }
                catch (Exception ex)
                {
                    // 完整异常信息:类型 + message + stack trace + inner exception 链
                    //   生产 bug 不打印 stack trace 等于瞎修 —— ex.Message 永远是"Input string was not in a correct format"
                    //   这种万能错误,没 stack trace 根本不知道哪一行抛的
                    _display.RenderError($"未处理异常: {ex}");
                }
            }
            // 退出前最后一把保存:跟 /exit 走同一条路径
            await TryAutoSaveAsync(CancellationToken.None).ConfigureAwait(false);
            // 正常退出路径打印告别;Ctrl+C 那条路径也会走这里(break 后到这)
            _display.RenderGoodbye();
        }

        private async Task HandleMessageAsync(string input, CancellationToken ct)
        {
            if (_agent is null) throw new InvalidOperationException("Agent 未初始化");
            await _display.RenderStreamingAsync(_agent.SendAsync(input, ct)).ConfigureAwait(false);
        }

        private async Task HandleCommandAsync(string input, CancellationToken ct)
        {
            var spaceIdx = input.IndexOf(' ');
            var cmd = (spaceIdx < 0 ? input : input[..spaceIdx]).ToLowerInvariant();
            // 取 cmd 后面的剩余部分(原大小写)作为参数:工具名区分大小写,filter 大小写不敏感由 display 内部处理
            var cmdArg = spaceIdx < 0 ? "" : input[(spaceIdx + 1)..].Trim();
            switch (cmd)
            {
                case "/tools":
                    _display.RenderTools(_config.Tools, cmdArg, _toolsConfig.MaxListRows, _toolsConfig.ShowDescriptionInList);
                    break;
                case "/tool":
                    // /tool <name>:查不到时小写匹配(容错,毕竟用户记忆里是按 tab 提示的小写)
                    if (string.IsNullOrWhiteSpace(cmdArg))
                    {
                        lock (ConsoleGate.Sync)
                            AnsiConsole.MarkupLine("[grey]用法: /tool <工具名>[/]");
                        break;
                    }
                    {
                        AIFunction? hit = null;
                        foreach (var t in _config.Tools)
                        {
                            if (t.Name.Equals(cmdArg, StringComparison.Ordinal))
                            {
                                hit = t;
                                break;
                            }
                        }
                        // 严格匹配失败 → 退化到大小写不敏感
                        if (hit is null)
                            foreach (var t in _config.Tools)
                                if (t.Name.Equals(cmdArg, StringComparison.OrdinalIgnoreCase))
                                {
                                    hit = t;
                                    break;
                                }
                        if (hit is null)
                        {
                            lock (ConsoleGate.Sync)
                                AnsiConsole.MarkupLine("[grey]未找到工具 \"{0}\"(用 /tools 列出所有)[/]", Markup.Escape(cmdArg));
                        }
                        else
                        {
                            _display.RenderToolDetail(hit);
                        }
                    }
                    break;
                case "/clear":
                    // 清屏 + 简单回显一行
                    lock (ConsoleGate.Sync)
                        AnsiConsole.Clear();
                    _display.RenderSystemInfo("屏幕已清空");  // RenderSystemInfo 我下面补
                    break;
                case "/new":
                    // 释放当前 agent + 重建,新会话从干净上下文开始
                    // 跟 /reset 的区别:reset 只清 LLM 会话(session 复用模式),new 是整个 agent 重建
                    //   ClawAgent 走 new,我们 /reset 跟 /new 等价都能用,这里实现 new 即可
                    await RestartAgentAsync(ct).ConfigureAwait(false);
                    // 新会话 = 新文件 id + 清空名字,auto-save 不再覆盖上一个会话
                    _currentSessionId = SessionId.New().Value;
                    _currentSessionName = "";
                    _display.RenderSystemInfo("[grey][[已开新会话]][/]");   // 系统提示灰色,跟 trace 行风格统一
                    break;
                case "/exit":
                case "/quit":
                    // 不打印告别 —— RunAsync 退出循环后统一 RenderGoodbye()
                    _running = false;
                    break;

                case "/reason":
                    // 展开上一轮思考内容(默认在 Live 区是隐藏的)
                    _display.RenderLastReasoning();
                    break;

                case "/trace":
                    // 子参数:/trace on | /trace off | /trace(无参) | /trace snapshot
                    var traceArg = spaceIdx < 0 ? "" : input[(spaceIdx + 1)..].Trim().ToLowerInvariant();
                    HandleTraceCommand(traceArg);
                    break;

                case "/save":
                    // /save [name] —— 把当前会话以指定 name(或 SessionId 默认名)持久化
                    //   立即写盘(不等退出):用户主动存的"我想要这个"
                    await SaveCurrentSessionAsync(cmdArg, ct).ConfigureAwait(false);
                    break;

                case "/sessions":
                    // 列出所有已存会话(按 UpdatedAt 倒序,最新的在前)
                    await ListSessionsAsync(ct).ConfigureAwait(false);
                    break;

                case "/resume":
                    // /resume <id> —— 从文件恢复会话
                    //   优先按 id 精确匹配,再按 name 大小写不敏感匹配
                    //   无参 → 用法提示(列表用 /sessions)
                    if (string.IsNullOrWhiteSpace(cmdArg))
                    {
                        lock (ConsoleGate.Sync)
                            AnsiConsole.MarkupLine("[grey]用法: /resume <id 或 name>(用 /sessions 列出所有)[/]");
                        break;
                    }
                    await ResumeSessionAsync(cmdArg, ct).ConfigureAwait(false);
                    break;

                case "/help":
                    lock (ConsoleGate.Sync)
                        AnsiConsole.MarkupLine(
                        "[grey]命令:\n" +
                        "  /new      释放当前 agent 并重建(干净上下文)\n" +
                        "  /reset    同 /new(向后兼容)\n" +
                        "  /clear    清屏\n" +
                        "  /tools    列出已注册工具(/tools <关键字> 过滤)\n" +
                        "  /tool     查看单个工具详情(/tool <名字>)\n" +
                        "  /save     手动保存当前会话(/save <名字>)\n" +
                        "  /sessions 列出所有已保存的会话\n" +
                        "  /resume   恢复一个会话(/resume <id 或名字>)\n" +
                        "  /trace    on/off/snapshot 控制 trace 输出\n" +
                        "  /reason   查看上一轮模型的思考内容\n" +
                        "  /exit     退出(同 /quit)\n" +
                        "  /help     显示此帮助[/]");
                    break;

                default:
                    lock (ConsoleGate.Sync)
                        AnsiConsole.MarkupLine($"[grey](未知命令: {Markup.Escape(cmd)},输入 /help 查看支持命令)[/]");
                    break;
            }
        }
        // 释放当前 agent + 重建。_new 命令专用
        private async Task RestartAgentAsync(CancellationToken ct)
        {
            if (_agent is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync().ConfigureAwait(false);
            }
            InitializeAgent();
        }

        // 自动保存:每轮用户消息后 + /exit 退出前都调一次
        //   失败不抛(网络抖动 / 磁盘满):打提示让用户知道,程序继续走
        private async Task TryAutoSaveAsync(CancellationToken ct)
        {
            if (_agent is null || string.IsNullOrEmpty(_currentSessionId)) return;
            try
            {
                var json = await _agent.SerializeSessionAsync(ct).ConfigureAwait(false);
                // SerializeSessionAsync 返回 null = 当前没活跃 session(刚 /new 还没聊过),不保存
                if (json is null) return;
                await _sessionStore.SaveAsync(new SessionFile
                {
                    Id = _currentSessionId,
                    Name = _currentSessionName,
                    AgentId = _agent.Id.Value,
                    Model = _config.Name ?? "",
                    SessionJson = json
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[auto-save 失败: {0}]][/]", Markup.Escape(ex.Message));
            }
        }

        // /save [name] —— 立即写盘,带名字
        //   name 空 → 用默认名字(就是 _currentSessionName 或 SessionId)
        private async Task SaveCurrentSessionAsync(string name, CancellationToken ct)
        {
            if (_agent is null)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[无活跃 agent,无法保存]][/]");
                return;
            }
            var json = await _agent.SerializeSessionAsync(ct).ConfigureAwait(false);
            if (json is null)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[当前会话为空(还没聊过),无可保存内容]][/]");
                return;
            }
            if (!string.IsNullOrWhiteSpace(name)) _currentSessionName = name;
            await _sessionStore.SaveAsync(new SessionFile
            {
                Id = _currentSessionId,
                Name = _currentSessionName,
                AgentId = _agent.Id.Value,
                Model = _config.Name ?? "",
                SessionJson = json
            }, ct).ConfigureAwait(false);
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[grey][[已保存: {0} (id={1})]][/]",
                    Markup.Escape(string.IsNullOrEmpty(_currentSessionName) ? "(未命名)" : _currentSessionName),
                    Markup.Escape(_currentSessionId));
        }

        // /sessions —— 表格列出所有已存会话
        private async Task ListSessionsAsync(CancellationToken ct)
        {
            var items = await _sessionStore.ListAsync(ct).ConfigureAwait(false);
            if (items.Count == 0)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey]暂无已保存会话(用 /save 保存第一个)[/]");
                return;
            }
            var table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .AddColumn(new TableColumn("[grey]Id[/]").Width(20))
                .AddColumn(new TableColumn("[grey]名字[/]").Width(20))
                .AddColumn(new TableColumn("[grey]模型[/]").Width(12))
                .AddColumn(new TableColumn("[grey]更新时间(UTC)[/]").Width(22));
            foreach (var it in items)
            {
                table.AddRow(
                    $"[bold]{Markup.Escape(it.Id)}[/]",
                    Markup.Escape(string.IsNullOrEmpty(it.Name) ? "(未命名)" : it.Name),
                    Markup.Escape(string.IsNullOrEmpty(it.Model) ? "-" : it.Model),
                    Markup.Escape(it.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss")));
            }
            lock (ConsoleGate.Sync)
                AnsiConsole.Write(table);
        }

        // /resume <id-or-name> —— 释放旧 agent → 重建 → RestoreSessionAsync
        //   关键:必须新建 agent 实例后再 Restore,因为 MAF 的 session 是挂在 agent 上的
        //   找不到 / 解析坏 → 提示用户
        private async Task ResumeSessionAsync(string idOrName, CancellationToken ct)
        {
            var items = await _sessionStore.ListAsync(ct).ConfigureAwait(false);
            SessionListItem? hit = null;
            // 优先按 id 精确匹配
            foreach (var it in items)
                if (it.Id.Equals(idOrName, StringComparison.Ordinal))
                {
                    hit = it;
                    break;
                }
            // 退化按 name 大小写不敏感
            if (hit is null)
                foreach (var it in items)
                    if (it.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase))
                    {
                        hit = it;
                        break;
                    }
            if (hit is null)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey]未找到会话 \"{0}\"(用 /sessions 列出所有)[/]", Markup.Escape(idOrName));
                return;
            }
            var file = await _sessionStore.LoadAsync(hit.Id, ct).ConfigureAwait(false);
            if (file is null)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[文件加载失败:id={0}]][/]", Markup.Escape(hit.Id));
                return;
            }
            // 释放旧 agent → 重建 → Restore
            if (_agent is IAsyncDisposable d) await d.DisposeAsync().ConfigureAwait(false);
            InitializeAgent();
            if (_agent is null)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[agent 重建失败]][/]");
                return;
            }
            var ok = await _agent.RestoreSessionAsync(file.SessionJson, ct).ConfigureAwait(false);
            if (!ok)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[会话数据损坏或格式不兼容:id={0}]][/]", Markup.Escape(hit.Id));
                return;
            }
            // 关键:把当前 id/name 切到加载的会话上,后续 auto-save 覆盖同文件(不创建新文件)
            _currentSessionId = hit.Id;
            _currentSessionName = hit.Name;
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[grey][[已恢复: {0} (id={1}, 约 {2} 条消息)]][/]",
                    Markup.Escape(string.IsNullOrEmpty(hit.Name) ? "(未命名)" : hit.Name),
                    Markup.Escape(hit.Id),
                    CountMessages(file.SessionJson));
        }

        // 从 MAF session JSON 粗估消息数(用来在 /resume 后给用户反馈)
        //   直接 Regex 找 "role" 出现次数 —— 不精确(可能有嵌套),但够用作提示
        private static int CountMessages(string sessionJson)
        {
            if (string.IsNullOrEmpty(sessionJson)) return 0;
            var n = 0;
            var i = 0;
            while ((i = sessionJson.IndexOf("\"role\"", i, StringComparison.Ordinal)) >= 0)
            {
                n++;
                i += 6;
            }
            return n;
        }
        // /trace 子命令
        private void HandleTraceCommand(string arg)
        {
            switch (arg)
            {
                case "on":
                    _tracePanel.Enabled = true;
                    lock (ConsoleGate.Sync)
                        AnsiConsole.MarkupLine("[grey][[trace 已开启 — 事件实时追加(会跟流式输出交错)]][/]");
                    break;
                case "off":
                    _tracePanel.Enabled = false;
                    lock (ConsoleGate.Sync)
                        AnsiConsole.MarkupLine("[grey][[trace 已关闭]][/]");
                    break;
                default:
                    // 无参 或 /trace snapshot 都走这里:把缓冲里的事件一次性打成表格
                    _tracePanel.RenderSnapshot();
                    break;
            }
        }

        private void InitializeAgent()
        {
            // 第一次创建 agent;后续 /new 命令重建时也走这里
            _agent = _factory.Create(_config);
            StartTracePump();
        }

        private void StartTracePump()
        {
            // 防御性:如果上次没清干净(例如 /new 重建 agent),先停掉
            StopTracePump();
            //   独立的CTS, 主循环退出时，cts,cannel传进 runasync
            //   trace pump 是后台任务,不能跟主循环共用 cts,否则主循环的取消信号会直接干掉 pump,
            //   反而可能丢最后几条事件。让 pump 自己持有 cts,DisposeAsync 里手动 cancel + await,
            //   顺序可控。

            _traceCts = new CancellationTokenSource();
            var ct = _traceCts.Token;
            _tracePumpTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var evt in _trace.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    {
                        _tracePanel.Append(evt);
                    }
                }
                catch (OperationCanceledException)
                {
                    // ignore
                }
            }, ct);
        }
        private void StopTracePump()
        {
            if (_traceCts is null) return;
            _traceCts.Cancel();
            _traceCts.Dispose();
            _traceCts = null;
            // 不 await _tracePumpTask —— 在 DisposeAsync 里统一 await,避免重复等待
        }
        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            // 1) 先停 trace pump —— agent 还活着,可能在推最后几条事件
            StopTracePump();
            // 2) 再 dispose agent —— 内部会 cancel 它自己的流,释放 MAF session
            if (_agent is IAsyncDisposable d) await d.DisposeAsync().ConfigureAwait(false);
            if (_tracePumpTask is not null) try { await _tracePumpTask.ConfigureAwait(false); } catch { }
        }

    }
}
