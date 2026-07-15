using ClawCode.Core.Models;

namespace ClawCode.Core.Interfaces
{
    /// <summary>
    /// todo 状态存储契约 —— 内存存储当前 todo 列表,供 TodoWriteTool 写入、ClawCode 读取后注入每轮 reminder。
    /// </summary>
    /// <remarks>
    /// 为什么放在 Core:
    ///   契约(接口 + 模型)归 Core,实现归 Agents —— 跟 <see cref="IOutputTruncator"/> / OutputTruncator 同款分层。
    ///   Core 不引用 Agents(单向依赖),TUI/Tests 可直接 mock <see cref="ITodoStore"/> 而不需要引入 Agents 项目。
    /// <para>
    /// 生命周期:
    ///   内存存储,跟 ChatLoop 一致 —— 不持久化到磁盘(对标 Claude Code,任务清单是会话级短期记忆)。
    ///   退出 ChatLoop 时随 TodoStore 实例 GC 释放,无需清理。
    /// </para>
    /// <para>
    /// 线程安全:
    ///   接口本身**不承诺**线程安全(由实现决定)。TodoWriteTool 和 ClawCode 可能在不同线程读/写
    ///   (TodoWrite 工具回调在 MAF 中间件线程,reminder 注入在 SendAsync 调用栈),实现必须保证
    ///   GetAll / Replace / Clear 互相可见。生产实现 <c>TodoStore</c>(Agents 层)用 lock 保护 List。
    /// </para>
    /// </remarks>
    public interface ITodoStore
    {
        /// <summary>
        /// 取当前所有 todo 的快照 —— 应当返回独立副本(调用方修改不影响 store)。
        /// 返回空列表表示"还没建过 todo"(reminder 注入逻辑据此跳过)。
        /// </summary>
        IReadOnlyList<TodoItem> GetAll();

        /// <summary>
        /// 覆盖式替换整个 todo 列表 —— 不是 merge,不是 append。LLM 每次 TodoWrite 都传完整数组。
        /// 调用方传入 null 或空集合视作"清空"(实现可选择性拒绝,本接口不约束)。
        /// </summary>
        void Replace(IReadOnlyList<TodoItem> todos);

        /// <summary>
        /// 清空 todo 列表 —— 跟 Replace([]) 语义等价,提供独立方法便于 reminder 注入逻辑明确表达意图。
        /// </summary>
        void Clear();
    }
}