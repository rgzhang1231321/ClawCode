using System.Collections.Generic;

namespace ClawCode.Core.Models
{
    /// <summary>
    /// 命名 workflow agent 的强类型配置 —— 对应 ~/.clawcode/appsettings.json 里 "Workflow:Agents" 数组的一项。
    /// </summary>
    /// <remarks>
    /// JSON 形态(数组,每项一个命名 agent):
    ///   "Workflow": {
    ///     "Agents": [
    ///       { "Name": "Researcher", "Model": "deepseek-v4-flash", "SystemPrompt": "你负责调研...", "Tools": ["WebSearch", "WebFetch"] },
    ///       { "Name": "Reviewer",  "SystemPrompt": "你负责审阅..." }
    ///     ]
    ///   }
    ///
    /// 放 Core.Models(而非 Host)的原因与 <see cref="McpServerConfig"/> 一致:
    ///   Agents 项目(NamedAgentRegistry / MafOrchestrator)要消费它,但 Agents 不能反向引用 Host。
    ///
    /// 字段可空语义:
    ///   - Model:null / 缺省 = 用全局 LLM.Model,不为该 agent 单独指定模型。
    ///   - SystemPrompt:null / 缺省 = 无额外 system prompt(仅框架默认)。
    ///   - Tools:null / 缺省 = 不限制(继承默认工具集);非空数组 = 显式工具白名单。
    ///     (空数组 `[]` 经 Microsoft.Extensions.Configuration.Binder 绑定后会变成 null 已是惯例,
    ///     所以 "null / 缺省" 与 `[]` 行为合并 = "用默认工具集"。)
    /// 不在此处硬编码任何 agent —— 用户在 appsettings.json 里定义,示例见 appsettings.example.json。
    /// </remarks>
    public sealed record NamedWorkflowAgent
    {
        public string Name { get; init; } = string.Empty;

        public string? Model { get; init; }

        public string? SystemPrompt { get; init; }

        public List<string>? Tools { get; init; }
    }
}
