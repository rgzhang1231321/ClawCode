using ClawCode.Agents.Tools;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// TodoWriteTool 单元测试 -- 验证覆盖式更新 / 参数校验 / in_progress 约束 / 错误前缀。
    /// 不依赖 FakeChatClient(工具不调 LLM),用 private 嵌套 FakeTodoStore 抄 BashToolTests.cs:13 的模式。
    /// 永不抛:校验失败一律返带 [Error] 前缀的字符串(抄 SubagentToolTests.cs:110-143 套路)。
    /// </summary>
    public class TodoWriteToolTests
    {
        // ============================================================================
        // 1) 正常调用:3 个 todo(2 pending + 1 in_progress) -> 统计字符串 + store 写入 3 条
        // ============================================================================
        [Fact]
        public async Task TodoWrite_正常调用_返回统计字符串并写入Store()
        {
            var store = new FakeTodoStore();
            var tool = new TodoWriteTool(store);

            var todos = new List<TodoItem>
            {
                new("Fix auth bug", "Fixing auth bug", TodoStatuses.Pending),
                new("Add tests", "Adding tests", TodoStatuses.Pending),
                new("Update docs", "Updating docs", TodoStatuses.InProgress),
            };

            var result = await tool.TodoWriteAsync(todos, CancellationToken.None);

            Assert.Contains("Todos updated: 3 items", result);
            Assert.Contains("2 pending", result);
            Assert.Contains("1 in_progress", result);
            Assert.Contains("0 completed", result);
            Assert.Equal(3, store.GetAll().Count);
        }

        // ============================================================================
        // 2) 空 todos 数组 -> [Error],store 没被改
        // ============================================================================
        [Fact]
        public async Task TodoWrite_空数组_返回Error且不改Store()
        {
            var store = new FakeTodoStore();
            // 预填一条,验证空数组调用不会清掉它(工具走 [Error] 路径,根本没碰 store)
            store.Stored.Add(new TodoItem("Pre", "Pre-ing", TodoStatuses.Pending));
            var tool = new TodoWriteTool(store);

            var result = await tool.TodoWriteAsync(new List<TodoItem>(), CancellationToken.None);

            Assert.Contains("[Error]", result);
            Assert.Contains("non-empty", result);
            // store 不变 -- 仍是预填的 1 条
            Assert.Single(store.GetAll());
        }

        // ============================================================================
        // 3) null todos -> [Error],store 没被改
        // ============================================================================
        [Fact]
        public async Task TodoWrite_nullTodos_返回Error且不改Store()
        {
            var store = new FakeTodoStore();
            store.Stored.Add(new TodoItem("Pre", "Pre-ing", TodoStatuses.Pending));
            var tool = new TodoWriteTool(store);

            var result = await tool.TodoWriteAsync(null!, CancellationToken.None);

            Assert.Contains("[Error]", result);
            Assert.Contains("non-empty", result);
            Assert.Single(store.GetAll());
        }

        // ============================================================================
        // 4) 任意 item.Content 空 -> [Error] todos[i].content is empty
        // ============================================================================
        [Fact]
        public async Task TodoWrite_content空_返回Error带索引()
        {
            var store = new FakeTodoStore();
            var tool = new TodoWriteTool(store);

            var todos = new List<TodoItem>
            {
                new("Valid content", "Valid form", TodoStatuses.Pending),
                new("   ", "Has form", TodoStatuses.Pending),  // index 1 content 是空白
            };

            var result = await tool.TodoWriteAsync(todos, CancellationToken.None);

            Assert.Contains("[Error]", result);
            Assert.Contains("todos[1].content is empty", result);
            // 校验失败 -> 没写 store
            Assert.Empty(store.GetAll());
        }

        // ============================================================================
        // 5) 任意 item.ActiveForm 空 -> [Error] todos[i].activeForm is empty
        // ============================================================================
        [Fact]
        public async Task TodoWrite_activeForm空_返回Error带索引()
        {
            var store = new FakeTodoStore();
            var tool = new TodoWriteTool(store);

            var todos = new List<TodoItem>
            {
                new("Has content", "", TodoStatuses.Pending),  // index 0 activeForm 是空
                new("Second", "Form", TodoStatuses.Pending),
            };

            var result = await tool.TodoWriteAsync(todos, CancellationToken.None);

            Assert.Contains("[Error]", result);
            Assert.Contains("todos[0].activeForm is empty", result);
            Assert.Empty(store.GetAll());
        }

        // ============================================================================
        // 6) 2 个 in_progress -> [Error] At most one todo can be in_progress
        // ============================================================================
        [Fact]
        public async Task TodoWrite_两个in_progress_返回Error带计数()
        {
            var store = new FakeTodoStore();
            var tool = new TodoWriteTool(store);

            var todos = new List<TodoItem>
            {
                new("Task A", "Doing A", TodoStatuses.InProgress),
                new("Task B", "Doing B", TodoStatuses.InProgress),
            };

            var result = await tool.TodoWriteAsync(todos, CancellationToken.None);

            Assert.Contains("[Error]", result);
            Assert.Contains("At most one todo can be in_progress", result);
            Assert.Contains("got 2", result);
            Assert.Empty(store.GetAll());
        }

        // ============================================================================
        // 7) 覆盖式更新:第一次 3 个,第二次 1 个 -> store 只剩第二次的 1 个
        // ============================================================================
        [Fact]
        public async Task TodoWrite_第二次调用覆盖第一次_只保留新列表()
        {
            var store = new FakeTodoStore();
            var tool = new TodoWriteTool(store);

            var firstBatch = new List<TodoItem>
            {
                new("A", "Doing A", TodoStatuses.Pending),
                new("B", "Doing B", TodoStatuses.Pending),
                new("C", "Doing C", TodoStatuses.Completed),
            };
            await tool.TodoWriteAsync(firstBatch, CancellationToken.None);
            Assert.Equal(3, store.GetAll().Count);

            var secondBatch = new List<TodoItem>
            {
                new("Only one", "Only doing", TodoStatuses.InProgress),
            };
            var result = await tool.TodoWriteAsync(secondBatch, CancellationToken.None);

            Assert.Contains("Todos updated: 1 items", result);
            // 覆盖式 -- 旧 3 条没了,只剩新 1 条
            var all = store.GetAll();
            Assert.Single(all);
            Assert.Equal("Only one", all[0].Content);
        }

        // ============================================================================
        // 8) 清空式覆盖:先 3 个,再传 1 个 completed -> store 只剩那 1 个 completed
        // ============================================================================
        [Fact]
        public async Task TodoWrite_先3个再传1个completed_只保留那1个completed()
        {
            var store = new FakeTodoStore();
            var tool = new TodoWriteTool(store);

            var firstBatch = new List<TodoItem>
            {
                new("A", "Doing A", TodoStatuses.Pending),
                new("B", "Doing B", TodoStatuses.InProgress),
                new("C", "Doing C", TodoStatuses.Pending),
            };
            await tool.TodoWriteAsync(firstBatch, CancellationToken.None);

            var secondBatch = new List<TodoItem>
            {
                new("Finished all", "Finishing all", TodoStatuses.Completed),
            };
            var result = await tool.TodoWriteAsync(secondBatch, CancellationToken.None);

            Assert.Contains("Todos updated: 1 items", result);
            Assert.Contains("1 completed", result);
            var all = store.GetAll();
            Assert.Single(all);
            Assert.Equal(TodoStatuses.Completed, all[0].Status);
        }

        // ============================================================================
        // 9) Create 工厂方法 -- 包成 AIFunction 后名字是 "TodoWrite"
        //    (LLM prompt 引用靠工具名,改名会破坏 prompt,显式断言锁定)
        // ============================================================================
        [Fact]
        public void Create_工厂返回AIFunction_名字是TodoWrite()
        {
            var store = new FakeTodoStore();
            var fn = TodoWriteTool.Create(store);
            Assert.Equal("TodoWrite", fn.Name);
        }

        // ============================================================================
        // private 嵌套 FakeTodoStore -- 抄 BashToolTests.cs:13 的 FakeProcessRunner 模式
        //   真实记录 Replace 写入的内容,不 mock 行为(验证工具真的调了 store.Replace)
        // ============================================================================
        private sealed class FakeTodoStore : ITodoStore
        {
            public List<TodoItem> Stored { get; } = new();
            public IReadOnlyList<TodoItem> GetAll() => Stored.AsReadOnly();
            public void Replace(IReadOnlyList<TodoItem> todos)
            {
                Stored.Clear();
                Stored.AddRange(todos);
            }
            public void Clear() => Stored.Clear();
        }
    }
}
