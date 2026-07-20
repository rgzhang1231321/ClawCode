using System.Collections.Generic;

namespace ClawCode.Core.Orchestration
{
    /// <summary>
    /// 按名字查找"命名 agent"的最小只读字典 —— Phase 1.5 引入,
    /// 共享给 Phase 1 (Workflow) 和 Phase 2 (Team),由 <c>appsettings.json</c> 一次性加载。
    /// </summary>
    /// <remarks>
    /// **设计原则**(plan §1.5):
    ///   - Workflow 与 Team 共享同一份"命名 agent 字典"——避免重复装配。
    ///   - 不依赖 <c>SubagentFactory</c>(其子 agent 匿名,不进 registry)。
    ///
    /// **分层决定**(plan 选型):
    ///   - Core 接口不带 MAF 类型(<c>Microsoft.Agents.AI</c> 主包 Core 不引用)——
    ///     <see cref="AgentHandle"/> 用 <see cref="object"/> 占位,Agents 层实现做 unwrap。
    ///   - 这保住 Core 零 MAF 依赖,所有 MAF workflow / harness 类型不外泄。
    ///   - 调用方拿到的 "agent" 通过 <see cref="GetRequired"/> 之后窄化到具体 MAF 类型。
    /// </remarks>
    public interface INamedAgentRegistry
    {
        /// <summary>
        /// 按名字取 agent 句柄。Core 层把它当 <see cref="object"/>;Agents 层
        /// (<c>ClawCode.Agents.Factory.NamedAgentRegistry</c>)返回真正的 <c>AIAgent</c>。
        /// </summary>
        /// <param name="name">agent 名字(与 <c>appsettings.json</c> 里 <c>Workflow:Agents[].Name</c> 对齐)。</param>
        /// <returns>非 null 的 agent 句柄。</returns>
        /// <exception cref="AgentNotFoundException">找不到时抛。</exception>
        object GetRequired(string name);

        /// <summary>所有已注册名字。</summary>
        IReadOnlyList<string> Names { get; }
    }

    /// <summary>
    /// 在 <see cref="INamedAgentRegistry.GetRequired"/> 找不到指定名字时抛。
    /// </summary>
    /// <remarks>
    /// 显式异常类型——比 <see cref="KeyNotFoundException"/> 更精准,
    /// 调用方 (MafOrchestrator) 抓到后能包成 [Error] 字符串返给 LLM,告诉用户
    /// "这个名字不在 appsettings.json 的 Workflow:Agents 里",而不是泛泛的 key not found。
    /// </remarks>
    public sealed class AgentNotFoundException : System.Exception
    {
        public AgentNotFoundException(string name)
            : base($"Named agent '{name}' was not registered. Add it to appsettings.json Workflow:Agents[]. ") { }
    }
}
