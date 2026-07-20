using System;

namespace ClawCode.Host.Configuration
{
    /// <summary>
    /// Team(进程内多 agent 通信)配置 —— 对应 ~/.clawcode/appsettings.json 的 "Team" 顶层节。Phase 2.5 引入。
    /// </summary>
    /// <remarks>
    /// 绑定方式与其它 *Options 一致:ConfigurationBootstrapper 里
    ///   configRoot.GetSection("Team").Bind(appConfig.Team);
    /// env var / 文件 / 内建默认三层覆盖照旧(见 ConfigurationBootstrapper.Load 注释)。
    ///
    /// **不重复定义命名 agent**(plan §2.5 + §1.5 硬约束):
    ///   命名 agent 字典统一在 <see cref="WorkflowOptions.Agents"/>,由 NamedAgentRegistry 单例管理,
    ///   Workflow 与 Team 共享同一份。TeamOptions **只**承载 timeout / 并发上限等 team 特有 config,
    ///   **绝不**重复 <c>Agents: List&lt;NamedAgent&gt;</c> 字段。
    ///
    /// 每个字段都有 sensible default,用户完全不配 "Team" 节也能启动。
    /// </remarks>
    public sealed record TeamOptions
    {
        /// <summary>
        /// team 内并发运行的 agent 上限。默认 8:兼顾吞吐与 LLM 速率限制。
        /// </summary>
        public int MaxConcurrent { get; init; } = 8;

        /// <summary>
        /// team 操作(如后台 agent 推理)的默认总超时。默认 5 分钟。
        /// </summary>
        public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// AwaitReply 未显式给 timeoutSeconds 时的默认等待回复超时。默认 60 秒。
        /// </summary>
        public TimeSpan DefaultReplyTimeout { get; init; } = TimeSpan.FromSeconds(60);
    }
}
