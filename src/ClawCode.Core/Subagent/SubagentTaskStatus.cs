using System;

namespace ClawCode.Core.Subagent
{
    /// <summary>
    /// 后台 subagent 任务的六种状态(字符串常量,跟 <see cref="TodoStatuses"/> 同模式 —— JSON friendly)。
    /// </summary>
    /// <remarks>
    /// 状态机:
    ///   Pending --&gt; Running --&gt; Completed
    ///                       \-&gt; Failed
    ///                       \-&gt; Cancelled (来自 <see cref="SubagentStop"/> 或 <see cref="SubagentTaskRegistry.DisposeAllAsync"/>)
    ///                       \-&gt; TimedOut (来自内部 watchdog 计时)
    ///
    /// 整个生命周期里 entry 不会被驱逐(完成也驻留,直到 <see cref="SubagentStop"/> 显式移除或 ChatLoop 退出),
    /// LLM 可能在完成后 30s 才来 <c>SubagentOutput</c>,entry 必须在。
    /// </remarks>
    public static class SubagentTaskStatus
    {
        /// <summary>entry 已新建,Task 还没真开始跑(Launch 后极短瞬间)。</summary>
        public const string Pending = "pending";

        /// <summary>Task.Run 已派发,handle.RunAsync 进行中。</summary>
        public const string Running = "running";

        /// <summary>handle 返回 Success=true,Normal 收尾。</summary>
        public const string Completed = "completed";

        /// <summary>handle 抛异常 / 返回 Success=false(digest 含 [Subagent failed: ...])。</summary>
        public const string Failed = "failed";

        /// <summary>用户调 <c>SubagentStop</c> 主动取消,或 ChatLoop 退出。</summary>
        public const string Cancelled = "cancelled";

        /// <summary>超过 timeoutSeconds? 设定值,内部 watchdog CTS.Cancel()。</summary>
        public const string TimedOut = "timed_out";
    }
}
