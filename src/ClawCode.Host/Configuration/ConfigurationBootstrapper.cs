using ClawCode.Core.Models;
using Microsoft.Extensions.Configuration;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace ClawCode.Host.Configuration
{
    public static class ConfigurationBootstrapper
    {
        // 加载优先级:env var(最高) > ~/.clawcode/appsettings.json > 内建默认值(最低)
        // 首次运行且 appsettings.json 不存在 -> 自动创建最小配置
        //
        // Phase 2:从 ClawCode.TUI.Configuration 迁到 ClawCode.Host.Configuration
        //   Host 装配层需要直接构造 AppConfig + 在 BuildAsync 里读它填到工具集 / WelcomeInfo 等
        public static AppConfig Load(string configDir)
        {
            // (1) 定位配置文件路径
            //    configDir 由调用方传(方便测试传入临时目录),正式用:
            //    Path.Combine(Environment.GetFolderPath(UserProfile), ".clawcode")
            var configPath = Path.Combine(configDir, "appsettings.json");

            // (2) 自动创建最小配置(如果 appsettings.json 不存在)
            //    创建时机:Load() 时检测,统一入口。不单独拎到 Main 里做。
            //    写文件失败时静默跳过,走 env var 兜底。
            if (!File.Exists(configPath))
            {
                TryCreateDefaultConfig(configPath);
            }

            // (3) ConfigurationBuilder 双源:appsettings.json + env var
            //    AddEnvironmentVariables 自动将 env var 名中的 _ 映射为 :
            //    例如 $env:LLM_API_KEY -> config key "LLM:ApiKey" -> Bind() 匹配 LLMConfig.ApiKey
            //    appsettings 优先级低,env var 同名覆盖
            var builder = new ConfigurationBuilder()
                .SetBasePath(configDir)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                .AddEnvironmentVariables();

            // (4) Bind 到强类型 record
            var configRoot = builder.Build();
            var appConfig = new AppConfig();
            configRoot.GetSection("LLM").Bind(appConfig.LLM);
            configRoot.GetSection("Workspace").Bind(appConfig.Workspace);
            configRoot.GetSection("Tools").Bind(appConfig.Tools);
            configRoot.GetSection("Tools:RunScript").Bind(appConfig.Tools.RunScript);
            configRoot.GetSection("McpServers").Bind(appConfig.McpServers);
            configRoot.GetSection("Session").Bind(appConfig.Session);
            configRoot.GetSection("Web").Bind(appConfig.Web);
            configRoot.GetSection("Skills").Bind(appConfig.Skills);
            // Phase 1 调度子系统:5 个工具共享 SchedulingConfig
            configRoot.GetSection("Scheduling").Bind(appConfig.Scheduling);
            // Phase 1.4:Workflow 配置绑定 —— Agents / MaxConcurrent / DefaultTimeout 三字段
            //   (NamedWorkflowAgent 数组的 model / systemPrompt / tools 留给装配层 AgentHost.BuildAsync
            //   解释成 AIAgent,Bootstrapper 只做 record 层的强类型 Bind)
            configRoot.GetSection("Workflow").Bind(appConfig.Workflow);
            // Phase 2.5:Team 配置绑定 —— MaxConcurrent / DefaultTimeout / DefaultReplyTimeout。
            //   命名 agent 不在此重复(统一在 Workflow:Agents,plan §2.5)。
            configRoot.GetSection("Team").Bind(appConfig.Team);
            // 开发/调试开关 -- 默认 false(生产安全),用户可在 appsettings.json
            //   的 "Debug" 段打开,或者通过 $env:DEBUG__INCLUDE_DETAILED_ERRORS=true
            //   (ConfigurationBuilder 自动把 env var 双下划线转嵌套 section)
            configRoot.GetSection("Debug").Bind(appConfig.Debug);
            // Phase 20:Summarization 是顶层字符串字段(不是 section),用 GetValue 直接读
            //   合法值 "off" / "truncate" / "llm",其它值(空 / 拼错)走 record 默认 "truncate"
            var summarizationValue = configRoot.GetValue<string>("Summarization");
            if (!string.IsNullOrWhiteSpace(summarizationValue))
            {
                appConfig = appConfig with { Summarization = summarizationValue.Trim() };
            }
            // Phase 22:MaxToken_Compact 是顶层可空 int 字段,null = 不启用 token 触发(走 keepLastN),
            //   非 null = 启用 token 触发。appsettings.json 不配走 record 默认 30000
            var maxTokenCompactValue = configRoot.GetValue<int?>("MaxToken_Compact");
            if (maxTokenCompactValue.HasValue)
            {
                appConfig = appConfig with { MaxToken_Compact = maxTokenCompactValue.Value };
            }
            return appConfig;
        }

        // 自动创建 ~/.clawcode/appsettings.json(最小配置,不含 ApiKey,安全)
        // ApiKey 放在磁盘明文不安全,用户应通过 env var 设置或手动编辑填入
        // 用 System.Text.Json 序列化(不是 ConfigurationBuilder 写 JSON,后者没写功能)
        private static void TryCreateDefaultConfig(string configPath)
        {
            try
            {
                var configDir = Path.GetDirectoryName(configPath);
                if (!string.IsNullOrEmpty(configDir))
                {
                    Directory.CreateDirectory(configDir);
                }

                // 最小配置:ApiKey 留空,用 env var 或用户手动填入
                var defaultConfig = new
                {
                    LLM = new
                    {
                        ApiKey = "",
                        Endpoint = Environment.GetEnvironmentVariable("LLM_ENDPOINT") ?? "https://apiyun.net/v1",
                        Model = Environment.GetEnvironmentVariable("LLM_MODEL") ?? "deepseek-v4-flash",
                        // FastModel:Web 工具二次摘要用的便宜模型
                        //   优先 env var LLM_FAST_MODEL(跟 Model 同样命名规则,容易记)
                        //   留空 -> 程序内降级到 Model 字段
                        FastModel = Environment.GetEnvironmentVariable("LLM_FAST_MODEL") ?? "",
                        // LLM 请求失败重试配置:默认 5 次重试 + 指数退避 + jitter
                        //   覆盖 HttpRequestException(网络层)+ 协议层 429/5xx
                        //   不覆盖 401/403/400/用户取消
                        //   覆盖范围只主 Agent(Subagent / WebContentSummarizer 不挂)
                        Retry = new
                        {
                            Enabled = true,
                            MaxAttempts = 5,
                            InitialDelayMs = 500,
                            BackoffMultiplier = 2.0,
                            MaxDelayMs = 30_000
                        }
                    },
                    Workspace = new
                    {
                        Root = Environment.CurrentDirectory,
                        StrictMode = false
                    },
                    Tools = new
                    {
                        Allow = Array.Empty<string>(),
                        Deny = Array.Empty<string>(),
                        // RunScript 解释器白名单:默认 python3/node/pwsh,用户可改
                        // 配置项注释见 AppConfig.cs RunScriptConfig 的 XML 文档
                        RunScript = new
                        {
                            AllowedInterpreters = new[] { "python3", "node", "pwsh" },
                            DefaultTimeoutMs = 30_000,
                            MaxTimeoutMs = 300_000,
                            PreviewLines = 50
                        }
                    },
                    // Web:SearchProvider/SearchApiKey 留空 -- WebSearch 默认不挂载,用户填了才生效
                    //   跟 LLM.ApiKey 一样,key 不落磁盘明文,引导用户 env var 或手动填
                    Web = new
                    {
                        SearchProvider = "",
                        SearchApiKey = "",
                        SearchEndpoint = "",
                        MaxContentLength = 100_000,
                        TimeoutMs = 15_000
                    },
                    // Phase 20:会话历史压缩策略
                    //   "off"      = 不压缩,history 无限增长(短会话 / debug 用)
                    //   "truncate" = 限 40 条,丢最老的(默认,轻量,无 LLM 开销)
                    //   "llm"      = 调 LLM 压成摘要 + 保留最后 6 条(长会话保语义,有 LLM 调用成本)
                    // Phase 1 调度子系统默认配置 -- 5 个工具(CronCreate/CronDelete/CronList/ScheduleWakeup/Monitor)
                    //   一律 UTC 存储,展示时按 Timezone 字段转换;保守默认值
                    Scheduling = new
                    {
                        Enabled = true,
                        MaxJobs = 32,
                        PersistJobs = true,
                        CronPersistFile = "",
                        DefaultMonitorTimeoutMs = 60_000,
                        MaxMonitorDurationMs = 3_600_000,
                        AllowShellInMonitor = false,
                        MaxWakeupLeadTimeMs = 7 * 24 * 3600 * 1000,
                        Allow = Array.Empty<string>(),
                        Deny = Array.Empty<string>()
                    },
                    Summarization = "truncate",
                    // Phase 22:Llm 档按 token 触发压缩的阈值(非系统消息 token 数 > 该值时触发)
                    //   30000 ≈ 大多数 LLM context window 128k 的 ~23%,留 4-5 倍空间给 system prompt + 工具结果
                    MaxToken_Compact = 30000,
                    McpServers = new Dictionary<string, McpServerConfig>()
                };

                var json = JsonSerializer.Serialize(defaultConfig, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    // 用户注释里可能写中文示例,落盘不写 \uXXXX -- 跟 FileSystemMemoryStore / SessionStore 一致
                    Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
                });
                File.WriteAllText(configPath, json);
                Console.Error.WriteLine($"[配置] 已创建默认配置文件: {configPath}");
                Console.Error.WriteLine("[配置] 请编辑该文件填入 LLM.ApiKey,或通过 $env:LLM_API_KEY 设置");
            }
            catch
            {
                // 写文件失败不致命,走 env var 兜底
            }
        }
    }
}