using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using System.Collections.Generic;

namespace ClawCode.Agents
{
    /// <summary>
    /// <see cref="ITodoStore"/> 的内存实现 -- 跟 ChatLoop 生命周期一致,不持久化。
    /// 线程安全:用 <see cref="object"/> lock 保护内部 <see cref="List{T}"/>(List 不是线程安全的,
    /// TodoWrite 工具回调在 MAF 中间件线程、reminder 注入在 SendAsync 调用栈,可能跨线程读写)。
    /// </summary>
    /// <remarks>
    /// 装配(Program.cs Phase 4):
    ///   单例 -- 被 TodoWriteTool(写)+ ClawCode(读,每轮 reminder)共享。
    ///   简单 new 即可,不进配置容器(它没依赖、没生命周期 hook)。
    /// <para>
    /// 不持久化:
    ///   todo 是会话级短期记忆(对标 Claude Code -- 退出 CLI 任务清单清空)。
    ///   不写文件、不序列化、不挂事件通知 -- reminder 由 ClawCode 每轮主动 <see cref="GetAll"/> 拉,不是 push。
    /// </para>
    /// <para>
    /// 为什么不用 <c>ConcurrentBag</c> / <c>ImmutableList</c>:
    ///   ConcurrentBag 顺序不保证(GetAll 要稳定顺序供 reminder 渲染);
    ///   ImmutableList 每次 Replace 都新建对象,无谓分配(lock + List.ToArray 快照成本更低,因为 todo 列表通常 &lt; 20 项)。
    /// </para>
    /// </remarks>
    public sealed class TodoStore : ITodoStore
    {
        // List<TodoItem> 不是线程安全的 -- 所有读写都走 _lock 保护
        private readonly List<TodoItem> _todos = new();
        private readonly object _lock = new();

        /// <summary>
        /// 取当前 todo 的快照 -- 返回独立数组(_todos.ToArray()),调用方修改不影响 store。
        /// 空 List(尚未 TodoWrite 过)返回空数组,reminder 注入逻辑据此跳过。
        /// </summary>
        public IReadOnlyList<TodoItem> GetAll()
        {
            lock (_lock)
            {
                // ToArray() 复制 -- 调用方拿到独立副本,遍历期间 store 被 Replace 不影响快照
                return _todos.ToArray();
            }
        }

        /// <summary>
        /// 覆盖式替换整个 todo 列表 -- 先 Clear 再 AddRange,整体在一个 lock 内完成(原子可见性)。
        /// 传 null / 空集合:Clear 等价语义(本实现不拒绝 -- Clear 是合法操作)。
        /// </summary>
        /// <param name="todos">完整 todo 数组(包含未变的项);null 或空表示清空。</param>
        public void Replace(IReadOnlyList<TodoItem> todos)
        {
            lock (_lock)
            {
                _todos.Clear();
                if (todos is not null)
                {
                    // AddRange 接受 IEnumerable -- IReadOnlyList<TodoItem> 兼容
                    _todos.AddRange(todos);
                }
            }
        }

        /// <summary>
        /// 清空 todo 列表 -- 跟 Replace(null / []) 语义等价,提供独立方法便于明确表达"清空"意图。
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _todos.Clear();
            }
        }
    }
}