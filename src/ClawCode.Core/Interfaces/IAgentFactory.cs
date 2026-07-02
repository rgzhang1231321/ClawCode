using ClawCode.Core.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Interfaces
{
    /// <summary>
    /// agent工厂，TUI启动时拿一个工厂，造出agent 实例；Gateawy 每个http session 各自持有一个agent(也可以全局共享一个，看怎么设计)
    /// </summary>
    public interface IAgentFactory
    {
        /// <summary>
        /// 构造一个agent实例，相同的config 调用俩次，产生俩个独立的agent
        /// 各自维护自己的session 和 IChatClient 中间件栈
        /// </summary>
        /// <param name="agentConfig"></param>
        /// <returns></returns>
        IClawAgent Create(AgentConfig agentConfig);
    }
}
