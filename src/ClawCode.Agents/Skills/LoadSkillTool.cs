using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace ClawCode.Agents.Skills
{
    /// <summary>
    /// LLM 可调工具:按名字加载一个技能的完整说明。
    /// </summary>
    /// <remarks>
    /// 技能的选择由 LLM 自行基于系统提示词里的技能目录和用户意图判断。
    /// 代码不替模型做"是否触发技能"的匹配。
    /// 加载后 LLM 看到技能正文、资产路径、声明工具,然后调用 Bash / PowerShell / MCP 等真实工具执行。
    /// 找不到技能时不抛异常,返回错误信息让模型调整。
    /// </remarks>
    public sealed class LoadSkillTool
    {
        private readonly IReadOnlyList<SkillDescriptor> _skills;
        private readonly SkillRuntime _runtime;

        public LoadSkillTool(IReadOnlyList<SkillDescriptor> skills, SkillRuntime runtime)
        {
            _skills = skills ?? Array.Empty<SkillDescriptor>();
            _runtime = runtime;
        }

        [Description("Load a skill by its exact name. Returns the full skill content including its description, " +
            "body markdown, assets, and declared tool requirements. Use this when the user's request " +
            "matches a skill from the available skills list. If the skill is not found, the result tells " +
            "you which skills are available so you can retry with the correct name.")]
        public string LoadSkill(
            [Description("The exact name of the skill to load, from the available skills list in the system prompt.")]
            string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "ERROR: skill name is required. Refer to the available skills list and retry with a valid name.";

            // 精确匹配优先,退化到大小写不敏感
            var skill = _skills.FirstOrDefault(s => s.Name.Equals(name, StringComparison.Ordinal))
                     ?? _skills.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

            if (skill is null)
            {
                var available = string.Join(", ", _skills.Select(s => s.Name));
                return $"未找到技能 \"{name}\"。当前可用技能: [{available}]。请在这些技能中选择一个重试。";
            }

            return _runtime.BuildFullContent(skill);
        }
    }
}