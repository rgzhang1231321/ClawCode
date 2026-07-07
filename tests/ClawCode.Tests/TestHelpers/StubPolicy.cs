using ClawCode.Agents.Tools;

namespace ClawCode.Tests.TestHelpers
{
    /// <summary>
    /// 测试用 stub policy —— 直接返回预设决策,跟 ConfigurablePermissionPolicy 解耦。
    /// Phase X 起,WriteFileTool/EditFileTool 默认 null policy = AllowAllPolicy(Ask),
    ///   所以测试如果只想验证"工具核心逻辑"(读/写/编辑)而不在乎 policy 行为,
    ///   应当传一个 Allow 的 stub,而不是让测试误以为 null 是"默认放行"
    /// </summary>
    public sealed class StubPolicy : ICommandPermissionPolicy
    {
        private readonly CommandDecision _decision;
        public StubPolicy(CommandDecision decision) => _decision = decision;
        public CommandDecision Evaluate(string toolName, string command) => _decision;
    }

    /// <summary>
    /// "测试默认放行"policy —— 跟 AllowAllPolicy 相反(那个返回 Ask)。
    /// 工具核心逻辑的测试用这个,免得被 policy 拦下来影响断言。
    /// </summary>
    public sealed class AllowPolicy : ICommandPermissionPolicy
    {
        public CommandDecision Evaluate(string toolName, string command) => CommandDecision.Allow("test allow-all");
    }
}
