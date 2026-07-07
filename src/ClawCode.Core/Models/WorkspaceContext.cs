using System;

namespace ClawCode.Core.Models
{
    /// <summary>
    /// 当前工作区的"上下文信息",注入到 system prompt 让 LLM 一上手就知道
    /// 在帮谁、做什么项目。Owner 和 ProjectName 留空时,builder 不附加对应字段
    /// —— 避免给空字段编造信息。
    /// </summary>
    public sealed record WorkspaceContext
    {
        /// <summary>
        /// 开发者名字 / 团队名。空 = 不附加。
        /// </summary>
        public string Owner { get; init; } = "";

        /// <summary>
        /// 项目名。Program 装配期从 workspace 目录名自动检测,
        /// 允许用户/外部配置覆盖。空 = 不附加。
        /// </summary>
        public string ProjectName { get; init; } = "";

        /// <summary>
        /// 标签(如 ["backend", "ai", "internal-tool"]),builder 转成
        /// 一行紧凑说明,辅助 LLM 选合适的回答粒度。
        /// </summary>
        public string[] Tags { get; init; } = Array.Empty<string>();
    }
}
