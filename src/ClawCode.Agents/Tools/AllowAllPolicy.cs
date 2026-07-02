using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// "空配置"兜底策略 —— 没注册 ConfigurablePermissionPolicy 时用它。
    /// 所有命令都返回 Ask,逼着用户过 approval(如果 approval 也没注册,就拒绝)。
    /// </summary>
    /// <remarks>
    /// 为什么不是 Allow:Phase 6 是"把 shell 跑起来",但生产级默认不能裸奔。
    /// Allow 模式 = LLM 想跑啥跑啥,出事自己负责 —— 不符合 "生产级软件" 目标。
    /// Ask 模式 = 默认全问,用户要么写白名单(转 ConfigurablePermissionPolicy),
    /// 要么挨条确认(Workflow 慢但安全)。
    /// 
    /// Phase 6 起步可以先用这个,Phase 9 引入 appsettings.json 后替换成 ConfigurablePermissionPolicy。
    /// </remarks>
    public sealed class AllowAllPolicy : ICommandPermissionPolicy
    {
        public CommandDecision Evaluate(string toolName, string command)
        {
            // 不做白名单/黑名单匹配,无脑 Ask
            // 跟名字 "AllowAll" 略反直觉 —— 历史命名包袱,改名字会破坏 API 兼容性
            // 实际语义是"全问",不是"全放"
            return CommandDecision.Ask("no policy configured; requires explicit approval");
        }
    }
}
