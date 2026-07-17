namespace ClawCode.Host
{
    /// <summary>
    /// 欢迎屏要展示的启动上下文 -- Host 装配期填好后传给 TUI 的 ChatLoop。
    /// </summary>
    /// <remarks>
    /// Phase 2 之前此类型定义在 <c>ClawCode.TUI.Rendering.ChatDisplay.cs</c> 末尾,
    /// 跟 Spectre 实现绑在一起。Phase 2 抽装配层时,把它移到 <c>ClawCode.Host</c>:
    ///   - 数据本身没有任何 Spectre 依赖(纯 record)
    ///   - BuiltHost record 要暴露 WelcomeInfo 给 TUI 用(渲染欢迎屏)
    ///   - 跟 SessionStore / DecisionLogStore 一起,作为"装配期构造的纯数据"留在 Host
    /// </remarks>
    public sealed record WelcomeInfo
    {
        public string AppName { get; init; } = "ClawCode";
        public string WorkspaceRoot { get; init; } = "";
        public string Model { get; init; } = "";
        public string Endpoint { get; init; } = "";
        public int ToolCount { get; init; }
        // MCP 加载情况:成功连接的 server 数 + 它们贡献的工具数(欢迎屏单列一行)
        public int McpServerCount { get; init; }
        public int McpToolCount { get; init; }
        // Skills 加载情况:合并去重后的技能总数
        public int SkillCount { get; init; }
    }
}
