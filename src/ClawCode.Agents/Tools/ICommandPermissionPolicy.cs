using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 命令权限策略 —— 决定"这条 shell 命令让不让跑"。
    /// Phase 6 第一块基石,在 ProcessRunner/BashTool 之前先建。
    /// </summary>
    /// <remarks>
    /// 跟 IFrameworkApprovalCallback 的区别(Phase 5 那块别忘了):
    ///   IFrameworkApprovalCallback   决定"越界文件/越界目录"问不问用户
    ///   ICommandPermissionPolicy     决定"这条命令本身"该不该跑
    /// 两个接口解耦:policy 是声明式的(配置驱动),approval 是交互式的(运行时)
    /// 
    /// 三态决策(不只是 bool):
    ///   Allow  直通,不再问用户
    ///   Deny   直接挡,不问用户,不跑命令,LLM 看到 "[Blocked]"
    ///   Ask    必须问用户,跑命令之前先弹窗;approval 没注册就拒绝(安全默认)
    /// 为什么用 Ask 而不是 bool:有时候"这条命令需要人看一眼"(比如 `git push`),
    /// 自动放行太鲁莽,自动拒绝太死板 —— 交给人判断
    /// </remarks>
    public interface ICommandPermissionPolicy
    {
        CommandDecision Evaluate(string toolName, string command);
    }

    /// <summary>
    /// 策略决策结果(枚举 + 原因)
    /// </summary>
    /// <param name="Verdict">Allow / Deny / Ask 三选一</param>
    /// <param name="Reason">给 LLM / 用户看的原因(LLM 据此调整策略)</param>
    public readonly record struct CommandDecision(CommandVerdict Verdict, string? Reason = null)
    {
        public static CommandDecision Allow(string? reason = null) => new(CommandVerdict.Allow, reason);
        public static CommandDecision Deny(string? reason = null) => new(CommandVerdict.Deny, reason);
        public static CommandDecision Ask(string? reason = null) => new(CommandVerdict.Ask, reason);
    }

    public enum CommandVerdict
    {
        Allow,
        Deny,
        Ask,
    }
}
