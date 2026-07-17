
namespace ClawCode.Core.PlanMode
{
    /// <summary>
    /// Plan mode 状态 -- 内存单例,跟 ChatLoop 生命周期一致。
    /// EnterPlanMode 工具调 <see cref="Enter"/> 翻 active=true;
    /// ExitPlanMode approve 后调 <see cref="Exit"/> 翻回;reject 保留 active(LLM 继续优化)。
    /// 写工具门禁调 <see cref="IsPlanModeActive"/> 决定是否拒。
    /// </summary>
    /// <remarks>
    /// 线程安全:用 <see cref="object"/> lock 保护 5 个字段(active / planId / plan / enteredAt / planFilePath)。
    /// 字段都简单(<c>bool</c> + <c>string?</c> + <c>DateTimeOffset?</c>),<c>lock</c> 比 <c>Interlocked</c> + 引用类型更直白。
    /// <para>
    /// 为什么不是 <c>Immutable</c> / value type:状态机有"翻转"语义,Enter/Exit 之间是 in-place 修改,
    /// 新对象每次得让所有引用方重拿到,反而比 lock 麻烦。
    /// </para>
    /// <para>
    /// PlanId:Enter 时生成 6 字符 base36 短 ID,用于构造 <c>plan-{planId}.md</c> 文件路径。
    /// 同一次 plan mode 会话(Enter -> reject -> 再 ExitPlanMode,期间没 Exit)用同一份 PlanId,
    /// 文件覆盖写 -- 对应用户选择"reject 后覆盖同文件"。Exit 后清 PlanId,下次 Enter 重新生成。
    /// </para>
    /// <para>
    /// 装配(Program.cs Phase 7):
    ///   <c>var planModeState = new PlanModeState();</c> -- 传给 <see cref="ClawCode.Agents.Tools.EnterPlanModeTool"/>、
    ///   <see cref="ClawCode.Agents.Tools.ExitPlanModeTool"/>、以及 5 个写工具门禁。
    /// </para>
    /// </remarks>
    public sealed class PlanModeState
    {
        // base36 字母表 -- 跟 SubagentTaskRegistry.GenerateTaskId 同款
        //   LLM token 友好(全小写字母+数字),碰撞概率可忽略(36^6 ≈ 21 亿)
        private const string Base36Alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";

        private readonly object _lock = new();
        private bool _isActive;
        private string? _planId;
        private string? _planContent;
        private string? _planFilePath;
        private DateTimeOffset? _enteredAt;

        /// <summary>
        /// Plan mode 是否激活 -- 写工具门禁只看这个 bool。
        /// 内部用 lock 快照读,调用方无需额外同步。
        /// </summary>
        public bool IsPlanModeActive()
        {
            lock (_lock)
            {
                return _isActive;
            }
        }

        /// <summary>
        /// 进入 plan mode -- 设 active=true,记时间,生成新 PlanId。
        /// 幂等(已 active 时只刷新时间不抛),但 PlanId 不重新生成(保留上一次的)。
        /// ExitPlanMode reject 路径不会调 <see cref="Exit"/>,所以 Enter 重复调在 reject 后才合理:LLM
        /// 收到反馈重新设计完再调一次 Enter,语义当"重启"。
        /// </summary>
        /// <remarks>
        /// PlanId 只在 active=false 转 true 时生成 -- 同一次会话内多次调 Enter 不换 ID,
        /// 这样 ExitPlanMode 多次 Exit(reject 后重试)写到同一个文件,符合"覆盖同文件"策略。
        /// </remarks>
        public void Enter()
        {
            lock (_lock)
            {
                // 只在第一次进入时生成 PlanId -- reject 后 LLM 再调 Enter 不会换 ID
                if (!_isActive)
                {
                    _planId = GeneratePlanId();
                }
                _isActive = true;
                _enteredAt = DateTimeOffset.UtcNow;
            }
        }

        /// <summary>
        /// 退出 plan mode -- 清 active / plan / time / planId。
        /// 仅 ExitPlanMode approve 路径调。
        /// 调用方负责确保这是真正批准(本类不感知 approval callback)。
        /// </summary>
        /// <remarks>
        /// 注意:文件本身留在磁盘上(由 PlanFileStore 管理,不在这清)。
        /// 这里只清内存状态 -- 下次 Enter 会生成新 PlanId + 新文件路径。
        /// </remarks>
        public void Exit()
        {
            lock (_lock)
            {
                _isActive = false;
                _planId = null;
                _planContent = null;
                _planFilePath = null;
                _enteredAt = null;
            }
        }

        /// <summary>
        /// 存 plan 内容 -- 仅在 active 时可调,inactive 调抛 <see cref="InvalidOperationException"/>
        /// (防止"没进 plan mode 就想塞计划"的逻辑错误)。
        /// </summary>
        /// <param name="plan">完整 markdown 计划文本,非空。</param>
        public void SetPlan(string plan)
        {
            if (plan is null)
                throw new ArgumentNullException(nameof(plan));
            if (string.IsNullOrWhiteSpace(plan))
                throw new ArgumentException("Plan content cannot be null or empty.", nameof(plan));

            lock (_lock)
            {
                if (!_isActive)
                    throw new InvalidOperationException(
                        "Cannot SetPlan when plan mode is not active. Call Enter first.");
                _planContent = plan;
            }
        }

        /// <summary>
        /// 取 plan 内容快照(inactive 时返 null)。给 UI / TracePanel 渲染用。
        /// </summary>
        public string? GetPlan()
        {
            lock (_lock)
            {
                return _planContent;
            }
        }

        /// <summary>
        /// 取当前 plan mode 会话的短 ID(inactive 时返 null)。
        /// 形如 "a3f9k2"(6 字符 base36,小写)。
        /// 用于构造 <c>plan-{planId}.md</c> 文件名 -- 同一次会话内稳定,reject 后再 Enter 不变,
        /// Exit 后清 null,下次 Enter 重新生成。
        /// </summary>
        public string? GetPlanId()
        {
            lock (_lock)
            {
                return _planId;
            }
        }

        /// <summary>
        /// 取当前 plan 落盘文件路径(inactive 或未写过时返 null)。
        /// ExitPlanModeTool 在 PlanFileStore.Write 返回路径后调本方法 set。
        /// 给 UI / 后续引用展示用(返回值含完整路径字符串)。
        /// </summary>
        public string? GetPlanFilePath()
        {
            lock (_lock)
            {
                return _planFilePath;
            }
        }

        /// <summary>
        /// 设置 plan 文件路径 -- PlanFileStore.Write 后由 ExitPlanModeTool 调。
        /// 仅在 active 时可调(跟 SetPlan 同款防御)。
        /// </summary>
        public void SetPlanFilePath(string path)
        {
            if (path is null)
                throw new ArgumentNullException(nameof(path));
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Plan file path cannot be null or empty.", nameof(path));

            lock (_lock)
            {
                if (!_isActive)
                    throw new InvalidOperationException(
                        "Cannot SetPlanFilePath when plan mode is not active. Call Enter first.");
                _planFilePath = path;
            }
        }

        /// <summary>
        /// 取进入 plan mode 的 UTC 时间(inactive 时返 null)。给 TracePanel "elapsed since enter" 用。
        /// </summary>
        public DateTimeOffset? GetEnteredAt()
        {
            lock (_lock)
            {
                return _enteredAt;
            }
        }

        /// <summary>"plan-" + 6 字符 base36,Random.Shared 比较稳。</summary>
        /// <remarks>
        /// 跟 <c>SubagentTaskRegistry.GenerateTaskId</c> 同款 -- 不复用是静态字段在不同 assembly,
        /// base36 短 ID 生成独立一份,演进互不影响。
        /// </remarks>
        private static string GeneratePlanId()
        {
            Span<char> buf = stackalloc char[6];
            for (int i = 0; i < 6; i++)
            {
                buf[i] = Base36Alphabet[Random.Shared.Next(Base36Alphabet.Length)];
            }
            return new string(buf);
        }
    }
}
