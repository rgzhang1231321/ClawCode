using System;
using System.Collections.Generic;
using System.Text;
using ClawCode.Core.Models;

namespace ClawCode.Agents.PromptEngineering
{
    /// <summary>
    /// Builder 接收的入参。空 / null 段会被 Builder 跳过,不附加。
    /// </summary>
    public sealed record SystemPromptRequest(
        string BasePrompt,
        AgentIdentity Identity,
        WorkspaceContext Workspace,
        string WorkspaceRoot,
        string OsVersion,
        string SkillCatalog,
        IReadOnlyList<MemoryIndexLine>? MemoryIndex = null);

    /// <summary>
    /// 系统提示里"长期记忆索引"段的一行。
    /// 跟 <see cref="ClawCode.Core.Memory.MemoryIndexEntry"/> 同语义,但这里只放 LLM 看到的最少字段,
    /// 避免 Builder 依赖 IMemoryStore 类型(Builder 在 Core.Models/Agents.PromptEngineering,
    /// 不该知道存储层细节)。
    /// </summary>
    /// <param name="Category">分类</param>
    /// <param name="Topic">条目 id</param>
    /// <param name="Hook">一行描述,提示 LLM 何时该调 ReadMemory</param>
    public sealed record MemoryIndexLine(
        string Category,
        string Topic,
        string Hook);

    /// <summary>
    /// 把 base prompt + 动态段拼成最终给 LLM 的 SystemInstruction。
    /// 静态策略写在 AgentSystemPrompt.Default(随项目走,人工审查),
    /// 动态身份 / 上下文由 Builder 注入(随用户配置变化,环境/装配期赋值)。
    /// 拆分理由:静态策略独立可改,动态注入独立可测。
    /// </summary>
    /// <remarks>
    /// Phase A 边界:不改 BasePrompt 语义,只在尾部追加动态段。
    /// Style / Specialties 标签先按字面注入,具体语气策略留后续 Phase。
    /// Phase B 扩展:加 MemoryIndex 段(常驻 ~1.5KB),LLM 通过 ReadMemory 工具按需加载完整 content。
    /// </remarks>
    public sealed class SystemPromptBuilder
    {
        /// <summary>
        /// 拼出最终 SystemInstruction。段顺序固定:
        /// 1) BasePrompt  2) Identity  3) Environment
        /// 4) Workspace  5) SkillCatalog  6) MemoryIndex
        /// </summary>
        public string Build(SystemPromptRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentException.ThrowIfNullOrWhiteSpace(request.BasePrompt, nameof(request.BasePrompt));

            var sb = new StringBuilder();
            sb.Append(request.BasePrompt);
            AppendIdentitySection(sb, request.Identity);
            AppendEnvironmentSection(sb, request.WorkspaceRoot, request.OsVersion);
            AppendWorkspaceContextSection(sb, request.Workspace);
            AppendSkillCatalogSection(sb, request.SkillCatalog);
            AppendMemoryIndexSection(sb, request.MemoryIndex);
            return sb.ToString();
        }

        private static void AppendIdentitySection(StringBuilder sb, AgentIdentity identity)
        {
            if (identity is null) return;
            sb.Append("\n\n## 身份");
            sb.Append($"\n- 你的名字是 {identity.DisplayName}");
            if (!string.IsNullOrWhiteSpace(identity.Style) && !string.Equals(identity.Style, "professional", StringComparison.OrdinalIgnoreCase))
            {
                // 默认 professional 不附加,避免冗余;非默认才告诉 LLM 调整语气
                sb.Append($"\n- 回答风格: {StyleHint(identity.Style)}");
            }
            if (identity.Specialties is { Count: > 0 })
            {
                sb.Append("\n- 擅长领域: ").Append(string.Join("、", identity.Specialties));
            }
            if (!string.IsNullOrWhiteSpace(identity.PreferredLanguage))
            {
                sb.Append($"\n- 优先使用语言: {identity.PreferredLanguage}");
            }
        }

        private static string StyleHint(string style) => style.ToLowerInvariant() switch
        {
            "casual" => "轻松口语",
            "terse" => "极简,只给结论,少铺垫",
            _ => style,
        };

        private static void AppendEnvironmentSection(StringBuilder sb, string workspaceRoot, string osVersion)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot) && string.IsNullOrWhiteSpace(osVersion)) return;
            sb.Append("\n\n当前环境:");
            if (!string.IsNullOrWhiteSpace(osVersion))
            {
                sb.Append("\n- 操作系统: ").Append(osVersion);
            }
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                sb.Append("\n- 工作区根目录(workspaceRoot): ").Append(workspaceRoot);
                sb.Append("\n- 所有文件工具的相对路径都以这个目录为基准;绝对路径也优先用这个目录下的");
                sb.Append("\n- 除非用户有明确要求,否则优先在根目录或者用户指定的安全目录下操作文件");
            }
        }

        private static void AppendWorkspaceContextSection(StringBuilder sb, WorkspaceContext workspace)
        {
            if (workspace is null) return;
            var hasOwner = !string.IsNullOrWhiteSpace(workspace.Owner);
            var hasProject = !string.IsNullOrWhiteSpace(workspace.ProjectName);
            var hasTags = workspace.Tags is { Length: > 0 };
            if (!hasOwner && !hasProject && !hasTags) return;

            sb.Append("\n\n## 当前项目上下文");
            if (hasProject) sb.Append("\n- 项目: ").Append(workspace.ProjectName);
            if (hasOwner) sb.Append("\n- 协作者: ").Append(workspace.Owner);
            if (hasTags) sb.Append("\n- 标签: ").Append(string.Join(", ", workspace.Tags));
        }

        private static void AppendSkillCatalogSection(StringBuilder sb, string skillCatalog)
        {
            if (string.IsNullOrWhiteSpace(skillCatalog)) return;
            sb.Append("\n\n").Append(skillCatalog);
        }

        // 长期记忆索引段 —— 只列 (category/topic → hook) 一行,完整 content 走 ReadMemory 工具
        //   不附加段:索引为空,告诉 LLM 没有记忆可用
        //   空索引 → 仍提示一下"如果你认为需要长期记忆,可以用 /memory save",免得 LLM 不知道有这功能
        private static void AppendMemoryIndexSection(StringBuilder sb, IReadOnlyList<MemoryIndexLine>? index)
        {
            sb.Append("\n\n## 长期记忆");
            if (index is null || index.Count == 0)
            {
                sb.Append("\n(暂无。可用 /memory save <topic> <content> 手动记录,或在重要事项结束时由系统自动写入。)");
                return;
            }
            sb.Append("\n以下索引列出你之前积累的记忆条目(每行: category/topic → 一行描述)。");
            sb.Append("\n若当前任务可能与某条相关,用 ReadMemory(category, topic) 工具加载完整内容 —— 不要假设,要看一眼再判断。");
            sb.Append("\n索引按时间倒序(最新在前)。");
            foreach (var line in index)
            {
                sb.Append("\n- ").Append(line.Category).Append('/').Append(line.Topic).Append(" → ").Append(line.Hook);
            }
        }
    }
}
