using Microsoft.Extensions.Configuration;

namespace ClawCode.Core.Models
{
    // MCP 服务器配置:跟 ~/.clawcode/appsettings.json 里 McpServers 节点每一项一一对应
    // 放 Core 而不是 TUI 的原因:Agents 项目要消费它(LoadMcpServersAsync),
    //   但 Agents 不能引用 TUI(依赖方向: TUI → Agents → Core,反过来不行)
    //
    // JSON 形态贴 Claude Desktop / Cursor 行业标准:
    //   "McpServers": {
    //     "aliyun-oss": { "command": "...", "args": [...], "env": {...} }
    //   }
    // key 就是 server 名字,Name 字段由加载代码从 key 填入,JSON 里不写
    //
    // 所有字段都加 [ConfigurationKeyName] —— 明确锁定 JSON key 名,
    //   防止以后改 C# 属性名(比如 Args → Arguments)时 bind 静默失败
    public sealed record McpServerConfig
    {
        // Name:由加载代码从 dictionary key 填入,JSON 里不写,不用 attribute
        public string Name { get; init; } = "";

        // Transport:"stdio" | "http";Phase 11 只实现 stdio,http 留扩展点
        [ConfigurationKeyName("transport")]
        public string Transport { get; init; } = "stdio";

        // Command:stdio 可执行文件路径,常见 npx / node / python
        [ConfigurationKeyName("command")]
        public string Command { get; init; } = "";

        // Args:stdio 命令行参数,JSON 数组直接映射
        [ConfigurationKeyName("args")]
        public List<string> Args { get; init; } = new();

        // Environment:stdio 子进程要看到的 env vars(API key、token、配置开关等)
        //   这个字段尤其要加 attribute —— "env" 跟 "Environment" 名字对不上,不加 bind 不进去
        //   (其他字段 case-insensitive 能 match,但加 attribute 是显式锁定,防重构踩坑)
        [ConfigurationKeyName("env")]
        public Dictionary<string, string> Environment { get; init; } = new();

        // Url:http transport 端点(Phase 11 不实现,Transport="http" 时才用)
        [ConfigurationKeyName("url")]
        public string Url { get; init; } = "";

        // StartupTimeoutMs:MCP server 启动握手超时,默认 10000(10 秒)
        //   超时后 LoadMcpServersAsync 内部 catch,跳过这个 server
        //   0 表示用 MCP SDK 默认值(约 30 秒)—— 不推荐,卡死时间太长
        [ConfigurationKeyName("startupTimeoutMs")]
        public int StartupTimeoutMs { get; init; } = 10000;
    }
}
