using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Host;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Spectre.Console;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace ClawCode.TUI.Rendering
{
    /// <remarks>
    /// 从静态类改成实例类:① 后续要注入到 ChatLoop(Step 3) ② 持有预建的 Style/颜色常量。
    /// 核心升级:LLM 回复走 AnsiConsole.Live(panel) —— 一个带边框的 Panel 随流式吐字实时重绘,
    /// 不再是逐字平铺。工具调用/结果在 Live 区域上方追加单行(对标 ClawAgent)。
    ///
    /// Phase 21:去掉 `sealed` + 把关键渲染方法标记 `virtual` —— 单元测试场景下需要派生
    /// TestChatDisplay 重写这些方法,把 AnsiConsole 输出拦截成内存列表,避免污染 dotnet test 输出
    /// 也避免 AnsiConsole.Prompt 阻塞 stdin(测试用 queue 喂入)。
    /// </remarks>
    public class ChatDisplay : IChatRenderer
    {
        // 颜色用真彩 Color(R,G,B),比命名色 [green] 更可控(跟 ClawAgent 一套配色)
        private static readonly Color AssistantColor = new(154, 206, 127);  // LLM 绿
        private static readonly Color ErrorColor = new(235, 111, 123);      // 错误红
        private static readonly Color BrandOrange = new(215, 153, 33);      // 品牌暖橙(logo / 边框)

        // 上一轮的思考内容 —— 默认折叠,用户输入 /reason 时回放
        //   每 TurnComplete 时覆盖;null = 上一轮没有思考
        //   不存历史多轮:终端里翻历史价值低,且会无限增长内存
        // 上一轮的思考内容 -- 默认折叠,用户输入 /reason 时回放
        //   每 TurnComplete 时覆盖;null = 上一轮没有思考
        //   不存历史多轮:终端里翻历史价值低,且会无限增长内存
        private string? _lastReasoning;
        private bool _lastHadReasoning;
        // 最近一次渲染的待审批 InputRequest -- 流以 InputRequest 结束时挂起,
        //   ChatLoop 看到 HasPendingInputRequest 后调 GetLastPendingInputRequestAsync 取
        private AgentStreamChunk.InputRequest? _lastPendingRequest;
        // 同步锁:GetLastPendingInputRequestAsync 跟 RenderStreamingAsync 不同线程
        //   (流消费在 task A,主循环读在 task B)
        private readonly object _pendingLock = new();

        // 启动欢迎屏 —— 对标 Claude Code CLI:大字 logo + 圆角 Panel + 彩色上下文
        //   info 里的字段都可能为空(model 没配 / workspace 用当前目录),空的用占位符兜底,不留空行
        //   Phase 21 测试桩:virtual —— TestChatDisplay override 后跳过 Spectre.Console 渲染
        public virtual void RenderWelcome(WelcomeInfo info)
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
        //
        //   Phase 21 测试桩:override PromptUserInput 后可以完全跳过 AnsiConsole.Prompt 阻塞
        //   —— 实测 AnsiConsole.Prompt 在没有真实 TTY 的 dotnet test runner 里要么直接 EOF
        //   要么 hang 死,无法驱动测试。
        public virtual async Task<string> PromptUserInput(CancellationToken ct = default)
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



        // 流式渲染一轮 LLM 回复 —— 逐行直接输出,不包 Live Panel。
        //   工具调用/结果行即时输出,不与 LLM 正文交错;
        //   思考内容默认隐藏,回合结束显示提示,用户可通过 /reason 查看。
        //   回合结束时打印 token 汇总一行。
        //   不持 ConsoleGate.Sync 以外的锁:trace pump 写一行就几微秒,用户几乎无感。
        //
        //   Phase 21 测试桩:override 后不再走 AnsiConsole.Write/MarkupLine —— 直接把 chunk 收到内存列表
        public virtual async Task RenderStreamingAsync(
            IAsyncEnumerable<AgentStreamChunk> stream,
            CancellationToken ct = default)
        {
            var reasoning = new StringBuilder();
            var inTok = 0;
            var outTok = 0;
            var total_token=0;
            var hadReasoning = false;
            var hadUsage = false;
            var contentStarted = false;

            try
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
                            lock (ConsoleGate.Sync)
                            {
                                if (!contentStarted)
                                {
                                    contentStarted = true;
                                    if (hadReasoning)
                                        AnsiConsole.MarkupLine($"[rgb(120,120,140)]🧠 思考已隐藏 ({reasoning.Length} 字,输入 /reason 查看)[/]");
                                }
                                // Markup.Escape 转义 [ / ] —— LLM 流式输出里常见 [SubagentBatch: ...] / [Subagent N/M: ...] 之类方括号文本
                                //   (SubagentBatch / Subagent 工具的 digest 头用方括号),不转义 Spectre 会把 [...] 当颜色/样式标签解析,
                                //   抛 "Could not find color or style ''"
                                // 用 Markup 不用 Write —— AnsiConsole.Write(string) 走 IFormattable 路径会把 {0} 当占位符解析,
                                //   LLM 输出 "the { key: value }" 之类会抛 FormatException("Expected an ASCII digit")
                                AnsiConsole.Write(new Markup(Markup.Escape(t.Content)));
                            }
                            break;

                        case AgentStreamChunk.ToolCall call:
                            lock (ConsoleGate.Sync)
                            {
                                if (!contentStarted)
                                {
                                    contentStarted = true;
                                    if (hadReasoning)
                                        AnsiConsole.MarkupLine($"[rgb(120,120,140)]🧠 思考已隐藏 ({reasoning.Length} 字,输入 /reason 查看)[/]");
                                }
                                AnsiConsole.MarkupLine($"[yellow]...{Markup.Escape(call.ToolName)}({Markup.Escape(call.ArgumentsJson)})[/]");
                            }
                            break;

                        case AgentStreamChunk.ToolResult r:
                            var color = r.IsSuccess ? "grey" : "red";
                            lock (ConsoleGate.Sync)
                            {
                                if (!contentStarted)
                                {
                                    contentStarted = true;
                                    if (hadReasoning)
                                        AnsiConsole.MarkupLine($"[rgb(120,120,140)]🧠 思考已隐藏 ({reasoning.Length} 字,输入 /reason 查看)[/]");
                                }
                                //工具调用结果暂时不显示到UI上面
                                //AnsiConsole.MarkupLine($"[{color}][[工具结果]] {Markup.Escape(r.ToolName)} => {Markup.Escape(r.ResultText)} (成功={r.IsSuccess})[/]");
                            }
                            break;

                        case AgentStreamChunk.Usage u:
                            inTok = u.InputTokens;
                            outTok = u.OutputTokens;
                            total_token=u.total_tokens;
                            hadUsage = true;
                            break;

                        case AgentStreamChunk.AutoRetry ar:
                            // 渲染层插一条"正在重试"状态条,让用户知道为啥这条响应比平时慢、为啥有两次 ToolCall/ToolResult 对
                            //   浅紫色 + emoji 让它跟普通 text/result 在视觉上明显区分
                            //   Spectre.Console 的 Markup 把 [...] 当成样式/颜色标签解析 —— "Auto-Retry" 里有 -
                            //   跟 rgb(...) 颜色语法冲突 → 抛 InvalidOperationException("Could not find color")
                            //   修法:把 "[Auto-Retry]" 当成 literal 字符串字面量输出(用 [[ ]] 转义)或者
                            //   用 rgb 颜色 + Emoji 后只输出 literal 文本(不要 [Auto-Retry] 这种语法)。
                            //   这里选最简方案:去掉 [Auto-Retry] 字面 label,改用 emoji + 一句中文短文。
                            lock (ConsoleGate.Sync)
                            {
                                AnsiConsole.MarkupLine($"[rgb(180,140,220)]🔁 Auto-Retry: {Markup.Escape(ar.Reason)}[/]");
                            }
                            break;

                        case AgentStreamChunk.InputRequest req:
                            // Phase 5:ToolApprovalAgent 拦到的待审批 chunk -- 渲染审批卡片
                            //   流会在这里结束(无 TurnComplete);调用方 ChatLoop 看到 HasPendingInputRequest
                            //   会再调 ReadApprovalAsync 让用户拍板,然后 ContinueAsync 恢复流
                            RenderApprovalCard(req);
                            lock (_pendingLock)
                            {
                                _lastPendingRequest = req;
                            }
                            break;

                        case AgentStreamChunk.TurnComplete:
                            break;
                    }
                }
            }
            finally
            {
                // finally 保证即使流抛异常,也能打印 token 汇总,避免用户看不到消耗
                _lastHadReasoning = hadReasoning;
                _lastReasoning = hadReasoning ? reasoning.ToString() : null;

                lock (ConsoleGate.Sync)
                {
                    if (hadUsage && (inTok > 0 || outTok > 0))
                        AnsiConsole.MarkupLine($"[grey]tokens: in {inTok} / out {outTok}[/]");
                    AnsiConsole.WriteLine();
                }
            }
        }

        /// <summary>
        /// 渲染 InputRequest 审批卡片 -- Phase 5。
        /// 把工具名 + 参数 + RequestId 显示成卡片,让用户拍板。
        /// 实际的 y/n 读取在 ReadApprovalAsync 里完成(避免重复 prompt)。
        /// </summary>
        public virtual void RenderApprovalCard(AgentStreamChunk.InputRequest req)
        {
            lock (ConsoleGate.Sync)
            {
                var argsPreview = req.ArgsJson.Length > 200
                    ? req.ArgsJson[..200] + "..."
                    : req.ArgsJson;
                AnsiConsole.MarkupLine($"[yellow]🔍 待审批: {Markup.Escape(req.ToolName)}[/]");
                AnsiConsole.MarkupLine($"[grey]参数: {Markup.Escape(argsPreview)}[/]");
                if (!string.IsNullOrEmpty(req.PromptText))
                {
                    AnsiConsole.MarkupLine($"[grey]提示: {Markup.Escape(req.PromptText)}[/]");
                }
            }
        }

        /// <summary>
        /// 读取用户审批响应(4 选项)。返回 MAF AIContent 子类:
        ///   - Approve / Deny              -> ToolApprovalResponseContent(单次决策)
        ///   - Always approve (any args)    -> AlwaysApproveToolApprovalResponseContent(以后同工具都放行)
        ///   - Always approve (these args)  -> AlwaysApproveToolApprovalResponseContent(以后同工具同参数都放行)
        /// MAF ToolApprovalAgent 收到 AlwaysApprove 后会自动把规则写入 ToolApprovalState.Rules,
        /// 随 session 自动持久化(/save + /resume 后 standing rule 仍生效)。
        /// Phase 5 y/n 升级 Phase 7B。
        /// </summary>
        public virtual async Task<AIContent> ReadApprovalAsync(
            AgentStreamChunk.InputRequest req,
            CancellationToken ct = default)
        {
            var choice = await Task.Run(() => AnsiConsole.Prompt(
                new SelectionPrompt<string>()
                    .Title("[bold]是否批准此工具调用?[/]")
                    .AddChoices(new[]
                    {
                        "y - 批准(仅本次)",
                        "a - 以后都批准(任意参数)",
                        "A - 以后都批准(相同参数)",
                        "n - 拒绝",
                    })
            ), ct).ConfigureAwait(false);

            // 用 InputRequest.Source(MAF 原始 ToolApprovalRequestContent)调对应扩展方法
            //   它们会拷贝 ToolCall 到 response,这是 ToolApprovalAgent 重新走 AutoApprovalRule 时需要的字段
            return choice[0] switch
            {
                'y' => req.Source.CreateResponse(approved: true, reason: null),
                'a' => req.Source.CreateAlwaysApproveToolResponse(),
                'A' => req.Source.CreateAlwaysApproveToolWithArgumentsResponse(),
                _ => req.Source.CreateResponse(approved: false, reason: "user denied"),
            };
        }

        /// <summary>
        /// 取出最近一次渲染的 InputRequest chunk(由 RenderStreamingAsync 缓存)。
        /// 流以 InputRequest 结束时挂起,ChatLoop 在 HasPendingInputRequest 后调这个拿到 req。
        /// </summary>
        public virtual Task<AgentStreamChunk.InputRequest?> GetLastPendingInputRequestAsync(CancellationToken ct = default)
        {
            lock (_pendingLock)
            {
                return Task.FromResult(_lastPendingRequest);
            }
        }

        public virtual void RenderLastReasoning()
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

        public virtual void RenderError(string message)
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
        public virtual void RenderGoodbye()
        {
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[mediumpurple]再见![/]");
        }
        public virtual void RenderSystemInfo(string message)
        {
            lock (ConsoleGate.Sync)
                AnsiConsole.MarkupLine("[grey]{0}[/]", Markup.Escape(message));
        }

        /// <summary>
        /// Phase 6:渲染 wakeup/cron fire 横幅 -- 在用户输入提示之前展示。
        /// kind="wakeup" -> "⏰ wakeup-fired: <prompt>",kind="cron" -> "🔥 cron-fired: <prompt>"。
        /// 长 prompt 截断到 200 字符避免撑爆终端;Markup.Escape 防 prompt 里的 [ / ] 被 Spectre 当样式标签。
        /// virtual -- TestChatDisplay 可 override 把输出拦到内存列表,避免污染测试控制台。
        /// </summary>
        public virtual void RenderWakeupFireBanner(string prompt, string kind)
        {
            var header = kind == "cron" ? "🔥 cron-fired" : "⏰ wakeup-fired";
            var preview = prompt.Length > 200 ? prompt[..200] + "..." : prompt;
            lock (ConsoleGate.Sync)
            {
                AnsiConsole.MarkupLine($"[bold rgb(215,153,33)]{header}[/]: [white]{Markup.Escape(preview)}[/]");
                AnsiConsole.WriteLine();
            }
        }

        // /tools [filter] —— filter 为空列全部;非空按工具名子串过滤(大小写不敏感)
        //   maxRows:超过则截断,末尾打 footer("显示 N/M 个工具")—— 防 MCP 加载 100+ 工具刷屏
        //   showDescription:false 时只列工具名(更紧凑)
        public virtual void RenderTools(IReadOnlyList<AIFunction> tools, string? filter, int maxRows, bool showDescription)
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
        public virtual void RenderToolDetail(AIFunction tool)
        {
            lock (ConsoleGate.Sync)
            {
                AnsiConsole.MarkupLine("[bold]{0}[/]", Markup.Escape(tool.Name));
                AnsiConsole.MarkupLine("[grey]{0}[/]", Markup.Escape(tool.Description ?? "(无描述)"));
                // JsonSchema 缩进打印:ValueKind 为 Undefined 说明工具没声明入参
                if (tool.JsonSchema.ValueKind != System.Text.Json.JsonValueKind.Undefined)
                {
                    var schema = JsonSerializer.Serialize(
                        tool.JsonSchema,
                        new JsonSerializerOptions
                        {
                            WriteIndented = true,
                            // 工具 schema 描述里可能含中文示例(LLM 提供给用户看的) -- 不写 \uXXXX
                            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
                        });
                    AnsiConsole.WriteLine();
                    AnsiConsole.MarkupLine("[grey]入参:[/]");
                    AnsiConsole.Write(new Text(schema));
                    AnsiConsole.WriteLine();
                }
            }
        }
    }
}
