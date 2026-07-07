using ClawCode.Core.Enums;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Models
{
    /// <summary>
    /// 创建一个 agent 实例所需的全部静态配置。
    /// 注意:这里不包含 LLM API Key — API Key 属于 IChatClient 注入层,
    /// 不属于 agent 业务配置,这样可以一份配置走多个 provider。
    /// </summary>
    public sealed class AgentConfig
    {
        /// <summary>
        /// 这个人设的唯一id，空=让工厂自动生成
        /// </summary>
        public AgentId Id { get; set; }

        /// <summary>
        /// 展示名,用于 UI 显示。空 = 退到 "ClawCode"。
        /// </summary>
        public string Name { get; set; } = "ClawCode";

        /// <summary>
        /// 系统提示词(给 LLM 的人设/规则说明)。
        /// </summary>
        public string SystemInstruction { get; set; } = "You are a helpful assistant.";
        /// <summary>
        /// 外部工具集（可执行函数），有调用方注入
        /// </summary>
        public IReadOnlyList<AIFunction> Tools { get; init; }=Array.Empty<AIFunction>();
        /// <summary>
        /// 工具调用是否需要审批 默认 Always=总是审批, Never=从不审批, **AskOnce=首次调用审批，后续不再审批   待实现**
        /// </summary>
        public ApprovalMode approvalMode { get; set; } = ApprovalMode.Always;


        /// <summary>
        /// 工作区根目录，文件工具不允许越界，空=不限制
        /// </summary>
        public string? WorkspaceRoot { get; set; }
        /// <summary>
        /// true 时文件越界直接抛异常  false 时走审批回调询问用户（是否严格模式 ）
        /// </summary>
        public bool? StrictWorkspace { get; set; }

        /// <summary>
        /// Agent 身份(显示名/风格/擅长领域/语言),由 <see cref="ClawCode.Agents.PromptEngineering.SystemPromptBuilder"/>
        /// 注入到 SystemInstruction 尾部。默认 new <see cref="AgentIdentity"/>()。
        /// 字段不持久化,每次启动按 DI/env var 重置。
        /// </summary>
        public AgentIdentity Identity { get; set; } = new AgentIdentity();

        /// <summary>
        /// 工作区上下文(协作者/项目名/标签),由 SystemPromptBuilder 注入到 SystemInstruction。
        /// 默认 new <see cref="WorkspaceContext"/>()。Program.cs 装配期可从 workspaceRoot 自动检测 ProjectName。
        /// </summary>
        public WorkspaceContext Workspace { get; set; } = new WorkspaceContext();

        /// <summary>
        /// 技能目录(Skill 扫描结果)—— Program.cs 装配期从 SkillRuntime.BuildCatalog 生成,
        /// 由 SystemPromptBuilder 拼到 SystemInstruction 里。
        /// Phase 15 后:从 Program.cs 下沉到 AgentFactory.Create 内部使用,
        /// 字段仍放在 AgentConfig 透传(Program.cs 负责算,AgentFactory 负责拼)。
        /// 空串 = 不附加段。
        /// </summary>
        public string SkillCatalog { get; set; } = "";

    }
}
