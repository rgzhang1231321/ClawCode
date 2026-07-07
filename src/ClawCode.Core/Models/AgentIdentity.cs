using System;
using System.Collections.Generic;

namespace ClawCode.Core.Models
{
    /// <summary>
    /// Agent 的"身份/人格"配置。注入到 system prompt 尾部,LLM 看到的是
    /// "我是 ClawCode,我擅长 X、Y,工作风格 Z"。同一份工具集可挂不同 identity
    /// 跑出不同风格(教学/评审/快速实现),不必改底层逻辑。
    /// 所有字段都有默认值,builder 路径下不传也能用。
    /// </summary>
    public sealed record AgentIdentity
    {
        /// <summary>
        /// LLM 自我介绍时用的名字。注入到 system prompt 时会变成
        /// "你的名字是 {DisplayName}"。
        /// </summary>
        public string DisplayName { get; init; } = "ClawCode";

        /// <summary>
        /// 输出风格枚举的字符串表示。值域:professional / casual / terse。
        /// 只是个标签 —— builder 拿到它后映射成对应的语气指令段。
        /// </summary>
        public string Style { get; init; } = "professional";

        /// <summary>
        /// 擅长的领域标签,比如 ["C#/.NET", "AI agent", "SQL"]。
        /// 注入到 prompt 时告诉 LLM 在这些主题上更主动地给详细回答。
        /// 空 = 不附加特长说明。
        /// </summary>
        public IReadOnlyList<string> Specialties { get; init; } = Array.Empty<string>();

        /// <summary>
        /// 用户偏好语言 BCP-47 代码 (zh-CN / en-US 等)。
        /// AgentSystemPrompt 主体里已强制"用用户所用语言作答",这里是冗余冗余提示。
        /// </summary>
        public string PreferredLanguage { get; init; } = "zh";
    }
}
