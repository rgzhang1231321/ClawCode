using ClawCode.Agents.Subagent;
using ClawCode.Core.Observability;
using ClawCode.Core.Subagent;
using Microsoft.Extensions.AI;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// Subagent 工具 —— 主 agent 用来"调一个隔离子 agent"的入口。
    /// 主 agent 传 description(日志/UI 显示用) + prompt(子 agent 收到的完整指令),
    /// 我们构造一个只读子 agent 跑 prompt,把结果拼成字符串返回。
    /// </summary>
    /// <remarks>
    /// 工具名 = "Subagent" —— 走 M.E.AI 命名约定:AIFunctionFactory.Create 绑定到实例方法时,
    ///   工具名取方法名去 "Async" 后缀(我们的方法名是 RunSubagentAsync → "Subagent" 是错误!)。
    ///   实际:看 Phase 19 WriteFileTool 行为,M.E.AI 默认用方法名作工具名 —— "RunSubagentAsync" 去掉 Async 后缀就是 "RunSubagent"。
    ///   但**用户要求**工具名是 "Subagent"(跟 Claude Code 工具约定一致),所以显式传 name: "Subagent" 给 AIFunctionFactory.Create。
    ///   不传 name → 默认是 "RunSubagent" (去 Async 后缀) —— 这会让 LLM 看不到 Subagent 工具。
    ///
    /// 不在 Core 依赖:
    ///   SubagentTool 引用 SubagentFactory(Agents),引用 Core.Subagent(只用 ISubagentHandle/SubagentResult)
    ///   Core 项目不知道 SubagentFactory 存在 —— 边界清晰。
    ///   TUI 装配 SubagentFactory + SubagentTool 一起(Program.cs),把它们注入到主 agent 的 allTools。
    ///
    /// 返回格式:
    ///   始终以 "[Subagent: {description}]\n[Iterations: {N}, Elapsed: {Xms}]\n\n{digest}" 形式返回
    ///   让主 agent 看到就知道"这是子 agent 的报告",并能从中提取 (N, Xms) 做"这次花了多少代价"的判断
    ///   失败时 digest 已经是 "[Subagent failed: ...]" / "[Subagent cancelled ...]" / "[Subagent timed out ...]" 形式
    ///
    /// Trace 事件:
    ///   在子 agent 启动/结束 publish ToolInvoking/ToolCompleted(由 SubagentHandle 内部发)。
    ///   SubagentTool 这里**不再**重复发(避免双 trace),只把 trace 传给 handle 构造。
    /// </remarks>
    public sealed class SubagentTool
    {
        private readonly SubagentFactory _factory;
        private readonly TimeSpan? _defaultTimeout;
        // Phase 1(async upgrade):workspaceRoot 透传 -- 之前硬编码 string.Empty,子 agent 没绑工作区,
        //   ReadFile 越界检测失效。SubagentFactory 早已支持 config.WorkspaceRoot,只缺 tool 透传。
        private readonly string? _workspaceRoot;

        public SubagentTool(SubagentFactory factory, TimeSpan? defaultTimeout = null, string? workspaceRoot = null)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _defaultTimeout = defaultTimeout;
            _workspaceRoot = workspaceRoot;
        }

        /// <summary>
        /// 注册为 M.E.AI 工具的工厂方法。供 Program.cs / 测试用。
        /// 显式传 name="Subagent" —— 跟 Claude Code 工具约定一致(LLM 看到的是 Subagent 工具)。
        /// </summary>
        public static AIFunction Create(SubagentFactory factory, TimeSpan? defaultTimeout = null, string? workspaceRoot = null)
        {
            return AIFunctionFactory.Create(
                new SubagentTool(factory, defaultTimeout, workspaceRoot).RunSubagentAsync,
                name: "Subagent",
                description: "Spawn an isolated read-only subagent to investigate something and return a digest. " +
                    "The subagent can ONLY use ReadFile / Glob / Grep / Explore tools — it cannot modify files, " +
                    "run shell commands, or call the network. Use this for delegating read-only investigations " +
                    "(e.g. 'summarize the contents of file X', 'find all callers of Y', 'scan the project for TODO comments'). " +
                    "Returns a structured digest plus iteration count and elapsed time. The subagent runs in a fresh " +
                    "session with its own budget and won't pollute your main context with intermediate tool output.");
        }

        [Description("Spawn an isolated read-only subagent to investigate something and return its digest. " +
            "Use for delegating read-only lookups (file reads, pattern searches, AST exploration) so the main context stays clean. " +
            "The subagent cannot modify files or run shell commands.")]
        public async Task<string> RunSubagentAsync(
            [Description("Short description of what the subagent should investigate. Used for logging/UI display only — does NOT need to be a full instruction.")]
            string description,
            [Description("The full, self-contained prompt for the subagent. Include all context it needs (file paths, patterns, what to look for, what format to return). The subagent has no access to your conversation history.")]
            string prompt,
            CancellationToken cancellationToken = default)
        {
            // 参数兜底:让 LLM 看到明确报错而不是无意义的子 agent 调用
            if (string.IsNullOrWhiteSpace(description))
            {
                return "[Error] Subagent requires a non-empty 'description' argument.";
            }
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return "[Error] Subagent requires a non-empty 'prompt' argument.";
            }

            var sw = Stopwatch.StartNew();
            try
            {
                // 每次新 handle(SubagentFactory.CreateReadOnlySubagent 内部已经独立构造 ChatClientAgent + session)
                //   Phase 1(async upgrade):workspaceRoot 从 ctor 透传过来,子 agent ReadFile 越界检测生效
                //   之前硬编码 string.Empty 是个 pre-existing bug,顺手修了
                //   MemoryStore 仍不传(子 agent 不挂 memory index -- 跟 Phase 18 简化版一致)
                var config = new SubagentConfig(
                    WorkspaceRoot: _workspaceRoot ?? string.Empty,
                    MaxIterations: SubagentFactory.DefaultMaxIterations,
                    Timeout: _defaultTimeout);

                var handle = _factory.CreateReadOnlySubagent(config);
                var result = await handle.RunAsync(prompt, cancellationToken).ConfigureAwait(false);
                sw.Stop();

                // 拼"可读报告" —— 让主 agent 一眼看到"这是子 agent 的报告"+ 元数据 + digest
                //   失败时 digest 已经含 [Subagent failed: ...] / [Subagent cancelled ...] / [Subagent timed out ...] 占位
                //   Success=false 时不再 yield Iterations(没有意义)
                var header = result.Success
                    ? $"[Subagent: {description}]\n[Iterations: {result.Iterations}, Elapsed: {(int)result.Elapsed.TotalMilliseconds}ms]"
                    : $"[Subagent: {description}] [Failed] [Elapsed: {(int)result.Elapsed.TotalMilliseconds}ms]";
                return $"{header}\n\n{result.Digest}";
            }
            catch (Exception ex)
            {
                // 兜底:连 handle 都没造出来就异常(不该发生)—— 包成 Error 字符串
                sw.Stop();
                return $"[Error] Subagent tool failed: {ex.GetType().Name}: {ex.Message}";
            }
        }
    }
}
