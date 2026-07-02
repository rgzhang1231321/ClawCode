using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ClawCode.Agents.Skills
{
    /// <summary>
    /// 技能可用工具的统一注册表 —— 把"当前 Agent 手里所有工具"抽象成按名查找的表。
    /// </summary>
    /// <remarks>
    /// 关键设计:ClawCode 的所有工具(内置 file/shell/web、MCP、未来插件市场工具)最终都是
    /// AIFunction,统一合并进 AgentConfig.Tools。这个注册表就以那份列表为唯一真源,
    /// 让 Skill Runtime 能:
    ///   - 判断技能声明的工具是否可用(DeclaredTools 校验)
    ///   - 给模型列出"你现在能用哪些工具"
    /// 它不持有任何执行能力 —— 执行仍由 MAF 的 function-invocation 循环走既有权限/审批体系。
    /// 未来插件市场的工具只要以 AIFunction 形式加入这份列表,就自动被技能看见,无需改这里。
    /// </remarks>
    public sealed class SkillToolRegistry
    {
        private readonly IReadOnlyList<AIFunction> _tools;
        private readonly Dictionary<string, AIFunction> _byName;

        public SkillToolRegistry(IReadOnlyList<AIFunction> tools)
        {
            _tools = tools ?? Array.Empty<AIFunction>();
            _byName = new Dictionary<string, AIFunction>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in _tools)
                _byName[t.Name] = t; // 同名后者覆盖(与 Agent 侧行为一致)
        }

        public int Count => _tools.Count;

        public IReadOnlyList<AIFunction> All => _tools;

        public bool Contains(string toolName)
            => !string.IsNullOrWhiteSpace(toolName) && _byName.ContainsKey(toolName);

        public AIFunction? Find(string toolName)
            => !string.IsNullOrWhiteSpace(toolName) && _byName.TryGetValue(toolName, out var f) ? f : null;

        public IReadOnlyList<string> ToolNames
            => _tools.Select(t => t.Name).ToList();

        /// <summary>
        /// 校验技能声明的工具:返回 (已满足, 缺失) 两组名字。
        /// 缺失不阻止技能加载/执行,只用于提示。
        /// </summary>
        public (IReadOnlyList<string> satisfied, IReadOnlyList<string> missing) CheckDeclaredTools(
            IReadOnlyList<string> declaredTools)
        {
            var satisfied = new List<string>();
            var missing = new List<string>();
            foreach (var name in declaredTools ?? Array.Empty<string>())
            {
                if (Contains(name)) satisfied.Add(name);
                else missing.Add(name);
            }
            return (satisfied, missing);
        }
    }
}