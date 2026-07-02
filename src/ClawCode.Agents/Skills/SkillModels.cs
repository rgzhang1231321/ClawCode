using System.Collections.Generic;

namespace ClawCode.Agents.Skills
{
    /// <summary>
    /// 技能来源 —— 决定同名技能的优先级(ProjectLocal 最高)。
    /// </summary>
    /// <remarks>
    /// 扫描三个固定目录,各自对应一个 SourceKind:
    ///   ProjectLocal  = &lt;workspaceRoot&gt;/.clawcode/skills(当前程序打开的根目录,唯一)
    ///   UserGlobal    = ~/.clawcode/skills
    ///   SharedAgents  = ~/.agents/skills(多 Agent 共享)
    /// 同名技能只保留最高优先级的那个,低优先级版本记录成 shadowed(详情里提示)。
    /// 故意不扫 .claude —— 用户明确要求代码不碰 Claude Code 相关目录。
    /// </remarks>
    public enum SkillSourceKind
    {
        ProjectLocal = 0,
        UserGlobal = 1,
        SharedAgents = 2,
    }

    /// <summary>
    /// 技能资产种类 —— 粗分类,便于 /skill 详情里给用户看该资产大概是什么。
    /// </summary>
    public enum SkillAssetKind
    {
        Other = 0,
        Script = 1,     // .py / .js / .ts / .sh / .ps1 等可执行脚本
        Document = 2,   // .md / .txt 等参考文档
        Data = 3,       // .json / .csv / .xlsx / .yaml 等数据文件
    }

    /// <summary>
    /// 技能目录里除 SKILL.md/skill.md 之外的附带文件。
    /// </summary>
    /// <remarks>
    /// 只"记录",不自动执行。真正要跑脚本时由模型通过 Bash/PowerShell 工具跑,走已有权限体系。
    /// RelativePath 用相对技能目录的路径(含子目录,如 references/foo.md),方便模型定位。
    /// </remarks>
    public sealed record SkillAsset
    {
        public string RelativePath { get; init; } = "";
        public string AbsolutePath { get; init; } = "";
        public SkillAssetKind Kind { get; init; } = SkillAssetKind.Other;
        public long SizeBytes { get; init; }
    }

    /// <summary>
    /// 一个技能的完整描述 —— 扫描 + 解析的产物。
    /// </summary>
    /// <remarks>
    /// 技能 = 说明书(BodyMarkdown) + 元数据(Frontmatter) + 资产(Assets) + 触发规则(Triggers)。
    /// 它本身不含"执行能力":执行统一走 ClawCode 已注册的工具(内置 / MCP / 未来插件)。
    /// ParseWarnings 收集 YAML 兼容性问题(格式错误不抛,降级记录),/skill 详情里展示。
    /// </remarks>
    public sealed record SkillDescriptor
    {
        public string Name { get; init; } = "";
        public string Description { get; init; } = "";
        public IReadOnlyList<string> Triggers { get; init; } = new List<string>();
        public SkillSourceKind SourceKind { get; init; }
        public string SkillDirectory { get; init; } = "";
        public string SkillFilePath { get; init; } = "";
        public string BodyMarkdown { get; init; } = "";
        public IReadOnlyDictionary<string, string> Frontmatter { get; init; } = new Dictionary<string, string>();
        public IReadOnlyList<SkillAsset> Assets { get; init; } = new List<SkillAsset>();
        // 技能在 frontmatter 里声明期望使用的工具名(可选:tools 字段)。为空表示未声明。
        public IReadOnlyList<string> DeclaredTools { get; init; } = new List<string>();
        public IReadOnlyList<string> ParseWarnings { get; init; } = new List<string>();
        // 被同名更高优先级技能遮蔽的版本(只做提示,不参与执行)。
        public IReadOnlyList<ShadowedSkill> Shadowed { get; init; } = new List<ShadowedSkill>();
    }

    /// <summary>
    /// 被遮蔽的同名技能(来源 + 路径),供 /skill 详情里提示用户"还有一个同名的没生效"。
    /// </summary>
    public sealed record ShadowedSkill
    {
        public SkillSourceKind SourceKind { get; init; }
        public string SkillFilePath { get; init; } = "";
    }
}
