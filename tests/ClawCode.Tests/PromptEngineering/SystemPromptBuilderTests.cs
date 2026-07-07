using ClawCode.Agents.PromptEngineering;
using ClawCode.Core.Models;
using Xunit;

namespace ClawCode.Tests.PromptEngineering
{
    public class SystemPromptBuilderTests
    {
        private static SystemPromptRequest BuildRequest(
            AgentIdentity? identity = null,
            WorkspaceContext? workspace = null,
            string workspaceRoot = "D:\\code\\ClawCode",
            string osVersion = "Microsoft Windows NT 10.0.19045.0",
            string skillCatalog = "",
            IReadOnlyList<MemoryIndexLine>? memoryIndex = null)
        {
            return new SystemPromptRequest(
                BasePrompt: "你是 ClawCode,一个在用户本地终端运行的自主编码助手。",
                Identity: identity ?? new AgentIdentity(),
                Workspace: workspace ?? new WorkspaceContext(),
                WorkspaceRoot: workspaceRoot,
                OsVersion: osVersion,
                SkillCatalog: skillCatalog,
                MemoryIndex: memoryIndex);
        }

        [Fact]
        public void Build_含身份段_默认ClawCode名字()
        {
            var builder = new SystemPromptBuilder();
            var result = builder.Build(BuildRequest());
            Assert.Contains("## 身份", result);
            Assert.Contains("你的名字是 ClawCode", result);
        }

        [Fact]
        public void Build_Style默认professional不附加语气提示()
        {
            var builder = new SystemPromptBuilder();
            var result = builder.Build(BuildRequest());
            // 默认 professional 不附加 "回答风格" 行(避免冗余)
            Assert.DoesNotContain("回答风格", result);
        }

        [Fact]
        public void Build_Style非默认时附语气提示()
        {
            var builder = new SystemPromptBuilder();
            var identity = new AgentIdentity { Style = "casual" };
            var result = builder.Build(BuildRequest(identity: identity));
            Assert.Contains("回答风格: 轻松口语", result);
        }

        [Fact]
        public void Build_Specialties非空时附特长()
        {
            var builder = new SystemPromptBuilder();
            var identity = new AgentIdentity { Specialties = new[] { "C#/.NET", "AI agent" } };
            var result = builder.Build(BuildRequest(identity: identity));
            Assert.Contains("擅长领域: C#/.NET、AI agent", result);
        }

        [Fact]
        public void Build_Environment段含workspaceRoot和OS()
        {
            var builder = new SystemPromptBuilder();
            var result = builder.Build(BuildRequest(workspaceRoot: "D:\\proj\\foo", osVersion: "Microsoft Windows NT 10.0.19045.0"));
            Assert.Contains("当前环境:", result);
            Assert.Contains("操作系统: Microsoft Windows NT 10.0.19045.0", result);
            Assert.Contains("工作区根目录(workspaceRoot): D:\\proj\\foo", result);
            Assert.Contains("所有文件工具的相对路径都以这个目录为基准", result);
        }

        [Fact]
        public void Build_WorkspaceContext有ProjectName时附项目段()
        {
            var builder = new SystemPromptBuilder();
            var ws = new WorkspaceContext { ProjectName = "ClawCode", Owner = "dev", Tags = new[] { "ai", "cli" } };
            var result = builder.Build(BuildRequest(workspace: ws));
            Assert.Contains("## 当前项目上下文", result);
            Assert.Contains("项目: ClawCode", result);
            Assert.Contains("协作者: dev", result);
            Assert.Contains("标签: ai, cli", result);
        }

        [Fact]
        public void Build_空WorkspaceContext不附项目段()
        {
            var builder = new SystemPromptBuilder();
            var result = builder.Build(BuildRequest(workspace: new WorkspaceContext()));
            // Owner / ProjectName 都空 + Tags 空 → 不附加段
            Assert.DoesNotContain("## 当前项目上下文", result);
        }

        [Fact]
        public void Build_SkillCatalog非空时追加段()
        {
            var builder = new SystemPromptBuilder();
            var catalog = "## 当前可用技能\n- name: foo\n  描述: bar";
            var result = builder.Build(BuildRequest(skillCatalog: catalog));
            Assert.Contains(catalog, result);
        }

        [Fact]
        public void Build_SkillCatalog空时不附加段()
        {
            var builder = new SystemPromptBuilder();
            var result = builder.Build(BuildRequest(skillCatalog: ""));
            // 空字符串不应在尾部追加空白
            Assert.False(result.EndsWith("\n\n"));
        }

        [Fact]
        public void Build_BasePrompt总在最前()
        {
            var builder = new SystemPromptBuilder();
            var basePrompt = "你是 ClawCode,一个在用户本地终端运行的自主编码助手。";
            var result = builder.Build(BuildRequest());
            Assert.StartsWith(basePrompt, result);
        }

        [Fact]
        public void Build_段顺序_身份在环境之前()
        {
            var builder = new SystemPromptBuilder();
            var identity = new AgentIdentity { Style = "terse", Specialties = new[] { "C#" } };
            var result = builder.Build(BuildRequest(identity: identity));
            var idxIdentity = result.IndexOf("## 身份");
            var idxEnv = result.IndexOf("当前环境:");
            Assert.True(idxIdentity >= 0 && idxEnv >= 0, "两段都应存在");
            Assert.True(idxIdentity < idxEnv, "身份段必须在环境段之前");
        }

        [Fact]
        public void Build_空BasePrompt抛参数异常()
        {
            var builder = new SystemPromptBuilder();
            var req = BuildRequest() with { BasePrompt = "" };
            Assert.Throws<ArgumentException>(() => builder.Build(req));
        }

        // ============== 长期记忆索引段 ==============

        [Fact]
        public void Build_无MemoryIndex_显示暂无兜底()
        {
            var builder = new SystemPromptBuilder();
            var result = builder.Build(BuildRequest(memoryIndex: null));
            Assert.Contains("## 长期记忆", result);
            Assert.Contains("(暂无", result);
        }

        [Fact]
        public void Build_空MemoryIndex列表_也显示暂无兜底()
        {
            var builder = new SystemPromptBuilder();
            var result = builder.Build(BuildRequest(memoryIndex: new List<MemoryIndexLine>()));
            Assert.Contains("## 长期记忆", result);
            Assert.Contains("(暂无", result);
        }

        [Fact]
        public void Build_有MemoryIndex_逐行列出()
        {
            var builder = new SystemPromptBuilder();
            var index = new List<MemoryIndexLine>
            {
                new("sessions", "abc123", "项目 ClawCode;首条请求: 重构 ChatLoop"),
                new("user-prefs", "lang", "用户偏好中文交流"),
            };
            var result = builder.Build(BuildRequest(memoryIndex: index));
            Assert.Contains("## 长期记忆", result);
            Assert.Contains("ReadMemory(category, topic)", result);
            Assert.Contains("sessions/abc123 → 项目 ClawCode;首条请求: 重构 ChatLoop", result);
            Assert.Contains("user-prefs/lang → 用户偏好中文交流", result);
        }

        [Fact]
        public void Build_MemoryIndex在所有动态段之后()
        {
            // 顺序:BasePrompt → Identity → Environment → Workspace → SkillCatalog → MemoryIndex
            var builder = new SystemPromptBuilder();
            var ws = new WorkspaceContext { ProjectName = "ClawCode" };
            var result = builder.Build(BuildRequest(
                workspace: ws,
                skillCatalog: "## 技能",
                memoryIndex: new List<MemoryIndexLine> { new("c", "t", "h") }));
            var idxWS = result.IndexOf("## 当前项目上下文");
            var idxSC = result.IndexOf("## 技能");
            var idxMI = result.IndexOf("## 长期记忆");
            Assert.True(idxWS < idxSC, "Workspace 在 SkillCatalog 前");
            Assert.True(idxSC < idxMI, "SkillCatalog 在 MemoryIndex 前");
        }
    }
}
