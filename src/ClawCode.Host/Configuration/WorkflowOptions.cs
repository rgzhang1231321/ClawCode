using System;
using System.Collections.Generic;
using ClawCode.Core.Models;

namespace ClawCode.Host.Configuration
{
    /// <summary>
    /// Workflow(多 agent 编排)配置 —— 对应 ~/.clawcode/appsettings.json 的 "Workflow" 顶层节。
    /// </summary>
    /// <remarks>
    /// 绑定方式与其它 *Config 一致:ConfigurationBootstrapper 里
    ///   configRoot.GetSection("Workflow").Bind(appConfig.Workflow);
    /// env var / 文件 / 内建默认三层覆盖照旧(见 ConfigurationBootstrapper.Load 注释)。
    ///
    /// 每个字段都有 sensible default,所以用户完全不配 "Workflow" 节也能启动:
    ///   - Agents 为空 = 没有命名 agent 可供编排(Orchestrate 工具运行期会报"未定义 agent")。
    ///   - MaxConcurrent / DefaultTimeout 走默认值。
    /// 不在此处硬编码任何 agent —— 命名 agent 由用户在 appsettings.json 定义,
    /// 最小可复制示例见仓库根 appsettings.example.json 的 "Workflow" 节。
    /// </remarks>
    public sealed record WorkflowOptions
    {
        /// <summary>
        /// 命名 agent 列表。null / 空 = 未定义任何命名 agent。
        /// 与 Phase 2 的 Team 配置共享同一份"命名 agent"语义(由 NamedAgentRegistry 单例统一管理)。
        /// </summary>
        public List<NamedWorkflowAgent>? Agents { get; init; }

        /// <summary>
        /// concurrent 编排时的最大并发 agent 数。默认 4:兼顾吞吐与 LLM 速率限制。
        /// </summary>
        public int MaxConcurrent { get; init; } = 4;

        /// <summary>
        /// 单次编排的默认超时。默认 5 分钟:多 agent 串行可能较慢,但不至于无限挂起。
        /// spec 未显式给超时时用此值。
        /// </summary>
        public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromMinutes(5);
    }
}
