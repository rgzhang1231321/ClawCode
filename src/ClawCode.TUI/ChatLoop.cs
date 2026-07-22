using ClawCode.Agents;
using ClawCode.Agents.Scheduling;
using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Memory;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using ClawCode.Host;
using ClawCode.Host.Checkpoints;
using ClawCode.Host.Configuration;
using ClawCode.Host.Persistence;
using ClawCode.TUI.Approval;
using ClawCode.TUI.Rendering;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using Spectre.Console;
using System;
using System.ClientModel;
using System.Collections.Concurrent;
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
    /// Phase 6:实现 <see cref="IExternalPromptSink"/> -- SchedulingRegistry fire 的 cron/wakeup prompt
    ///   通过 <see cref="EnqueueExternalPrompt"/> 入队,RunAsync 在每次 PromptUserInput 之前 drain。
    /// </remarks>
    public sealed class ChatLoop : IAsyncDisposable, IExternalPromptSink
    {

        // ---- 构造注入的依赖(运行期不变) ----
        private readonly AgentFactory _factory;
        private readonly ChatDisplay _display;
        private readonly TracePanel _tracePanel;
        private readonly IFrameworkTrace _trace;
        private readonly AgentConfig _config;
        private readonly ToolsConfig _toolsConfig;   // /tools 展示相关(MaxListRows / ShowDescriptionInList)
        private readonly SessionStore _sessionStore; // 会话持久化(/save /sessions /resume)
        private readonly WelcomeInfo _welcome;        // 启动欢迎屏要展示的上下文(Program 装配期填好)
        // Phase B:长期记忆(可选;null = 关闭记忆功能,行为跟 Phase A 一致)
        //   LLM 通过 ReadMemory 工具按需加载完整 content(系统提示里只有索引)
        //   本类用 _memory 做两件事:每 N 条消息打 checkpoint + RunAsync 退出时写 session 摘要
        private readonly IMemoryStore? _memory;
        // Phase C:决策日志存储(/checkpoint 命令用)—— null = 关闭 /checkpoint(回显未启用提示)
        //   TracePanel 已经在 ChatLoop 里(订阅 trace 的事件),Checkpoint 只把缓冲里的 DecisionRecorded
        //   抓出来 → 序列化成 markdown → 落盘到 ~/.clawcode/checkpoints/
        private readonly DecisionLogStore? _checkpointStore;
        // Phase 20:会话压缩模式(从 Program.cs 透传到 AgentFactory.Create)
        //   ClawCode 构造存一份,CompactAsync 用它给用户报告 strategy 名
        private readonly SummarizationMode _summarization;
        // Phase 22:MaxToken_Compact 从 Program.cs 透传到 AgentFactory.Create
        //   仅对 Llm 档生效 —— null 走 keepLastN 消息数触发,非 null 按 token 触发
        private readonly int? _maxTokenCompact;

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
        // Phase B:本 session 用户消息计数(不含 /命令)—— 退出时写 session 摘要用 + 触发 checkpoint
        private int _messageCount;
        // 本 session 首条用户消息原样留底(写 session 摘要要用)
        private string _firstUserMessage = "";
        // 强退防护(B):上次写 checkpoint 时的消息计数,_messageCount - _lastCheckpointAt >= CheckpointInterval 就再写一条
        private int _lastCheckpointAt;

        // 强退防护(B):每隔多少条用户消息写一次 memory checkpoint
        //   10 条 ≈ 一个中等会话段;丢了 checkpoint 也就丢最近 10 条的摘要,MAF session 仍可 /resume
        //   后续如果嫌频繁/不频繁,可挪到 ToolsConfig 暴露给用户调
        private const int CheckpointInterval = 10;

        // Phase 6:SchedulingRegistry fire 的 prompt 入队 here,RunAsync 每次输入前 drain。
        //   ConcurrentQueue:TickAsync 跟 RunAsync 主循环不同线程,需要无锁并发安全。
        private readonly ConcurrentQueue<ExternalPrompt> _externalPrompts = new();

        // Phase 6:ExternalPrompt -- kind="cron"|"wakeup",sourceId 给将来 UI 关联用(目前仅 banner 区分)
        private sealed record ExternalPrompt(string Prompt, string Kind, string SourceId);

        /// <summary>
        /// Phase 6:IExternalPromptSink 实现 -- SchedulingRegistry 通过 TuiAgentInjector 调本方法,
        /// 把 cron/wakeup fire 的 prompt 入队。非阻塞(纯内存 queue)。
        /// RunAsync 在每次 PromptUserInput 之前调 DrainExternalPromptsAsync 把队列清空 + 弹横幅。
        /// </summary>
        public void EnqueueExternalPrompt(string prompt, string kind, string sourceId)
        {
            if (string.IsNullOrWhiteSpace(prompt)) return;   // 防 LLM 给空 prompt 把 UI 刷爆
            _externalPrompts.Enqueue(new ExternalPrompt(prompt, kind, sourceId));
        }

        public ChatLoop(AgentFactory factory, ChatDisplay display, TracePanel tracePanel, IFrameworkTrace trace, AgentConfig config, ToolsConfig toolsConfig, SessionStore sessionStore, WelcomeInfo welcome, IMemoryStore? memory = null, DecisionLogStore? checkpointStore = null, SummarizationMode summarization = SummarizationMode.Truncate, int? maxTokenCompact = null)
        {
            _factory = factory;
            _display = display;
            _tracePanel = tracePanel;
            _trace = trace;
            _config = config;
            _toolsConfig = toolsConfig;
            _sessionStore = sessionStore;
            _welcome = welcome;
            _memory = memory;
            _checkpointStore = checkpointStore;
            _summarization = summarization;
            _maxTokenCompact = maxTokenCompact;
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
                    // Phase 6:在 PromptUserInput 之前 drain 一次 SchedulingRegistry fire 入队的 prompt。
                    //   一次性把当前队列里所有 prompt 弹横幅 -- 用户看到 "⏰ wakeup-fired: ..." 后
                    //   自己决定要不要把这条 prompt 粘进输入框 send 出去(对齐 Phase 6 决策 #3:不自动注入)。
                    await DrainExternalPromptsAsync(ct).ConfigureAwait(false);
                    var input = (await _display.PromptUserInput(ct).ConfigureAwait(false)).Trim();
                    if (string.IsNullOrWhiteSpace(input))
                    {
                        continue;
                    }

                    if (input.StartsWith("/"))
                    {
                        await HandleCommandAsync(input, ct).ConfigureAwait(false);
                    }
                    else
                    {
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
                    // LLM 相关异常(401/429/5xx/网络)走 LlmErrorFormatter 给友好消息(无 stack trace),
                    //   其他异常保留完整 ToString()(开发期诊断需要 —— ex.Message 永远是万能错误,
                    //   没 stack trace 根本不知道哪一行抛的)
                    _display.RenderError(LlmErrorFormatter.Format(ex));
                }
            }
            // 退出前最后一把保存:跟 /exit 走同一条路径
            await TryAutoSaveAsync(CancellationToken.None).ConfigureAwait(false);
            // Phase B:写 session 摘要到长期记忆(失败不抛—— memory 不该挡住退出)
            await TryWriteSessionSummaryAsync(CancellationToken.None).ConfigureAwait(false);
            // 正常退出路径打印告别;Ctrl+C 那条路径也会走这里(break 后到这)
            _display.RenderGoodbye();
        }

        // Phase 6:drain 一次 _externalPrompts 队列,把每条 prompt 用 ChatDisplay 弹横幅。
        //   不自动 send -- 用户看到横幅后自己决定要不要把 prompt 粘进输入框。
        //   同一次 drain 可能有多条(cron + wakeup 同时 fire),全部按 FIFO 顺序弹横幅。
        //   ct 取消 -> 静默退出(用户 Ctrl+C 时没必要继续弹横幅)。
        private async Task DrainExternalPromptsAsync(CancellationToken ct)
        {
            // 队列为空快速短路 -- 多数 tick 不会 fire,避免无谓分配
            if (_externalPrompts.IsEmpty) return;

            var drained = new List<ExternalPrompt>();
            while (_externalPrompts.TryDequeue(out var p))
            {
                drained.Add(p);
                if (ct.IsCancellationRequested) break;
            }
            if (drained.Count == 0) return;

            foreach (var p in drained)
            {
                if (ct.IsCancellationRequested) break;
                _display.RenderWakeupFireBanner(p.Prompt, p.Kind);
                await Task.CompletedTask.ConfigureAwait(false);   // 保 async 签名(将来可能加异步落盘 / 通知)
            }
        }

        private async Task HandleMessageAsync(string input, CancellationToken ct)
        {
            if (_agent is null) throw new InvalidOperationException("Agent 未初始化");
            // 留底首条用户消息原样(写 session 摘要要用)
            if (_messageCount == 0) _firstUserMessage = input;
            _messageCount++;
            // 强退防护(B):每 CheckpointInterval 条消息打一次 checkpoint
            //   不 await 在 _agent.SendAsync 之前,避免 checkpoint 失败影响主流程
            //   checkpoint 内部已 swallow,这里也不需 try/catch
            if (_memory is not null && _messageCount - _lastCheckpointAt >= CheckpointInterval)
            {
                await TryWriteSessionSummaryAsync(ct).ConfigureAwait(false);
                _lastCheckpointAt = _messageCount;
            }
            await _display.RenderStreamingAsync(_agent.SendAsync(input, ct)).ConfigureAwait(false);
            // Phase 5:ToolApprovalAgent 可能在流中挂起(InputRequest chunk,无 TurnComplete)
            //   此时 agent.HasPendingInputRequest==true,等用户审批后再 ContinueAsync 恢复
            //   一轮里可能多次审批(批量工具调用),所以用 while 直到 TurnComplete 才退
            while (_agent.HasPendingInputRequest)
            {
                var pendingReq = await CapturePendingInputRequestAsync(ct).ConfigureAwait(false);
                if (pendingReq is null)
                {
                    // 不应该到这里 -- HasPendingInputRequest 为 true 但流已经结束
                    // 防御性 break,避免死循环
                    break;
                }
                var response = await _display.ReadApprovalAsync(pendingReq, ct).ConfigureAwait(false);
                await _display.RenderStreamingAsync(_agent.ContinueAsync(response, ct)).ConfigureAwait(false);
            }
        }

        // 从 stream 末尾缓存的 InputRequest chunk 抓出来给 ReadApprovalAsync
        //   RenderStreamingAsync 把 InputRequest 渲染成卡片时同步缓存了 _lastPendingRequest
        private Task<AgentStreamChunk.InputRequest?> CapturePendingInputRequestAsync(CancellationToken ct)
            => _display.GetLastPendingInputRequestAsync(ct);

        // 内建 slash 命令分发;未知命令回显一行提示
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
                    // 强退防护(A):/new 时先把上一轮 session 摘要写进 memory
                    //   —— 用户主动 /new 是高频场景,覆盖"忘了 /exit 直接 kill"的情况
                    //   早于 RestartAgent + 字段重置,这样 _currentSessionId 还是旧 session 的 id
                    await TryWriteSessionSummaryAsync(ct).ConfigureAwait(false);
                    await RestartAgentAsync(ct).ConfigureAwait(false);
                    // 新会话 = 新文件 id + 清空名字,auto-save 不再覆盖上一个会话
                    _currentSessionId = SessionId.New().Value;
                    _currentSessionName = "";
                    _messageCount = 0;
                    _firstUserMessage = "";
                    _lastCheckpointAt = 0;   // 跟 _messageCount 一起重置,新 session 从 0 开始计 checkpoint 间隔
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
                    // 计数也重置:恢复的 session 算"新一轮 memory 跟踪",从 0 开始计 checkpoint
                    _messageCount = 0;
                    _firstUserMessage = "";
                    _lastCheckpointAt = 0;
                    break;

                case "/memory":
                    // Phase B:长期记忆的 user-facing 入口
                    //   /memory list [query]            — 列出 sessions 分类下的最近条目
                    //   /memory save <topic> <content>  — 手动写一条(user-prefs / project-notes 常用)
                    //   /memory cleanup <days>          — 删 N 天前的(0 = 全删)
                    if (_memory is null)
                    {
                        lock (ConsoleGate.Sync)
                            AnsiConsole.MarkupLine("[grey][[长期记忆未启用]][/]");
                        break;
                    }
                    await HandleMemoryCommandAsync(cmdArg, ct).ConfigureAwait(false);
                    break;

                case "/checkpoint":
                    // Phase C:决策快照 —— 把 trace 缓冲里的 DecisionRecorded 写盘 + 屏幕预览
                    //   没注册 DecisionLogStore → 提示未启用(不抛)
                    //   缓冲里没决策 → 提示"暂无决策记录"(空 markdown 文件不写,省 IO)
                    await HandleCheckpointAsync(ct).ConfigureAwait(false);
                    break;

                case "/compact":
                    // Phase 20:手动压缩当前会话历史
                    //   调 ClawCode.CompactAsync(拿当前 in-memory history → 跑 reducer → 写回)
                    //   返 CompactResult(before/after/strategy)
                    //   - 策略 off → "压缩已禁用"
                    //   - 策略 truncate/llm + 无 session → "当前会话为空"
                    //   - 正常 → "已压缩 N → M 条消息(用 {策略} 策略)"
                    await HandleCompactAsync(ct).ConfigureAwait(false);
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
                        "  /memory   长期记忆:list / save / cleanup\n" +
                        "  /trace    on/off/snapshot 控制 trace 输出\n" +
                        "  /checkpoint  把当前 session 的决策记录快照到 ~/.clawcode/checkpoints/\n" +
                        "  /compact    手动压缩当前会话历史(用 appsettings.Summarization 配置的策略)\n" +
                        "  /reason   查看上一轮模型的思考内容\n" +
                        "  /exit     退出(同 /quit)\n" +
                        "  /help     显示此帮助[/]");
                    break;

                default:
                    lock (ConsoleGate.Sync)
                        AnsiConsole.MarkupLine("[grey]未知命令 \"{0}\"(输入 /help 查看可用命令)[/]", Markup.Escape(cmd));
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
            // 安全提示:从磁盘恢复的 session 是"不可信输入"——
            //   可能来源:旧版本 ClawCode / 不同 model / 手工编辑 / 跨 agent 共享
            //   MAF 反序列化时不校验 tool 名称 / 消息角色跟当前 agent 工具集是否一致
            //   提醒用户一句:别假设历史里的工具调用结果在当前 agent 里能复现
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[grey][[已恢复: {0} (id={1}, 约 {2} 条消息) — 历史可能跟当前 agent/model 不完全一致,见到的工具调用结果未必能复现)]][/]",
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

        // ============== Phase B:长期记忆 ==============

// RunAsync 退出 / /new 切换 / 周期 checkpoint 都会调本函数写一条 session 摘要
        //   - 用 _currentSessionId 当 topic(每 session 一个文件,多次写会合并到同一文件,形成时间线)
        //   - 摘要内容:workspace / 首条用户消息原样 / 消息数 / 写入时间
        //   - 不调 LLM 做真正的摘要(那是 Phase C 的活),这里只记 metadata
        //   - 失败不抛 → 主流程不该被 memory 卡住
        private async Task TryWriteSessionSummaryAsync(CancellationToken ct)
        {
            if (_memory is null || _messageCount == 0) return;
            try
            {
                var topic = string.IsNullOrEmpty(_currentSessionId) ? SessionId.New().Value : _currentSessionId;
                var project = string.IsNullOrEmpty(_config.Workspace.ProjectName)
                    ? "(unknown)"
                    : _config.Workspace.ProjectName;
                var summary = string.Concat(
                    "项目: ", project, "\n",
                    "首条请求: ", Truncate(_firstUserMessage, 200), "\n",
                    "消息数: ", _messageCount.ToString(), "\n",
                    "写入时间(UTC): ", DateTime.UtcNow.ToString("O"));
                await _memory.WriteAsync(
                    category: "sessions",
                    topic: topic,
                    content: summary,
                    tags: new[] { project },
                    ct: ct).ConfigureAwait(false);
            }
            catch
            {
                // swallow:memory 写失败不影响主流程
            }
        }

        // /memory list [query] | /memory save <topic> <content> | /memory cleanup <days>
        //   list 默认查 sessions category(自动摘要落的地方),给用户一个"上次聊了啥"的入口
        //   save 写到 user-prefs(用户偏好/长期笔记的语义位置),手动存"我记得这个"
        //   cleanup 跨所有 category 删旧文件(mtime 兜底,不读 frontmatter)
        private async Task HandleMemoryCommandAsync(string cmdArg, CancellationToken ct)
        {
            var parts = SplitMemoryArgs(cmdArg);
            if (parts.Count == 0)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine(
                        "[grey]用法:\n" +
                        "  /memory list [query]            — 列出最近会话记忆\n" +
                        "  /memory save <topic> <content>  — 手动写一条用户偏好\n" +
                        "  /memory cleanup <days>          — 删 N 天前的(0 = 全删)[/]");
                return;
            }
            switch (parts[0].ToLowerInvariant())
            {
                case "list":
                    await ListMemoryAsync(parts.Count > 1 ? parts[1] : "", ct).ConfigureAwait(false);
                    break;
                case "save":
                    if (parts.Count < 3)
                    {
                        lock (ConsoleGate.Sync)
                            AnsiConsole.MarkupLine("[grey]用法: /memory save <topic> <content>[/]");
                        break;
                    }
                    await SaveMemoryAsync(parts[1], parts[2], ct).ConfigureAwait(false);
                    break;
                case "cleanup":
                    if (parts.Count < 2 || !int.TryParse(parts[1], out var days))
                    {
                        lock (ConsoleGate.Sync)
                            AnsiConsole.MarkupLine("[grey]用法: /memory cleanup <days>(0 = 全删)[/]");
                        break;
                    }
                    await CleanupMemoryAsync(days, ct).ConfigureAwait(false);
                    break;
                default:
                    lock (ConsoleGate.Sync)
                        AnsiConsole.MarkupLine("[grey]未知子命令 \"{0}\"(list / save / cleanup)[/]", Markup.Escape(parts[0]));
                    break;
            }
        }

        private async Task ListMemoryAsync(string query, CancellationToken ct)
        {
            // _memory is null 已在 HandleMemoryCommandAsync 入口检查
            var hits = await _memory!.QueryAsync("sessions", query, maxResults: 10, ct).ConfigureAwait(false);
            if (hits.Count == 0)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey]暂无会话记忆(每轮聊天退出时会自动写一条摘要)[/]");
                return;
            }
            var table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .AddColumn(new TableColumn("[grey]Topic[/]").Width(24))
                .AddColumn(new TableColumn("[grey]更新时间(UTC)[/]").Width(22))
                .AddColumn(new TableColumn("[grey]摘要[/]"));
            foreach (var h in hits)
            {
                table.AddRow(
                    Markup.Escape(h.Topic),
                    Markup.Escape(h.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss")),
                    Markup.Escape(Truncate(h.Content, 120)));
            }
            lock (ConsoleGate.Sync)
                AnsiConsole.Write(table);
        }

        private async Task SaveMemoryAsync(string topic, string content, CancellationToken ct)
        {
            await _memory!.WriteAsync(
                category: "user-prefs",
                topic: topic,
                content: content,
                ct: ct).ConfigureAwait(false);
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[grey][[已保存到 user-prefs/{0}]][/]", Markup.Escape(topic));
        }

        private async Task CleanupMemoryAsync(int days, CancellationToken ct)
        {
            await _memory!.CleanupAsync(days, ct).ConfigureAwait(false);
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[grey][[已清理 {0} 天前的记忆文件]][/]", days);
        }

        // /memory 命令参数切分:list / cleanup 单参;save 双参(topic 不含空格,content 是剩下全部)
        //   例:"save my-topic hello world" → ["save", "my-topic", "hello world"]
        //   例:"list foo bar"               → ["list", "foo bar"](query 含空格合并)
        private static List<string> SplitMemoryArgs(string cmdArg)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(cmdArg)) return result;
            var trimmed = cmdArg.Trim();
            var sp1 = trimmed.IndexOf(' ');
            if (sp1 < 0)
            {
                result.Add(trimmed);
                return result;
            }
            result.Add(trimmed[..sp1]);
            var rest = trimmed[(sp1 + 1)..].TrimStart();
            if (string.IsNullOrEmpty(rest)) return result;
            // save 子命令:第二个空格之后整体当 content(保留中间空格)
            if (result[0].Equals("save", StringComparison.OrdinalIgnoreCase))
            {
                var sp2 = rest.IndexOf(' ');
                if (sp2 < 0)
                {
                    result.Add(rest);   // 只有 topic 没 content
                    return result;
                }
                result.Add(rest[..sp2]);
                result.Add(rest[(sp2 + 1)..]);
            }
            else
            {
                // list / cleanup 等:整体当一参(query / days 等)
                result.Add(rest);
            }
            return result;
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= max) return s;
            return s[..max] + "...";
        }

        // ============== Phase 20:/compact ==============

        // /compact 命令实现 —— 手动触发会话历史压缩
        //   调 ClawCode.CompactAsync,拿 (before, after, strategy) 渲染一行结果
        //   - strategy="off" → "压缩已禁用(summarization=off)"
        //   - strategy="no session" / "no in-memory history" → 当前没有可压缩的历史
        //   - strategy="error" → 压缩失败(LLM 抽风等)
        //   - 其他 → "已压缩 N → M 条消息(用 {strategy} 策略)"
        private async Task HandleCompactAsync(CancellationToken ct)
        {
            if (_agent is null)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[agent 未初始化,无法压缩]][/]");
                return;
            }
            CompactResult result;
            try
            {
                result = await _agent.CompactAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 任何意外 → 打错误,不要崩
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[压缩失败: {0}]][/]", Markup.Escape(ex.Message));
                return;
            }

            string msg = result.Strategy switch
            {
                "off" => "[[压缩已禁用(summarization=off)—— 编辑 appsettings.json 改 summarization 字段启用]]",
                "no session" => "[[当前会话为空(还没聊过),无可压缩内容]]",
                "no in-memory history" => "[[当前 session 没挂 InMemoryChatHistoryProvider(异常状态)]]",
                "error" => $"[[压缩失败: 已保留 {result.Before} 条消息原样]]",
                _ => $"[[已压缩: {result.Before} → {result.After} 条消息(用 {result.Strategy} 策略)]]",
            };
            // Phase 13:走 _display.RenderSystemInfo 而非 AnsiConsole.MarkupLine --
            //   Spectre.Console 不写 Console.Out,测试无法用 Console.SetOut 拦截。
            //   TestChatDisplay.RenderSystemInfo override 记录 RenderCalls,测试断言走它。
            _display.RenderSystemInfo(msg);
        }

        // ============== Phase C:决策追踪 /checkpoint ==============

        // /checkpoint 命令实现 —— 把 TracePanel 缓冲里的 DecisionRecorded 抓出来:
        //   1. 屏幕上预览最近 N 条(给用户即时反馈)
        //   2. 落盘到 ~/.clawcode/checkpoints/{sessionId}-{ts}.md(给人/工具事后看)
        // 没注册 _checkpointStore → 提示未启用(不抛)
        // 缓冲空 → 提示"暂无决策记录"(不写空文件,省 IO)
        private async Task HandleCheckpointAsync(CancellationToken ct)
        {
            if (_checkpointStore is null)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey][[决策追踪未启用(DecisionLogStore 未注入)]][/]");
                return;
            }

            // TracePanel.SnapshotDecisions() 返回当前缓冲里所有 DecisionRecorded(顺序:enqueue 顺序)
            //   环形缓冲上限 200 条,长会话里老决策可能已被挤掉(预期行为)
            var decisions = _tracePanel.SnapshotDecisions();
            if (decisions.Count == 0)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey]暂无决策记录(调几个工具后再 /checkpoint 看快照)[/]");
                return;
            }

            // 屏幕预览:表格列最近 20 条(够人眼扫,再多用 /trace snapshot)
            RenderDecisionPreview(decisions, maxRows: 20);

            // 落盘 —— 用 _currentSessionId 当文件名前缀(同一 session 多次 checkpoint 不互相覆盖)
            //   WriteAsync 内部已 swallow,返回值是文件路径或错误信息
            var path = _checkpointStore.Write(_currentSessionId, decisions, ct);
            await Task.CompletedTask.ConfigureAwait(false);   // 保 async 签名(将来可能加异步落盘)
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[grey][[已写入: {0}]][/]", Markup.Escape(path));
        }

        // 决策预览表 —— 跟 /trace snapshot 风格一致(灰底圆角),但只列 DecisionRecorded
        private void RenderDecisionPreview(IReadOnlyList<FrameworkEvent.DecisionRecorded> decisions, int maxRows)
        {
            lock (ConsoleGate.Sync)
            {
                var table = new Table()
                    .Border(TableBorder.Rounded)
                    .BorderColor(Color.Grey)
                    .AddColumn(new TableColumn("[grey]#[/]").Width(4))
                    .AddColumn(new TableColumn("[grey]时间[/]").Width(12))
                    .AddColumn(new TableColumn("[grey]决策[/]").Width(22))
                    .AddColumn(new TableColumn("[grey]结果[/]").Width(10))
                    .AddColumn(new TableColumn("[grey]耗时[/]").Width(8))
                    .AddColumn(new TableColumn("[grey]上下文[/]"));

                var shown = Math.Min(maxRows, decisions.Count);
                // 跳过最老的(decisions.Count - shown)条,展示最近 maxRows 条
                //   长会话里 200 条全列会把屏幕刷爆,20 条够看
                var skip = decisions.Count - shown;
                for (var i = 0; i < shown; i++)
                {
                    var d = decisions[skip + i];
                    table.AddRow(
                        (skip + i + 1).ToString(),
                        d.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff"),
                        Markup.Escape(d.Decision),
                        Markup.Escape(d.Outcome),
                        d.DurationMs > 0 ? $"{d.DurationMs}ms" : "-",
                        Markup.Escape(Truncate(d.Context, 80)));
                }
                AnsiConsole.Write(table);
                if (decisions.Count > maxRows)
                {
                    AnsiConsole.MarkupLine("[grey](共 {0} 条,只显示最近 {1} 条;完整列表见快照文件)[/]",
                        decisions.Count, maxRows);
                }
            }
        }

        private void InitializeAgent()
        {
            // 第一次创建 agent;后续 /new 命令重建时也走这里
            // Phase 15:_memory 透传给 AgentFactory.Create 重载,工厂内部负责取 memory 索引 + 拼到 system prompt
            //   _memory=null 时新重载走"无 memory"分支,行为与 Phase 14 一致
            // Phase 20:多了一个 summarization 参数,从 Program.cs 透传到 AgentFactory
            //   AgentFactory.Create(config, memory, summarization) 重载
            // Phase 22:maxTokenCompact 透传给 Llm 档 reducer(非 null 时按 token 触发,null 走原 keepLastN)
            _agent = _factory.Create(_config, _memory, _summarization, _maxTokenCompact);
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
