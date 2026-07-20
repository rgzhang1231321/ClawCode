using System.Collections.Generic;

namespace ClawCode.Core.Orchestration
{
    /// <summary>
    /// 命名 agent 的轻量引用 —— 编排 spec 里按 name 指代 agent,同时携带该 agent 允许用的工具名。
    /// </summary>
    /// <remarks>
    /// 这是 Core 层用于"按名字解析 agent + 工具白名单"的中性 record,不含 MAF 类型。
    /// MafOrchestrator 拿到 <see cref="Name"/> 去命名 agent registry 取真正的 AIAgent,
    /// 拿 <see cref="Tools"/> 做工具白名单过滤。与配置强类型的
    /// <see cref="ClawCode.Core.Models.NamedWorkflowAgent"/> 区别:后者是 appsettings.json 的完整定义
    /// (含 model / systemPrompt),NamedAgentRef 只是运行期引用的最小投影。
    /// </remarks>
    public sealed record NamedAgentRef(string Name, IReadOnlyList<string> Tools);
}
