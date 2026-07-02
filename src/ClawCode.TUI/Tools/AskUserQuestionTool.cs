using System.ComponentModel;
using ClawCode.TUI.Rendering;
using Spectre.Console;

namespace ClawCode.TUI.Tools
{
    /// <remarks>
    /// LLM 可调工具:让模型在拿不准时把决策权交回用户,而不是自己瞎猜。
    ///   典型场景:歧义澄清("你指的是哪个文件?")、方案选择("用 A 还是 B?")。
    /// 为什么放 TUI 而不是 Agents:它天然依赖控制台交互(SelectionPrompt),
    ///   Agents 层要保持 provider-agnostic(只认 IChatClient 抽象),不能引入 console 依赖。
    ///   Gateway 已被排除,TUI 是唯一 host,交互工具落在这里最干净。
    /// </remarks>
    public sealed class AskUserQuestionTool
    {
        // LLM 期望的选项 schema:每项是 { content: 显示文本 } 的对象
        //   不是裸 string[] —— Claude 系 LLM 按 Claude 原生 AskUserQuestion 的格式调用,
        //   之前用 string[] 时反序列化时拿到 {content:"..."} 转 string 报
        //   "The JSON value could not be converted to System.String. Path: $[0]"
        public sealed record Option(string Content);

        [Description("Ask the user a question and let them pick exactly one option from a list. " +
            "Use this when you are uncertain and need the user to decide or clarify ambiguity, " +
            "instead of guessing. Returns the exact text of the option the user selected.")]
        public async Task<string> AskUserQuestionAsync(
            [Description("The question to show the user.")]
            string question,
            [Description("The list of options the user can choose from. " +
                "Each option MUST be an object with a 'content' field, e.g. " +
                "[{\"content\": \"Option A\"}, {\"content\": \"Option B\"}]. " +
                "Provide at least 2 distinct options.")]
            Option[] options,
            CancellationToken cancellationToken = default)
        {
            // 参数兜底:LLM 可能传空/单选 —— 直接把要求回给它,别弹一个没得选的 prompt
            if (options is null || options.Length == 0)
            {
                return "ERROR: no options provided. Call AskUserQuestion again with at least 2 options, " +
                       "each as {\"content\": \"option text\"}.";
            }
            if (string.IsNullOrWhiteSpace(question))
            {
                question = "请选择:";
            }

            // 从结构化 Option 里提取 Content 作为 SelectionPrompt 的可选项
            //   Content 为空 → 用占位符(Spectre SelectionPrompt 拒绝 null/空串)
            //   不过滤:就算 LLM 传空选项也照样显示,让用户能看到"这一项是空的"
            var displayTexts = options.Select(o =>
                string.IsNullOrWhiteSpace(o?.Content) ? "(empty option)" : o!.Content).ToList();

            // SelectionPrompt 自己接管控制台做 live 渲染 —— 用 ShowAsync 走原生 ct(Ctrl+C 能打断)
            //   不套 ConsoleGate.Sync:同步锁不能跨 await;且工具执行期 stream 已暂停、trace panel 默认不打印,
            //   不存在跟其他输出交错的问题
            // UseConverter 里 Markup.Escape:选项文本可能含 '[' 之类 Spectre 标记字符,不转义会抛 FormatException
            //   转义只作用于"显示",AddChoices 存的是原始串,返回给 LLM 的也是原始串
            var prompt = new SelectionPrompt<string>()
                .Title(Markup.Escape(question))
                .PageSize(Math.Max(3, Math.Min(displayTexts.Count, 10)))
                .AddChoices(displayTexts)
                .UseConverter(Markup.Escape);

            try
            {
                var choice = await prompt.ShowAsync(AnsiConsole.Console, cancellationToken).ConfigureAwait(false);
                lock (ConsoleGate.Sync)
                {
                    AnsiConsole.MarkupLine("[grey]› 已选择:[/] {0}", Markup.Escape(choice));
                }
                return choice;
            }
            catch (OperationCanceledException)
            {
                // 用户 Ctrl+C 中断选择 —— 告诉 LLM 没拿到答案,让它别把空当成有效选择
                return "ERROR: user cancelled the selection without choosing.";
            }
        }
    }
}
