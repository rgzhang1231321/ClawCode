using System.Collections.Generic;
using ClawCode.Core.Orchestration;
using Microsoft.Agents.AI;

namespace ClawCode.Agents.Factory
{
    /// <summary>
    /// <see cref="INamedAgentRegistry"/> 的 Agents 层实现 —— Core 接口用 <see cref="object"/>,
    /// 这里把 <c>AIAgent</c> 实例当 handle 返回,符合 plan §1.5 "Workflow / Team 共享同一字典"。
    /// </summary>
    /// <remarks>
    /// **选型决定**(plan 选型 #2):Core 接口 <c>object AgentHandle</c> + Agents 实现 unwrap。
    ///   - 理由:Core 不引 <c>Microsoft.Agents.AI</c> 主包(<c>ClawCode.Core.csproj</c> 只引
    ///     <c>Microsoft.Extensions.AI.Abstractions</c>),所以接口不能直接用 <c>AIAgent</c>。
    ///   - Core 接口返回值类型 <see cref="object"/>;Agents 调用方拿到的就是 <c>AIAgent</c>(装箱后引用相等)。
    ///
    /// **不依赖 SubagentFactory** —— 子 agent 是匿名的,跟命名 agent 是两个概念,见
    /// <see cref="INamedAgentRegistry"/> remarks。
    ///
    /// **DI 用 singleton** —— 装配期(Program.cs / AgentHost.BuildAsync)读
    /// <c>appsettings.json</c> 的 <c>Workflow:Agents</c> 一次性灌入字典,运行期只读。
    /// </remarks>
    public sealed class NamedAgentRegistry : INamedAgentRegistry
    {
        private readonly IReadOnlyDictionary<string, AIAgent> _agents;

        /// <summary>
        /// 构造 —— 装配期一次性传入完整字典(由 AgentHost.BuildAsync 从 appsettings.json 灌入)。
        /// </summary>
        /// <param name="agents">完整命名 agent 字典,key = name,value = 已实例化的 <c>AIAgent</c>。</param>
        public NamedAgentRegistry(IReadOnlyDictionary<string, AIAgent> agents)
        {
            ArgumentNullException.ThrowIfNull(agents, nameof(agents));
            _agents = agents;
        }

        /// <inheritdoc />
        public object GetRequired(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new AgentNotFoundException(name ?? string.Empty);
            }
            if (_agents.TryGetValue(name, out var agent) && agent is not null)
            {
                return agent;
            }
            throw new AgentNotFoundException(name);
        }

        /// <summary>按名字取 <c>AIAgent</c>,Agents 层用(避免 unbox)。</summary>
        public bool TryGet(string name, out AIAgent? agent)
        {
            if (!string.IsNullOrWhiteSpace(name) && _agents.TryGetValue(name, out var found) && found is not null)
            {
                agent = found;
                return true;
            }
            agent = null;
            return false;
        }

        /// <inheritdoc />
        public IReadOnlyList<string> Names
        {
            get
            {
                var names = new string[_agents.Count];
                int i = 0;
                foreach (var kv in _agents)
                {
                    names[i++] = kv.Key;
                }
                return names;
            }
        }
    }
}
