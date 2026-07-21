using ClawCode.Agents.Scheduling;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using ClawCode.Core.Security;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 默认工具集 —— Phase 5 文件工具 + Phase 6 shell 工具的"收口注册"。
    /// 两个独立工厂方法,刻意拆开:
    ///   - CreateFileToolSet:5 个文件工具(Read/Write/Edit/Glob/Grep)
    ///   - CreateShellToolSet:1 个 shell 工具(Bash)
    /// </summary>
    /// <remarks>
    /// 为什么拆成两个工厂(不混在一个数组里):
    ///   1) Gateway 默认不暴露 exec(Phase 12 接入 HTTP/SSE 时,sandbox 没就绪就别开 shell)
    ///   2) shell 工具不走文件工具的 approval 包装,有自己的 permission policy 流
    ///   3) 测试可以 mock 一边不影响另一边
    ///   4) 配置驱动时(Phase 9 appsettings.json)可以单独开/关其中一组
    ///
    /// 调用方按需 concat 两者(本项目 TUI 都开,生产 Gateway 可能只开文件集)
    ///
    /// Phase X 起,CreateFileToolSet 也接收 ICommandPermissionPolicy:
    ///   - Write / Edit 拿 policy hook(读/glob/grep 默认不接 policy,跟 Bash/PowerShell 同款)
    ///   - 只有 policy.Allow 才直通,policy.Deny 直接 [Blocked],policy.Ask 走 approval
    ///   - 配置跟 shell 共用一份(Tools.Allow / Tools.Deny),用户写 "Write(/etc/**)" 这样的规则
    /// </remarks>
    public static class DefaultTools
    {
        /// <summary>
        /// 5 个文件工具(Read/Write/Edit/Glob/Grep),共享 workspaceRoot/approval/strictMode/permissions/sensitivePaths。
        /// Phase X 起,Write/Edit 接收 permissions 做 policy hook(Read/Glob/Grep 默认不接,跟 Bash 同款)。
        /// 5 个工具都接收 sensitivePaths 做 content-based 路径检查(无论越界与否,命中 SSH key/.env/id_rsa 等仍走审批)。
        /// </summary>
        public static AIFunction[] CreateFileToolSet(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            SensitivePathMatcher? sensitivePaths = null,
            PlanModeState? planMode = null)
        {
            return new AIFunction[]
            {
                AIFunctionFactory.Create(new ReadFileTool(workspaceRoot, approval, strictMode, sensitivePaths).ReadFileAsync, name: "Read"),
                // Phase 6:Write/Edit 工具显式传 name="Write"/"Edit" -- 跟 policy 规则字符串("Write(/etc/**)")
                //   和 docs 对齐,不让 AIFunctionFactory 用方法名 "WriteFile"/"EditFile"(那是 C# 命名,不是用户认知)
                //   policy.Evaluate(toolName, ...) 拿到的 toolName 必须跟用户配的 rule 一致才能命中
                AIFunctionFactory.Create(new WriteFileTool(workspaceRoot, approval, strictMode, permissions, sensitivePaths, planMode).WriteFileAsync, name: "Write"),
                AIFunctionFactory.Create(new EditFileTool(workspaceRoot, approval, strictMode, permissions, sensitivePaths, planMode).EditFileAsync, name: "Edit"),
                AIFunctionFactory.Create(new GlobTool(workspaceRoot, approval, strictMode, sensitivePaths).GlobAsync),
                AIFunctionFactory.Create(new GrepTool(workspaceRoot, approval, strictMode, sensitivePaths).GrepAsync),
            };
        }

        /// <summary>
        /// 1 个 shell 工具(Bash),共享 workspaceRoot/approval/strictMode,自带 permissions/runner。
        /// </summary>
        public static AIFunction[] CreateShellToolSet(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            IProcessRunner? runner = null,
            PlanModeState? planMode = null)
        {
            var tools = new List<AIFunction>
            {
                AIFunctionFactory.Create(
                    new BashTool(workspaceRoot, approval, strictMode, permissions, runner, planMode: planMode).BashAsync),
            };

            // PowerShell 仅 Windows 启用 -- 作为 Windows 平台主 shell(非 Windows 不注册,LLM 走 Bash)
            //   工具描述里也写明"Windows primary shell",让 LLM 在 Windows 上优先选 PowerShell
            if (OperatingSystem.IsWindows())
            {
                tools.Add(AIFunctionFactory.Create(
                    new PowerShellTool(workspaceRoot, approval, strictMode, permissions, runner, planMode: planMode).PowerShellAsync));
            }

            return tools.ToArray();
        }

        /// <summary>
        /// Phase 5:调度子系统工具集 —— 5 个调度类工具(CronCreate / CronDelete / CronList /
        ///   ScheduleWakeup / Monitor),共享同一份 <see cref="SchedulingRegistry"/>。
        /// 所有工具都委托 registry 完成 add/remove/list;权限检查在工具内部用 permissions.Evaluate
        ///   拦截(跟 BashTool / WriteTool 同款),与 AgentFactory.WrapApprovalRequiredTools
        ///   是双层冗余 —— ToolApprovalAgent 拦一遍,工具构造器再拦一遍。
        ///
        /// 顺序刻意: CronCreate / CronDelete / CronList 在前(cron 管理层),
        ///   ScheduleWakeup 居中(one-shot 任务),Monitor 在后(长跑命令,可能挂几分钟)。
        /// 顺序不影响 LLM 选择,只影响 AIFunctionFactory 内部 name 解析和 trace 日志的可读性。
        ///
        /// 注册策略(参照 <see cref="CreateShellToolSet"/>):
        ///   - registry 必填,负责持有 cron/wakeup/monitor 任务表
        ///   - config 必填(Monitor 需要 SchedulingConfig.DefaultMonitorTimeoutMs / MaxMonitorDurationMs;
        ///     Phase 9 起 CronCreate / ScheduleWakeup 也接收 config,空 timezone 时 fallback 到 config.DefaultTimezone)
        ///   - permissions 可空 —— null 时跳过工具内部 policy hook,完全依赖 ToolApprovalAgent 拦截
        ///
        /// Phase 7 起:调度子系统使用独立的 Scheduling.Allow / Scheduling.Deny policy(由 AgentHost.BuildAsync 构造并传入),
        ///   不再复用 Tools.Allow / Tools.Deny。
        /// </summary>
        public static AIFunction[] CreateSchedulingToolSet(
            SchedulingRegistry registry,
            SchedulingConfig config,
            ICommandPermissionPolicy? permissions = null)
        {
            if (registry is null) throw new ArgumentNullException(nameof(registry));
            if (config is null) throw new ArgumentNullException(nameof(config));

            return new AIFunction[]
            {
                CronCreateTool.Create(registry, config, permissions),
                CronDeleteTool.Create(registry),
                CronListTool.Create(registry),
                ScheduleWakeupTool.Create(registry, config, permissions),
                MonitorTool.Create(registry, config, permissions),
            };
        }

        /// <summary>
        /// Web 工具集:WebFetch 无 key 恒注册,WebSearch 仅在 provider+key 都配齐时才注册
        ///   没配就跳过注册 —— 不给 LLM 暴露一个"调了必报错"的工具(防安慰剂)
        /// 返回数组包含 1 或 2 个工具,调用方无脑 AddRange 即可
        /// </summary>
        /// <param name="http">共享 HttpClient —— 工厂外 new 一次传入,避免每次 new HttpClient 耗尽 socket</param>
        /// <param name="summarizer">二次摘要器(用 FastModel/Model 建);null = 不摘要,工具直接回原始内容</param>
        /// <param name="searchProviderName">留空 = 不注册 WebSearch。可选:"bocha"</param>
        /// <param name="searchApiKey">key 留空 = 不注册 WebSearch</param>
        /// <param name="searchEndpoint">provider 端点,留空走 provider 默认</param>
        /// <param name="maxContentLength">搜索结果/抓取正文的截断阈值</param>
        public static AIFunction[] CreateWebToolSet(
            HttpClient http,
            WebContentSummarizer? summarizer = null,
            string searchProviderName = "",
            string searchApiKey = "",
            string searchEndpoint = "",
            int maxContentLength = 100_000)
        {
            if (http is null) throw new ArgumentNullException(nameof(http));

            var tools = new List<AIFunction>
            {
                // WebFetch 永远在(无 key 也能跑,只用得起公网 + 不需要鉴权)
                AIFunctionFactory.Create(new WebFetchTool(http, maxContentLength, summarizer).WebFetchAsync)
            };

            // WebSearch 条件注册:provider + key 都有才挂,跟防"调了必失败"的安慰剂
            if (!string.IsNullOrWhiteSpace(searchProviderName) && !string.IsNullOrWhiteSpace(searchApiKey))
            {
                ISearchProvider? provider = searchProviderName.Trim().ToLowerInvariant() switch
                {
                    "bocha" => new BochaSearchProvider(http, searchApiKey, searchEndpoint),
                    // 留扩展点:Tavily / Brave / Serper 之后按相同 contract 实现
                    _ => null
                };
                if (provider is not null)
                {
                    tools.Add(AIFunctionFactory.Create(
                        new WebSearchTool(provider, maxContentLength, summarizer).WebSearchAsync));
                }
                else
                {
                    // 配了 provider 名但 factory 不识别 → 显式 stderr 提示
                    Console.Error.WriteLine(
                        $"[Web] SearchProvider '{searchProviderName}' 未识别,WebSearch 工具不注册(支持: bocha)");
                }
            }
            return tools.ToArray();
        }

        /// <summary>
        /// smart-explore 工具(Phase 19):用 tree-sitter 看 C# 文件结构,省 LLM context。
        /// 4 个 action:outline / class / function / references
        /// 走 ReadFileTool 同款模板:workspaceRoot/approval/strictMode/sensitivePaths
        ///   越界读不审批(strictMode 仍可被 SensitivePathMatcher 利用)
        /// </summary>
        public static AIFunction CreateExploreTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            SensitivePathMatcher? sensitivePaths = null)
        {
            return AIFunctionFactory.Create(
                new ExploreTool(workspaceRoot, approval, strictMode, sensitivePaths).ExploreAsync);
        }

        /// <summary>
        /// NotebookEdit 工具(Phase X+:对齐 Claude Code NotebookEdit)
        ///   6 参数对齐 WriteFileTool/EditFileTool,工厂返回单 tool
        ///   name 显式 "NotebookEdit" —— 让 policy rule 字符串("NotebookEdit(/path/**)")能命中
        ///   调用方需在 AgentHost 层做"工作区根目录有 .ipynb 才挂"的条件判断(本工厂不做)
        /// </summary>
        public static AIFunction CreateNotebookEditTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            SensitivePathMatcher? sensitivePaths = null,
            PlanModeState? planMode = null)
        {
            return AIFunctionFactory.Create(
                new NotebookEditTool(workspaceRoot, approval, strictMode, permissions, sensitivePaths, planMode).NotebookEditAsync,
                name: "NotebookEdit");
        }

        /// <summary>
        /// 只读工具集(Phase 18 Subagent 用)—— 显式只列 ReadFileTool / GlobTool / GrepTool / ExploreTool。
        /// 严格白名单,绝不包含 WriteFile/EditFile/Bash/PowerShell/RunScript。
        ///
        /// 跟 <see cref="CreateFileToolSet"/> 的关键区别:
        ///   - CreateFileToolSet = 5 个工具(Read/Write/Edit/Glob/Grep),给主 agent 用
        ///   - CreateReadOnlyToolSet = 4 个工具(Read/Glob/Grep/Explore),给子 agent 用
        ///   两个独立工厂(不共用代码)是有意的:防止子 agent 配置改动意外引入写工具,
        ///   也防止主 agent 以后加写工具时,子 agent 跟着泄露。
        ///
        /// 参数:
        ///   - workspaceRoot:ReadFile 越界判断用
        ///   - approval:敏感路径(SSH key / .env 等)命中时调
        ///   - sensitivePaths:content-based 探测,跟 Read/Glob/Grep 同款
        ///   - includeExplore:默认 true(Phase 19 探索工具),测试可关掉
        /// </summary>
        public static IReadOnlyList<AIFunction> CreateReadOnlyToolSet(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            SensitivePathMatcher? sensitivePaths = null,
            bool includeExplore = true)
        {
            var tools = new List<AIFunction>
            {
                // ReadFileTool 永远在(子 agent 的核心工具)
                AIFunctionFactory.Create(new ReadFileTool(workspaceRoot, approval, strictMode, sensitivePaths).ReadFileAsync, name: "Read"),
                // GlobTool 跟 Read 同模板:strictMode/sensitivePaths
                AIFunctionFactory.Create(new GlobTool(workspaceRoot, approval, strictMode, sensitivePaths).GlobAsync),
                // GrepTool 跟 Read 同模板
                AIFunctionFactory.Create(new GrepTool(workspaceRoot, approval, strictMode, sensitivePaths).GrepAsync),
            };
            if (includeExplore)
            {
                tools.Add(CreateExploreTool(workspaceRoot, approval, strictMode, sensitivePaths));
            }
            return tools;
        }
    }
}
