using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ClawCode.Agents.Skills
{
    /// <summary>
    /// Skill 内容生成器 —— 把已扫描的 SkillDescriptor 转换成给 LLM 看的 catalog 和完整内容。
    /// </summary>
    /// <remarks>
    /// 技能的选择由 LLM 自行决定:代码不替模型判断"是否触发某个技能"。
    /// 代码只负责两件事:
    ///   1) BuildCatalog() —— 启动期把轻量技能目录注入系统提示词,让 LLM 知道有哪些技能可用
    ///   2) BuildFullContent() —— 模型调用 LoadSkill 工具时返回完整技能说明 + 资产 + 工具校验
    /// 执行仍然统一走 AIFunction 工具体系(Bash / PowerShell / MCP / 未来插件),
    /// 技能不绕过任何权限审批流程。
    /// </remarks>
    public sealed class SkillRuntime
    {
        private readonly SkillToolRegistry _tools;

        public SkillRuntime(SkillToolRegistry tools)
        {
            _tools = tools;
        }

        /// <summary>
        /// 构造一段轻量技能目录,准备塞进系统提示词。
        /// 每个技能一行:name / 一句话描述 / 触发词;不展开正文和资产,避免 context 爆炸。
        /// </summary>
        public string BuildCatalog(IReadOnlyList<SkillDescriptor> skills)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## 当前可用技能");
            sb.AppendLine("当某个已注册技能能完成用户请求时,你可以调用 LoadSkill 工具按名字加载它的完整说明。");
            sb.AppendLine("不要自己猜测技能内容,必须通过 LoadSkill 加载后再依据其正文行动。");
            sb.AppendLine();

            if (skills.Count == 0)
            {
                sb.AppendLine("(暂无已加载技能)");
                return sb.ToString();
            }

            foreach (var skill in skills)
            {
                var desc = string.IsNullOrWhiteSpace(skill.Description) ? "(无描述)" : skill.Description;
                var triggers = skill.Triggers.Count == 0 ? "" : $"  触发词: {string.Join(", ", skill.Triggers)}";
                sb.AppendLine($"- name: {skill.Name}");
                sb.AppendLine($"  来源: {skill.SourceKind}");
                sb.AppendLine($"  描述: {desc}{triggers}");
            }
            return sb.ToString();
        }

        /// <summary>
        /// 构造 LoadSkill 工具返回的完整内容:正文、资产、声明工具校验结果、解析警告。
        /// 找不到技能时返回错误说明,模型据此调整。
        /// </summary>
        public string BuildFullContent(SkillDescriptor skill)
        {
            var sb = new StringBuilder();

            sb.AppendLine($"# Skill: {skill.Name}");
            sb.AppendLine($"来源: {skill.SourceKind}");
            sb.AppendLine($"技能文件: {skill.SkillFilePath}");
            sb.AppendLine($"技能目录: {skill.SkillDirectory}");

            if (!string.IsNullOrWhiteSpace(skill.Description))
            {
                sb.AppendLine();
                sb.AppendLine("## 描述");
                sb.AppendLine(skill.Description);
            }

            if (skill.Triggers.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 触发词");
                sb.AppendLine(string.Join(", ", skill.Triggers));
            }

            if (skill.Assets.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 资产");
                foreach (var asset in skill.Assets)
                    sb.AppendLine($"- {asset.RelativePath} ({asset.Kind}, {asset.SizeBytes} bytes) => {asset.AbsolutePath}");
            }

            if (skill.DeclaredTools.Count > 0)
            {
                var (satisfied, missing) = _tools.CheckDeclaredTools(skill.DeclaredTools);
                sb.AppendLine();
                sb.AppendLine("## 声明工具");
                sb.AppendLine(satisfied.Count > 0
                    ? "- 已可用: " + string.Join(", ", satisfied)
                    : "- 已可用: (无)");
                sb.AppendLine(missing.Count > 0
                    ? "- 当前缺失: " + string.Join(", ", missing)
                    : "- 当前缺失: (无)");
            }

            if (skill.ParseWarnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 解析警告");
                foreach (var warning in skill.ParseWarnings)
                    sb.AppendLine("- " + warning);
            }

            sb.AppendLine();
            sb.AppendLine("## 正文");
            sb.AppendLine(string.IsNullOrWhiteSpace(skill.BodyMarkdown) ? "(空)" : skill.BodyMarkdown);

            return sb.ToString();
        }
    }
}