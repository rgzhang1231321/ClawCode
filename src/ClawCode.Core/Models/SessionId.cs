using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Models
{
    /// <summary>
    /// 一次"对话回合"的标识。一个 AgentId 下可以有任意多个 SessionId,
    /// 每个 SessionId 独立维护 ChatMessage 历史。重启程序 = 新 session。
    /// </summary>
    public readonly record struct SessionId(string Value)
    {
        public static SessionId New() => new(Guid.NewGuid().ToString("N"));

        public static SessionId Parse(string Value) => string.IsNullOrWhiteSpace(Value) ? throw new ArgumentException("SessionId Cannot be Empty", nameof(Value)) : new SessionId(Value);

        public override string ToString() => Value;
    }
}
