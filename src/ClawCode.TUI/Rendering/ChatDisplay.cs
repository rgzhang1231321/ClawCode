using Google.Protobuf;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using Microsoft.Extensions.AI;
using Spectre.Console;
using Spectre.Console.Rendering;
using System.Text;

namespace ClawCode.TUI.Rendering
{
    /// <remarks>
    /// 从静态类改成实例类:① 后续要注入到 ChatLoop(Step 3) ② 持有预建的 Style/颜色常量。
    /// 核心升级:LLM 回复走 AnsiConsole.Live(panel) —— 一个带边框的 Panel 随流式吐字实时重绘,
    /// 不再是逐字平铺。工具调用/结果在 Live 区域上方追加单行(对标 ClawAgent)。
    /// </remarks>
    public sealed class ChatDisplay : IChatRenderer
    {
        // 颜色用真彩 Color(R,G,B),比命名色 [green] 更可控(跟 ClawAgent 一套配色)
        private static readonly Color AssistantColor = new(154, 206, 127);  // LLM 绿
        private static readonly Color ErrorColor = new(235, 111, 123);      // 错误红
        private static readonly Color BrandOrange = new(215, 153, 33);      // 品牌暖橙(logo / 边框)

        // 上一轮的思考内容 —— 默认折叠,用户输入 /reason 时回放
        //   每 TurnComplete 时覆盖;null = 上一轮没有思考
        //   不存历史多轮:终端里翻历史价值低,且会无限增长内存
        private string? _lastReasoning;
        private bool _lastHadReasoning;

        // 启动欢迎屏 —— 对标 Claude Code CLI:大字 logo + 圆角 Panel + 彩色上下文
        //   info 里的字段都可能为空(model 没配 / workspace 用当前目录),空的用占位符兜底,不留空行
        public void RenderWelcome(WelcomeInfo info)
        {
            // 大字 logo:FigletText 把 AppName 渲染成 ASCII 大字,暖橙色(跟 ✻ 一套)
            //   窄终端下 Figlet 会自己换行/截断,不额外处理
            var figlet = new FigletText(info.AppName)
                .LeftJustified()
                .Color(BrandOrange);

            // 副标题:✻ 星号 + 一句问候,星号亮金、问候常规
            var subtitle = $"[rgb(215,153,33)]✻[/] [bold white]AI 编码助手,已就绪[/]";

            // 用 Grid 排“图标 标签 值”三列:图标点缀色,label 灰,value 主题色区分类型
            var grid = new Grid();
            grid.AddColumn(new GridColumn().NoWrap().PadRight(1)); // 图标
            grid.AddColumn(new GridColumn().NoWrap().PadRight(2)); // 标签
            grid.AddColumn();                                      // 值

            void Row(string icon, string iconColor, string label, string value, string valueColor) =>
                grid.AddRow(
                    $"[{iconColor}]{icon}[/]",
                    $"[grey]{Markup.Escape(label)}[/]",
                    $"[{valueColor}]{Markup.Escape(value)}[/]");

            Row("", "rgb(70,130,180)", "cwd", info.WorkspaceRoot, "rgb(135,206,235)");
            Row("", "rgb(147,112,219)", "model",
                string.IsNullOrWhiteSpace(info.Model) ? "(未配置)" : info.Model, "rgb(186,148,219)");
            Row("", "rgb(140,140,140)", "endpoint",
                string.IsNullOrWhiteSpace(info.Endpoint) ? "(默认)" : info.Endpoint, "rgb(180,180,180)");
            Row("", "rgb(154,206,127)", "tools", $"{info.ToolCount} 个已加载", "rgb(154,206,127)");
            Row("", "rgb(0,200,200)", "skills", $"{info.SkillCount} 个已加载", "rgb(0,200,200)");
            Row("", "rgb(255,175,95)", "mcp",
                info.McpServerCount > 0
                    ? $"{info.McpServerCount} 个服务 / {info.McpToolCount} 个工具"
                    : "未连接",
                info.McpServerCount > 0 ? "rgb(255,175,95)" : "rgb(140,140,140)");

            // 提示行:命令用青色高亮,分隔点用灰
            var hint = "[grey]输入[/] [bold rgb(0,200,200)]/help[/] [grey]查看命令  ·  [/][bold rgb(0,200,200)]/exit[/] [grey]退出[/]";

            // 组合成一个 Rows:logo → 副标题 → 空行 → grid → 空行 → 提示
            var body = new Rows(
                figlet,
                new Markup(subtitle),
                new Text(""),
                grid,
                new Text(""),
                new Markup(hint));

            var panel = new Panel(body)
                .Border(BoxBorder.Rounded)
                .BorderColor(BrandOrange)
                .Header("[bold rgb(215,153,33)] ClawCode [/]", Justify.Center)
                .Padding(2, 1, 2, 1);

            lock (ConsoleGate.Sync)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.Write(panel);
                AnsiConsole.WriteLine();
            }
        }

        // AnsiConsole.Prompt 阻塞不可打断 → 用 Task.Run + WhenAny 配 Task.Delay(Infinite, ct) 让取消时 await 返回
        //   取消时抛 OperationCanceledException,ChatLoop.cs:80 的 catch 接住 break
        //   不在 Task.Run 内 lock(ConsoleGate.Sync):
        //     - Prompt 是主线程调用,持锁等于 trace pump 写 trace 时被它挡
        //     - 取消后 leak 的 promptTask 还持锁,主线程 RenderGoodbye 拿不到锁 → 死锁
        //   接受极小概率 trace 行插在用户输入中(pump 写一行就几微秒,用户几乎无感)
        //   锁严格用于"主线程其他写" + "pump" 的竞争,主线程自己的 Prompt 不参与
        public async Task<string> PromptUserInput(CancellationToken ct = default)
        {
            var promptTask = Task.Run(() => AnsiConsole.Prompt(new TextPrompt<string>("[bold green]❯[/] ").AllowEmpty()));
            var completed = await Task.WhenAny(
                promptTask,
                Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
            if (completed != promptTask)
            {
                throw new OperationCanceledException(ct);
            }
            return await promptTask.ConfigureAwait(false);
        }



        // 流式渲染一轮 LLM 回复 —— 用 AnsiConsole.Live 包一个 Panel 实时重绘:
        //   思考区(灰,实时全文) → 正文 → 工具事件历史 → 底部 Usage 行(实时 token 计数)
        //   不持 ConsoleGate.Sync:Live 接管光标,持锁会让 trace pump 写 trace 时死锁
        //   极小概率 trace 行插进 Live 区域(跟旧实现一致,pump 写一行就几微秒,可接受)
        public async Task RenderStreamingAsync(
            IAsyncEnumerable<AgentStreamChunk> stream,
            CancellationToken ct = default)
        {
            var reasoning = new StringBuilder();
            var body = new StringBuilder();
            var toolEvents = new List<string>();
            var inTok = 0;
            var outTok = 0;
            var hadReasoning = false;
            var hadUsage = false;

            // 构造当前帧的 IRenderable —— 每次 chunk 来都重新拼,Live 负责差异重绘
            IRenderable BuildFrame()
            {
                var rows = new List<IRenderable>();

                if (hadReasoning)
                {
                    // 默认隐藏思考正文,只显示长度摘要;终端无法像 WebView 一样鼠标点击展开
                    rows.Add(new Markup($"[rgb(120,120,140)]🧠 思考已隐藏 ({reasoning.Length} 字,输入 /reason 查看)[/]"));
                    rows.Add(new Text(""));
                }

                if (body.Length > 0)
                    rows.Add(new Markup(Markup.Escape(body.ToString())));

                foreach (var ev in toolEvents)
                    rows.Add(new Markup(ev));

                if (hadUsage)
                {
                    rows.Add(new Text(""));
                    rows.Add(new Markup($"[grey]tokens: in {inTok} / out {outTok}[/]"));
                }

                if (rows.Count == 0) rows.Add(new Text(""));
                return new Panel(new Rows(rows))
                    .Border(BoxBorder.Rounded)
                    .BorderColor(new Color(120, 120, 140))
                    .Padding(1, 0, 1, 0);
            }

            await AnsiConsole.Live(BuildFrame())
                .AutoClear(false)   // 退出后保留最终帧(下一轮 ❯ 跟在后面)
                .Overflow(VerticalOverflow.Visible)
                .StartAsync(async ctx =>
                {
                    await foreach (var chunk in stream.WithCancellation(ct).ConfigureAwait(false))
                    {
                        switch (chunk)
                        {
                            case AgentStreamChunk.Reasoning r:
                                reasoning.Append(r.Content);
                                hadReasoning = true;
                                break;

                            case AgentStreamChunk.Text t:
                                body.Append(t.Content);
                                break;

                            case AgentStreamChunk.ToolCall call:
                                // 工具事件压栈:Live 期间完整历史都显示,长 ArgsJson 不截断(trace 面板可看详情)
                                toolEvents.Add($"[yellow]...{Markup.Escape(call.ToolName)}({Markup.Escape(call.ArgumentsJson)})[/]");
                                break;

                            case AgentStreamChunk.ToolResult r:
                                var color = r.IsSuccess ? "grey" : "red";
                                toolEvents.Add($"[{color}][[工具结果]] {Markup.Escape(r.ToolName)} => {Markup.Escape(r.ResultText)} (成功={r.IsSuccess})[/]");
                                break;

                            case AgentStreamChunk.Usage u:
                                // MAF OpenAI 实现每帧带累加值,直接覆盖即可(不用自己累加)
                                inTok = u.InputTokens;
                                outTok = u.OutputTokens;
                                hadUsage = true;
                                break;

                            case AgentStreamChunk.TurnComplete:
                                // 流终止,Live 自然退出;不需要特殊处理
                                break;
                        }
                        ctx.UpdateTarget(BuildFrame());
                        ctx.Refresh();
                    }
                }).ConfigureAwait(false);

            _lastHadReasoning = hadReasoning;
            _lastReasoning = hadReasoning ? reasoning.ToString() : null;

            // 回合结束换行:下次 PromptUserInput 的 ❯ 跟在后面,需要分隔
            lock (ConsoleGate.Sync)
                AnsiConsole.WriteLine();
        }
        public void RenderLastReasoning()
        {
            lock (ConsoleGate.Sync)
            {
                if (!_lastHadReasoning || string.IsNullOrWhiteSpace(_lastReasoning))
                {
                    AnsiConsole.MarkupLine("[grey]上一轮没有可查看的思考内容[/]");
                    return;
                }

                var panel = new Panel(new Markup("[rgb(120,120,140)]" + Markup.Escape(_lastReasoning) + "[/]"))
                    .Header("[rgb(120,120,140)] 🧠 思考内容 [/]")
                    .Border(BoxBorder.Rounded)
                    .BorderColor(new Color(120, 120, 140))
                    .Padding(1, 0, 1, 0);
                AnsiConsole.Write(panel);
            }
        }

        public void RenderError(string message)
        {
            lock (ConsoleGate.Sync)
            {
                var lines = message.Replace("\r\n", "\n").Split('\n');
                foreach (var line in lines)
                {
                    AnsiConsole.MarkupLine("[red]{0}[/]", Markup.Escape(line));   // ← 占位语法
                }
            }
        }
        public void RenderGoodbye()
        {
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[mediumpurple]再见![/]");
        }
        public void RenderSystemInfo(string message)
        {
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[grey]{0}[/]", Markup.Escape(message));
        }

        // /tools [filter] —— filter 为空列全部;非空按工具名子串过滤(大小写不敏感)
        //   maxRows:超过则截断,末尾打 footer("显示 N/M 个工具")—— 防 MCP 加载 100+ 工具刷屏
        //   showDescription:false 时只列工具名(更紧凑)
        public void RenderTools(IReadOnlyList<AIFunction> tools, string? filter, int maxRows, bool showDescription)
        {
            if (tools.Count == 0)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey]暂无已注册工具[/]");
                return;
            }

            // 过滤:filter 空跳过分配,直接引用原表;非空用 Contains(OrdinalIgnoreCase) 建子列表
            IReadOnlyList<AIFunction> matched = tools;
            if (!string.IsNullOrWhiteSpace(filter))
            {
                var list = new List<AIFunction>();
                foreach (var t in tools)
                    if (t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        list.Add(t);
                matched = list;
            }

            if (matched.Count == 0)
            {
                lock (ConsoleGate.Sync)
                    AnsiConsole.MarkupLine("[grey]无匹配 \"{0}\" 的工具[/]", Markup.Escape(filter!));
                return;
            }

            var table = new Table()
                .Border(TableBorder.Rounded)
                .BorderColor(Color.Grey)
                .AddColumn(new TableColumn("[grey]工具名[/]").Width(20));
            if (showDescription)
                table.AddColumn(new TableColumn("[grey]描述[/]"));

            // maxRows 截断:只渲染前 maxRows 行,剩下靠 footer 提示搜索
            var shown = Math.Min(matched.Count, maxRows);
            for (var i = 0; i < shown; i++)
            {
                var tool = matched[i];
                if (showDescription)
                    table.AddRow($"[bold]{Markup.Escape(tool.Name)}[/]", Markup.Escape(tool.Description ?? ""));
                else
                    table.AddRow($"[bold]{Markup.Escape(tool.Name)}[/]");
            }

            lock (ConsoleGate.Sync)
            {
                AnsiConsole.Write(table);
                if (shown < matched.Count)
                    AnsiConsole.MarkupLine("[grey]显示 {0}/{1} 个工具 —— 用 /tools <关键字> 过滤,或 /tool <名字> 看详情[/]", shown, matched.Count);
            }
        }

        // /tool <name> —— 单个工具详情:名字 + 描述 + 入参 JSON Schema
        //   JsonSchema 是 AIFunction 暴露的入参契约(JsonElement),原样美化打印给用户看该传什么
        public void RenderToolDetail(AIFunction tool)
        {
            lock (ConsoleGate.Sync)
            {
                AnsiConsole.MarkupLine("[bold]{0}[/]", Markup.Escape(tool.Name));
                AnsiConsole.MarkupLine("[grey]{0}[/]", Markup.Escape(tool.Description ?? "(无描述)"));
                // JsonSchema 缩进打印:ValueKind 为 Undefined 说明工具没声明入参
                if (tool.JsonSchema.ValueKind != System.Text.Json.JsonValueKind.Undefined)
                {
                    var schema = System.Text.Json.JsonSerializer.Serialize(
                        tool.JsonSchema,
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                    AnsiConsole.WriteLine();
                    AnsiConsole.MarkupLine("[grey]入参:[/]");
                    AnsiConsole.Write(new Text(schema));
                    AnsiConsole.WriteLine();
                }
            }
        }
    }

    // 欢迎屏要展示的启动上下文 —— Program 装配期填好后传进 ChatLoop
    public sealed record WelcomeInfo
    {
        public string AppName { get; init; } = "ClawCode";
        public string WorkspaceRoot { get; init; } = "";
        public string Model { get; init; } = "";
        public string Endpoint { get; init; } = "";
        public int ToolCount { get; init; }
        // MCP 加载情况:成功连接的 server 数 + 它们贡献的工具数(欢迎屏单列一行)
        public int McpServerCount { get; init; }
        public int McpToolCount { get; init; }
        // Skills 加载情况:合并去重后的技能总数
        public int SkillCount { get; init; }
    }
}
