using ClawCode.Core.Models;

namespace ClawCode.Host.Configuration
{
    // 四段式配置,跟 ~/.clawcode/appsettings.json 的 4 个 section 一一对应
    // 每个字段都有内建默认值,所以 appsettings 或 env var 都不配时还能跑(但 ApiKey 空会启动时提示)
    //
    // Phase 2:从 ClawCode.TUI.Configuration 迁到 ClawCode.Host.Configuration
    //   Host 装配层需要直接读 appConfig.Tools / appConfig.LLM 等字段构造工具集
    public sealed record AppConfig
    {
        public LLMConfig LLM { get; init; } = new();
        public WorkspaceConfig Workspace { get; init; } = new();
        public ToolsConfig Tools { get; init; } = new();
        public SessionConfig Session { get; init; } = new();
        public WebConfig Web { get; init; } = new();
        public SkillsConfig Skills { get; init; } = new();
        public DebugConfig Debug { get; init; } = new();
        // Phase 1 调度子系统:CronCreate/CronDelete/CronList/ScheduleWakeup/Monitor 共享配置
        //   Enabled = false 时整个调度子系统不挂载(连工具都不注册)
        //   MaxJobs 限 32(保守值,防止 LLM 失控刷出几千个 cron 把磁盘和 CPU 占爆)
        //   PersistJobs = true 时序列化到 CronPersistFile,重启后恢复
        //   CronPersistFile 留空 -> ~/.clawcode/cron-jobs.json(由 AgentHost 装配层解析)
        //   一律 UTC 存储,展示时按 Timezone 字段转换(参见 CronExpression/CronJob)
        public SchedulingConfig Scheduling { get; init; } = new();
        // Phase 1.4:Workflow 配置 —— 命名 agent 列表 + maxConcurrent + defaultTimeout。
        //   命名 agent 注册到 NamedAgentRegistry(单例),由 Workflow 和 Phase 2 Team 共享。
        public WorkflowOptions Workflow { get; init; } = new();
        // Phase 2.5:Team 配置 —— 只承载 timeout / 并发上限等 team 特有 config。
        //   命名 agent 字典不在这里重复定义,统一在 Workflow.Agents(plan §2.5 + §1.5)。
        public TeamOptions Team { get; init; } = new();
        // McpServers 用 Dictionary<string, McpServerConfig> 而不是 List:
        //   JSON 形态 {"name": {...}} 是 dict,key 就是 server 名字(贴 Claude Desktop 标准)
        public Dictionary<string, McpServerConfig> McpServers { get; init; } = new();
        // Phase 20:会话历史压缩策略。字符串而不是 enum —— 跟 ConfigurationKeyName
        //   模式对齐(appsettings.json 写字符串,ConfigurationBuilder 反射绑定)
        //   合法值: "off" | "truncate" | "llm"
        //   解析失败 → 降级到 "truncate"(走 TruncatingChatReducer,行为最稳)
        public string Summarization { get; init; } = "llm";
        // Phase 22:Llm 档按 token 触发压缩的阈值。null = 走原 keepLastN 消息数触发,
        //   非 null = 非系统消息 token 数 > MaxToken_Compact 时触发压缩。
        //   默认 30000(直接启用 token 触发,大多数 LLM context window 128k,30k 阈值合理)
        //   注意:这是 breaking change —— 已选 Llm 档的用户行为从消息数触发变成 token 触发
        public int? MaxToken_Compact { get; init; } = 600000;
    }

    public sealed record LLMConfig
    {
        // ApiKey:不设默认值(空字符串),由 Bootstrapper 启动时验证,空则提示用户
        public string ApiKey { get; init; } = "";
        // Endpoint:OpenAI 兼容 endpoint 的通用默认;Azure OpenAI / Ollama 用户需改
        public string Endpoint { get; init; } = "https://api.openai.com/v1";
        public string Model { get; init; } = "";
        // FastModel:便宜/快的模型,专供 Web 工具二次摘要(把长正文/搜索结果蒸馏掉,省主模型 context)
        //   留空 → 降级用 Model(同一个模型也能摘要,只是不省钱)
        //   跟 Model 共用同一 Endpoint + ApiKey(OpenAI 协议下只是 model 名不同)
        public string FastModel { get; init; } = "";

        /// <summary>
        /// LLM 请求失败重试配置。默认 5 次重试 + 指数退避 + jitter。
        /// null = 用 <see cref="LlmRetryConfig"/> 默认值。配置段 "LLM:Retry"。
        /// </summary>
        public LlmRetryConfig? Retry { get; init; } = new();
    }

    public sealed record WorkspaceConfig
    {
        // Root:空字符串,让 Bootstrapper 解析后再决定回退到 CurrentDirectory
        public string Root { get; init; } = "";
        // StrictMode:false 意味着越界"问用户",true 是"直接抛"(Gateway 安全场景)
        public bool StrictMode { get; init; } = false;
    }

    // 开发/调试开关 —— 控制框架内部细节回灌给 LLM 的开关
    //   IncludeDetailedErrors:工具异常时把 stack trace / 内部路径喂给 LLM
    //     true = 开发期调试方便(LLM 看到详细错误能更好诊断)
    //     false = 生产安全(只回简短错误,防泄漏内部结构/路径)
    //     对应 UseFunctionInvocation.IncludeDetailedErrors
    public sealed record DebugConfig
    {
        // 默认 false:绝对不要在用户没主动打开的情况下把内部细节喂给 LLM
        public bool IncludeDetailedErrors { get; init; } = false;
    }

    public sealed record ToolsConfig
    {
        // Allow/Deny 规则格式 "ToolName(pattern)"
        // 默认空列表 —— 如果 appsettings 和 env var 都没配,所有工具行为都走 Ask(由 AllowAllPolicy 兜底)
        public List<string> Allow { get; init; } = new();
        public List<string> Deny { get; init; } = new();

        /// <summary>
        /// 额外敏感路径 pattern(glob 风格),与 <see cref="ClawCode.Core.Security.SensitivePathMatcher.DefaultPatterns"/> 取并集。
        /// 命中时无论是否越界,文件工具都会走 approval(写更敏感,严格模式直接抛)。
        /// 留空 = 只用默认列表(SSH key / AWS / .env / id_rsa 等)。
        /// </summary>
        public List<string> SecuritySensitivePatterns { get; init; } = new();

        /// <summary>
        /// RunScript 工具配置:解释器白名单 + 超时 + 预览行数。
        /// 对应 appsettings.json 的 "Tools:RunScript" 节。
        /// </summary>
        public RunScriptConfig RunScript { get; init; } = new();

        // /tools 列表最大行数,超过则截断并在末尾显示 "显示 N/M 个工具"
        // 默认 100:MCP server 频繁加载 100+ 工具时翻找不便,截断加搜索提示
        public int MaxListRows { get; init; } = 100;
        // /tools 列表是否显示描述列(关闭后更紧凑)
        public bool ShowDescriptionInList { get; init; } = true;
    }

    /// <summary>
    /// RunScript 工具的运行参数。
    /// 所有项都在 appsettings.json 的 "Tools:RunScript" 下可覆盖。
    /// </summary>
    public sealed record RunScriptConfig
    {
        /// <summary>
        /// 允许执行的解释器命令名白名单(精确匹配,大小写不敏感)。
        /// 默认 ["python3", "node", "pwsh"] 覆盖最常见的三种脚本场景。
        /// Windows 用户通常把 "python3" 换成 "python"。
        /// 留空 = 拒绝所有解释器,等价于禁用 RunScript 工具。
        /// </summary>
        public List<string> AllowedInterpreters { get; init; } = new() { "python3", "node", "pwsh", "python" };

        /// <summary>
        /// LLM 未指定 timeoutMs 时使用的默认超时(毫秒)。
        /// </summary>
        public int DefaultTimeoutMs { get; init; } = 30_000;

        /// <summary>
        /// LLM 指定超过该值的 timeoutMs 会被截断到该值(毫秒)。
        /// </summary>
        public int MaxTimeoutMs { get; init; } = 300_000;

        /// <summary>
        /// 审批面板展示脚本内容预览的行数(从文件头开始)。
        /// </summary>
        public int PreviewLines { get; init; } = 50;
    }

    // 会话持久化配置(/save /sessions /resume 命令的落盘相关)
    public sealed record SessionConfig
    {
        // Directory:空 → 默认 ~/.clawcode/sessions
        public string Directory { get; init; } = "";
        // MaxSaved:超过则按 UpdatedAt 删最旧(防止磁盘无限增长)
        // 0 / 负数 = 不删
        public int MaxSaved { get; init; } = 50;
    }

    // Web 工具配置 —— WebFetch 无 key 也能跑,WebSearch 必须配 provider+key
    //   SearchProvider:支持 "bocha"(国内直连) / "tavily" / "brave" —— 留空 = 不注册 WebSearch
    //   SearchApiKey:跟 LLM.ApiKey 一样,绝对不写进默认文件,引导用户用 env var 或手动填
    public sealed record WebConfig
    {
        // SearchProvider:留空 → WebSearch 工具不挂载(避免 LLM 调一个必然报错的工具)
        public string SearchProvider { get; init; } = "";
        public string SearchApiKey { get; init; } = "";
        // SearchEndpoint:留空走 provider 默认端点(bocha 写死 https://api.bochaai.com/v1/web-search)
        public string SearchEndpoint { get; init; } = "";
        // MaxContentLength:WebFetch 抓到的 HTML 转正文后截断到多少字符(防撑爆 context)
        public int MaxContentLength { get; init; } = 100_000;
        // TimeoutMs:HTTP 请求超时(WebFetch / WebSearch 共用)
        public int TimeoutMs { get; init; } = 15_000;
    }

    // 技能系统配置 —— 扫描目录固定(项目/用户全局/共享),不开放配置,只暴露开关
    public sealed record SkillsConfig
    {
        // Enabled:false → 完全不扫描技能,LoadSkill 工具也不注册
        public bool Enabled { get; init; } = true;
    }

    // Phase 1 调度子系统配置 -- 5 个工具(CronCreate/CronDelete/CronList/ScheduleWakeup/Monitor)共享
    //   所有时间字段一律 UTC 存储,展示时按 Timezone 字段转换
    //   默认值偏保守:MaxJobs=32、AllowShellInMonitor=false、MaxWakeupLeadTimeMs=7 天
    //   保守默认防止 LLM 失控刷出大量 cron / 用 monitor 跑危险命令 / 调度过远未来
    public sealed record SchedulingConfig
    {
        // Enabled:false -> 整个调度子系统不挂载(连工具都不注册到 AgentFactory)
        public bool Enabled { get; init; } = true;
        // MaxJobs:cron + wakeup 合计上限,超限 CronCreate/ScheduleWakeup 拒绝
        public int MaxJobs { get; init; } = 32;
        // PersistJobs:true -> 启动期加载 cron-jobs.json,AddCron/RemoveCron 同步落盘
        public bool PersistJobs { get; init; } = true;
        // CronPersistFile:留空 -> ~/.clawcode/cron-jobs.json(由装配层 AgentHost 解析)
        public string CronPersistFile { get; init; } = "";
        // DefaultMonitorTimeoutMs:LLM 未指定 durationMs 时的默认值
        public int DefaultMonitorTimeoutMs { get; init; } = 60_000;
        // MaxMonitorDurationMs:硬上限,LLM 指定再大也截断
        public int MaxMonitorDurationMs { get; init; } = 3_600_000;
        // AllowShellInMonitor:false -> Monitor 工具禁止用 shell(只允许直接可执行路径)
        //   防止 LLM 通过 shell 元字符跑危险命令;true 才允许 shell /c / cmd 之类
        public bool AllowShellInMonitor { get; init; } = false;
        // MaxWakeupLeadTimeMs:ScheduleWakeup 的 fireAt 距 now 的最大允许提前量(7 天)
        //   防止 LLM 排 10 年后的 wakeup,把表撑爆
        public int MaxWakeupLeadTimeMs { get; init; } = 7 * 24 * 3600 * 1000;
        // Allow/Deny:权限规则,格式 "ToolName(pattern)" 同 ToolsConfig.Allow/Deny
        //   ToolName 支持 CronCreate / CronDelete / CronList / ScheduleWakeup / Monitor
        //   pattern 对 CronCreate 是 cron 表达式,对 ScheduleWakeup 是 when 字符串,对 Monitor 是 command
        public List<string> Allow { get; init; } = new();
        public List<string> Deny { get; init; } = new();
    }
}