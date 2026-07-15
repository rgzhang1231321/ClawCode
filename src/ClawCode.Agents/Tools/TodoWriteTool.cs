using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// TodoWrite 工具 -- LLM 用来维护"任务清单"的入口,覆盖式更新。
    /// </summary>
    /// <remarks>
    /// 设计(对标 Claude Code 的 TodoWrite):
    ///   单工具,不拆 TaskCreate/Get/List/Update -- LLM 每次传完整 todos 数组,本工具整体替换 store。
    ///   下一轮 <c>ClawCode.SendAsync</c> 会从 store 读出当前 todo,拼成 <c>&lt;system-reminder&gt;</c> 注入 LLM,
    ///   替代 Get/List 工具(避免 LLM 多轮 tool-call 浪费 token)。
    ///
    /// 工具名 = "TodoWrite" -- 显式传给 <see cref="AIFunctionFactory.Create"/>(否则 M.E.AI 默认用方法名
    ///   "TodoWriteAsync" 去 Async 后缀 -> "TodoWrite",恰好跟预期一致,但显式传更稳:防以后改方法名破坏 LLM prompt 里的引用)。
    ///
    /// 永远不抛:
    ///   参数校验失败 / in_progress &gt; 1 / store 异常 -- 一律返回带 <c>[Error]</c> 前缀的字符串,让 LLM 自我纠错
    ///   (抄 <see cref="SubagentTool"/> 的 [Error] 约定,跟 BashTool [Blocked] / [Exec Error] 同款)。
    ///
    /// 不在 Core 依赖:
    ///   TodoWriteTool 引用 <see cref="ITodoStore"/>(Core) + 模型(Core),Core 不知道 TodoWriteTool 存在 -- 边界清晰。
    ///   TUI 装配 TodoStore(单例)+ TodoWriteTool(注入 store)一起(Program.cs Phase 4)。
    /// </remarks>
    public sealed class TodoWriteTool
    {
        private readonly ITodoStore _store;

        /// <summary>
        /// 构造 TodoWrite 工具。store 必传 -- 没有存储就调用工具无意义(测试场景也走 fake store)。
        /// </summary>
        /// <param name="store">todo 状态存储(内存单例,跟 ChatLoop 共享)。</param>
        /// <exception cref="ArgumentNullException">store 为 null。</exception>
        public TodoWriteTool(ITodoStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>
        /// 注册为 M.E.AI 工具的工厂方法。供 Program.cs / 测试用。
        /// 显式传 name="TodoWrite" -- 跟 Claude Code 工具约定一致。
        /// </summary>
        /// <param name="store">todo 状态存储(单例,被工具和 reminder 注入共享)。</param>
        /// <returns>包装 <see cref="TodoWriteAsync"/> 的 AIFunction。</returns>
        public static AIFunction Create(ITodoStore store)
        {
            return AIFunctionFactory.Create(
                new TodoWriteTool(store).TodoWriteAsync,
                name: "TodoWrite",
                description: "Update the todo list to track progress on multi-step tasks. " +
                    "Pass the COMPLETE list each time (this is a full overwrite, not an incremental update -- the previous list is discarded). " +
                    "Each item has: content (imperative form, e.g. \"Fix auth bug\"), activeForm (present continuous, e.g. \"Fixing auth bug\"), " +
                    "status (pending | in_progress | completed). Rules: at most ONE item can be in_progress at a time; " +
                    "mark items completed IMMEDIATELY when the corresponding work is done; use this for tasks with 3+ steps. " +
                    "Returns a summary line showing item counts by status.");
        }

        /// <summary>
        /// 覆盖式更新 todo 列表 -- 整体替换 store,不是局部 merge。
        /// </summary>
        /// <param name="todos">
        /// 完整的 todo 数组 -- LLM 必须传当前所有 todo(包括未变的项),本工具整体替换前一次的列表。
        /// 每项 content / activeForm 必须非空,status 必须是 <see cref="TodoStatus"/> 三值之一;最多 1 个 in_progress。
        /// </param>
        /// <param name="cancellationToken">取消令牌(透传给底层 store;内存 store 实际不阻塞,本工具也不 await 外部 I/O)。</param>
        /// <returns>带统计信息的确认字符串(成功),或带 [Error] 前缀的失败描述(永不抛异常)。</returns>
        [Description("Update the todo list to track progress on multi-step tasks. " +
            "Pass the COMPLETE list each time -- this is a full overwrite of the previous list (not incremental). " +
            "Each item must have non-empty content (imperative form, e.g. \"Fix bug\"), non-empty activeForm (present continuous, e.g. \"Fixing bug\"), " +
            "and status (pending | in_progress | completed). At most ONE item can be in_progress at a time.")]
        public Task<string> TodoWriteAsync(
            [Description("Complete todo array. Each item: { content: string (imperative), activeForm: string (present continuous), status: 'pending'|'in_progress'|'completed' }. " +
                "Pass ALL current todos every call -- the list is fully replaced, not merged.")]
            IReadOnlyList<TodoItem> todos,
            CancellationToken cancellationToken = default)
        {
            // 1) null / 空数组兜底:LLM 必须传完整列表,空列表没有信息量
            //    不当作"清空"语义 -- 清空有专门的语义(用户完成全部任务,自己再决定),null/[] 视作 LLM 出 bug
            if (todos is null || todos.Count == 0)
            {
                return Task.FromResult("[Error] TodoWrite requires a non-empty 'todos' array.");
            }

            // 2) 每项 content / activeForm 非空校验 -- 错误消息带索引,方便 LLM 定位是第几项出错
            for (int i = 0; i < todos.Count; i++)
            {
                var item = todos[i];
                if (string.IsNullOrWhiteSpace(item.Content))
                {
                    return Task.FromResult($"[Error] TodoWrite todos[{i}].content is empty.");
                }
                if (string.IsNullOrWhiteSpace(item.ActiveForm))
                {
                    return Task.FromResult($"[Error] TodoWrite todos[{i}].activeForm is empty.");
                }
                // 2.5) status 必须是 pending / in_progress / completed 三个合法值之一
                //      TodoItem.Status 是 string 而非 enum:JSON 反序列化天然透传 snake_case 字符串
                //      (LLM 写 "in_progress",C# 直接拿到 "in_progress",不需要 enum converter)
                //      但仍要校验字符串合法,防止 LLM 写 "in-progress" / "inProgress" / 空串
                if (!TodoStatuses.IsValid(item.Status))
                {
                    return Task.FromResult(
                        $"[Error] TodoWrite todos[{i}].status '{item.Status}' is invalid. " +
                        $"Must be one of: '{TodoStatuses.Pending}', '{TodoStatuses.InProgress}', '{TodoStatuses.Completed}'.");
                }
            }

            // 3) 约束:in_progress 最多 1 个(对标 Claude Code -- 同一时间只做一件事)
            //    多了会让 reminder 渲染混乱 + 跟"专注"原则相悖
            //    注意:Ordinal 比较 -- TodoItem.Status 是 raw string,LLM 故意写 "InProgress"(PascalCase)
            //    会被 IsValid 拒掉,所以到这里一定是合法 snake_case
            int inProgressCount = todos.Count(t => t.Status == TodoStatuses.InProgress);
            if (inProgressCount > 1)
            {
                return Task.FromResult($"[Error] At most one todo can be in_progress at a time, got {inProgressCount}.");
            }

            // 4) 覆盖式替换 -- 直接整体写 store,不做任何 merge / id 匹配
            try
            {
                _store.Replace(todos);
            }
            catch (Exception ex)
            {
                // store 异常兜底(锁竞争 / 实现错误):包成 [Error],不让 LLM 看到 stack trace
                return Task.FromResult($"[Error] TodoWrite failed to persist todos: {ex.GetType().Name}: {ex.Message}");
            }

            // 5) 返回统计字符串 -- 让 LLM 一眼看到"写入了 N 项,X 待办 / Y 进行中 / Z 完成"
            //    不返回 store.GetAll()(由 reminder 每轮注入,工具不需要重复读)
            int pending = todos.Count(t => t.Status == TodoStatuses.Pending);
            int completed = todos.Count(t => t.Status == TodoStatuses.Completed);
            return Task.FromResult(
                $"Todos updated: {todos.Count} items ({pending} pending, {inProgressCount} in_progress, {completed} completed).");
        }
    }
}