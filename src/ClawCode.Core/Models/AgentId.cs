using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Models
{
    /// <summary>
    /// 唯一标识一个 agent 配置(对应一份 SystemInstruction + 工具集 + 模型选择)。
    /// 多个 session 可以共享同一个 AgentId,各自维护独立对话历史。
    /// </summary>
    public record struct AgentId(string Value)
    {
        public static AgentId New() => new(Guid.NewGuid().ToString("N"));

        public static AgentId Parse(string Value)=>string.IsNullOrWhiteSpace(Value)?throw new ArgumentException("AgentId Cannot be Empty",nameof(Value)):new AgentId(Value);

        public override string ToString()
        {
            return Value;
        }

    }
}
