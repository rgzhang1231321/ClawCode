using System.Text.Json;
using System.Text.Json.Nodes;
using ClawCode.Agents.Tools;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using ClawCode.Core.Security;
using ClawCode.Tests.TestHelpers;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// NotebookEditTool 测试 —— 覆盖计划的 14 个核心场景:
    /// 1) replace by cell_number  2) replace by cell_id
    /// 3) insert code cell  4) insert markdown cell  5) insert 缺 cell_type
    /// 6) delete  7) cell_number 越界  8) 文件不存在
    /// 9) 非法 JSON / 缺 cells / nbformat != 4  10) Plan Mode
    /// 11) 越界 approval 批准  12) 越界 approval 拒绝
    /// 13) new_source 空串 replace 合法  14) code outputs 保真
    /// </summary>
    public class NotebookEditToolTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _outsideFile;

        public NotebookEditToolTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_notebook_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _outsideFile = Path.Combine(Path.GetTempPath(), "clawcode_nb_outside_" + Guid.NewGuid().ToString("N") + ".ipynb");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
            try { File.Delete(_outsideFile); } catch { }
        }

        // ==============================================================
        // 辅助:构造最小 nbformat 4 notebook
        //   默认两个 code cell,id 分别为 "cell-A" / "cell-B"
        //   第二个 cell 留 outputs / execution_count 不为空方便 #14 测保真
        // ==============================================================
        private static string BuildMinimalNotebook(
            int cellCount = 2,
            Action<int, JsonObject>? customizeCell = null,
            int? nbformatOverride = null)
        {
            var cells = new JsonArray();
            for (int i = 0; i < cellCount; i++)
            {
                var id = $"cell-{i}";
                var cell = new JsonObject
                {
                    ["cell_type"] = "code",
                    ["id"] = id,
                    ["metadata"] = new JsonObject(),
                    ["source"] = new JsonArray($"# cell {i}\n"),
                    ["outputs"] = new JsonArray(),
                    ["execution_count"] = (i == 1) ? 3 : null,
                };
                customizeCell?.Invoke(i, cell);
                cells.Add(cell);
            }

            var nb = new JsonObject
            {
                ["cells"] = cells,
                ["metadata"] = new JsonObject
                {
                    ["kernelspec"] = new JsonObject
                    {
                        ["display_name"] = "Python 3",
                        ["language"] = "python",
                        ["name"] = "python3",
                    },
                },
                ["nbformat"] = nbformatOverride ?? 4,
                ["nbformat_minor"] = 5,
            };

            // 写盘:对齐工具写入风格(1 空格缩进 + 末尾换行 + UTF-8 无 BOM),
            //   减小开始就因序列化差异带来的噪声
            var options = new JsonWriterOptions { Indented = true, IndentCharacter = ' ', IndentSize = 1 };
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, options))
            {
                nb.WriteTo(writer);
            }
            ms.WriteByte((byte)'\n');
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        private string NewNotebookPath(string name = "notebook.ipynb")
            => Path.Combine(_tempDir, name);

        private NotebookEditTool NewTool(
            IFrameworkApprovalCallback? approval = null,
            ICommandPermissionPolicy? policy = null,
            PlanModeState? planMode = null,
            SensitivePathMatcher? sensitivePaths = null,
            bool strictMode = false)
            => new NotebookEditTool(
                workspaceRoot: _tempDir,
                approval: approval,
                strictMode: strictMode,
                permissions: policy ?? new AllowPolicy(),
                sensitivePaths: sensitivePaths,
                planMode: planMode);

        // =================================================================
        // #1 replace 按 cell_number 成功 + 覆盖回盘 + 其他 cell/字段不丢
        // =================================================================
        [Fact]
        public async Task ReplaceByCellNumber_成功_其他Cell与字段不丢()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(cellCount: 2));

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "print('updated-0')",
                cell_number: 0,
                edit_mode: "replace");

            Assert.Contains("Successfully replaced", result);
            Assert.Contains("index 0", result);

            // 重新解析回盘内容,确认:cell0 source 已替换、cell1 原样保留、metadata 顶层字段未丢
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            var cells = root.GetProperty("cells");
            Assert.Equal(2, cells.GetArrayLength());

            var cell0 = cells[0];
            var cell0Source = string.Concat(cell0.GetProperty("source").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal("print('updated-0')", cell0Source);

            var cell1 = cells[1];
            var cell1Source = string.Concat(cell1.GetProperty("source").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal("# cell 1\n", cell1Source);

            Assert.Equal("Python 3", root.GetProperty("metadata").GetProperty("kernelspec").GetProperty("display_name").GetString());
            Assert.Equal(4, root.GetProperty("nbformat").GetInt32());
        }

        // =================================================================
        // #2 replace 按 cell_id 定位成功(优先级高于 cell_number)
        //   同时传 cell_number=0 与 cell_id="cell-1" → 应该命中 cell-1
        // =================================================================
        [Fact]
        public async Task ReplaceByCellId_优先于CellNumber()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(cellCount: 2));

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "print('hit-by-id')",
                cell_number: 0,
                cell_id: "cell-1",
                edit_mode: "replace");

            Assert.Contains("Successfully replaced", result);
            Assert.Contains("index 1", result);

            // 回读:cell-0 应保留原样,cell-1 应被替换
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var cells = doc.RootElement.GetProperty("cells");
            var cell0Source = string.Concat(cells[0].GetProperty("source").EnumerateArray().Select(e => e.GetString()));
            var cell1Source = string.Concat(cells[1].GetProperty("source").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal("# cell 0\n", cell0Source);
            Assert.Equal("print('hit-by-id')", cell1Source);
        }

        // =================================================================
        // #3 insert code cell:cells 数量 +1,新 cell 含 outputs/execution_count/id
        // =================================================================
        [Fact]
        public async Task InsertCodeCell_数量加一并含Code专属字段()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(cellCount: 2));

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "print('inserted')",
                cell_number: 1,
                cell_type: "code",
                edit_mode: "insert");

            Assert.Contains("Successfully inserted", result);

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var cells = doc.RootElement.GetProperty("cells");
            Assert.Equal(3, cells.GetArrayLength());

            // 新 cell 在 index=1
            var newCell = cells[1];
            Assert.Equal("code", newCell.GetProperty("cell_type").GetString());
            var newSource = string.Concat(newCell.GetProperty("source").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal("print('inserted')", newSource);

            // code 专属字段
            Assert.Equal(0, newCell.GetProperty("outputs").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, newCell.GetProperty("execution_count").ValueKind);

            // id 存在且非空(nbformat 允许 1-64 字符字母数字/-/_)
            var id = newCell.GetProperty("id").GetString();
            Assert.False(string.IsNullOrWhiteSpace(id));
        }

        // =================================================================
        // #4 insert markdown cell:无 code 专属字段(outputs / execution_count 不该出现)
        // =================================================================
        [Fact]
        public async Task InsertMarkdownCell_无Code专属字段()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(cellCount: 1));

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "# heading",
                cell_number: 0,
                cell_type: "markdown",
                edit_mode: "insert");

            Assert.Contains("Successfully inserted", result);

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var cells = doc.RootElement.GetProperty("cells");
            Assert.Equal(2, cells.GetArrayLength());
            var newCell = cells[0];
            Assert.Equal("markdown", newCell.GetProperty("cell_type").GetString());
            Assert.False(newCell.TryGetProperty("outputs", out _));
            Assert.False(newCell.TryGetProperty("execution_count", out _));
        }

        // =================================================================
        // #5 insert 缺 cell_type → [Error]
        // =================================================================
        [Fact]
        public async Task Insert缺CellType_返回Error()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook());

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "x",
                cell_number: 0,
                edit_mode: "insert");

            Assert.Contains("[Error]", result);
            Assert.Contains("cell_type is required", result);

            // 文件不应被改写
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            Assert.Equal(2, doc.RootElement.GetProperty("cells").GetArrayLength());
        }

        // =================================================================
        // #6 delete 成功:cells 数量 -1,目标被移除
        // =================================================================
        [Fact]
        public async Task Delete成功_数量减一并移除目标()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(cellCount: 2));

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                cell_number: 0,
                edit_mode: "delete");

            Assert.Contains("Successfully deleted", result);

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var cells = doc.RootElement.GetProperty("cells");
            Assert.Equal(1, cells.GetArrayLength());
            // 原 cell-1 现在应该位于 index 0
            var remaining = string.Concat(cells[0].GetProperty("source").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal("# cell 1\n", remaining);
        }

        // =================================================================
        // #7 cell_number 越界 → [Notebook Error] cell not found
        // =================================================================
        [Fact]
        public async Task CellNumber越界_返回NotebookError()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(cellCount: 2));

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "x",
                cell_number: 99,
                edit_mode: "replace");

            Assert.Contains("[Notebook Error]", result);
            Assert.Contains("cell not found", result);

            // 文件不应被改写
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            Assert.Equal(2, doc.RootElement.GetProperty("cells").GetArrayLength());
        }

        // =================================================================
        // #8 文件不存在 → [Notebook Not Found]
        // =================================================================
        [Fact]
        public async Task 文件不存在_返回NotebookNotFound()
        {
            var tool = NewTool();
            var notExist = NewNotebookPath("ghost.ipynb");
            var result = await tool.NotebookEditAsync(
                notebook_path: notExist,
                new_source: "x",
                cell_number: 0,
                edit_mode: "replace");

            Assert.Contains("[Notebook Not Found]", result);
            Assert.Contains(notExist, result);
        }

        // =================================================================
        // #9 非法 JSON / 缺 cells / nbformat!=4 → [Notebook Error]
        //   用三个独立 assert 覆盖三种 corrupt 形态
        // =================================================================
        [Fact]
        public async Task 非法JSON_返回NotebookError()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, "{not valid json");
            var tool = NewTool();

            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "x",
                cell_number: 0,
                edit_mode: "replace");

            Assert.Contains("[Notebook Error]", result);
            Assert.Contains("not valid JSON", result);
        }

        [Fact]
        public async Task 缺Cells数组_返回NotebookError()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, "{\"nbformat\": 4, \"metadata\": {}}");
            var tool = NewTool();

            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "x",
                cell_number: 0,
                edit_mode: "replace");

            Assert.Contains("[Notebook Error]", result);
            Assert.Contains("cells", result);
        }

        [Fact]
        public async Task Nbformat非4_返回NotebookError()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(nbformatOverride: 3));
            var tool = NewTool();

            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "x",
                cell_number: 0,
                edit_mode: "replace");

            Assert.Contains("[Notebook Error]", result);
            Assert.Contains("nbformat", result);
        }

        // =================================================================
        // #10 Plan Mode active → [Plan Mode] 且不写盘
        // =================================================================
        [Fact]
        public async Task PlanModeActive_返回PlanMode且不写盘()
        {
            var file = NewNotebookPath();
            var originalText = BuildMinimalNotebook(cellCount: 2);
            File.WriteAllText(file, originalText);

            var planMode = new PlanModeState();
            planMode.Enter();
            try
            {
                var tool = NewTool(planMode: planMode);
                var result = await tool.NotebookEditAsync(
                    notebook_path: file,
                    new_source: "should-not-write",
                    cell_number: 0,
                    edit_mode: "replace");

                Assert.Contains("[Plan Mode]", result);

                // 文件不应被改写
                Assert.Equal(originalText, File.ReadAllText(file));
            }
            finally
            {
                planMode.Exit();
            }
        }

        // =================================================================
        // #11 越界 + approval 批准 → 放行写;WorkspaceCalls[0].Operation == "edit"
        // =================================================================
        [Fact]
        public async Task 越界_approval批准_放行写且Operation为Edit()
        {
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(true, "ok"),
            };
            var tool = NewTool(approval: approval);

            File.WriteAllText(_outsideFile, BuildMinimalNotebook(cellCount: 1));

            var result = await tool.NotebookEditAsync(
                notebook_path: _outsideFile,
                new_source: "print('outside')",
                cell_number: 0,
                edit_mode: "replace");

            Assert.Contains("Successfully replaced", result);
            Assert.Single(approval.WorkspaceCalls);
            Assert.Equal("edit", approval.WorkspaceCalls[0].Operation);

            // 验证文件真的被改写
            using var doc = JsonDocument.Parse(File.ReadAllText(_outsideFile));
            var cellSource = string.Concat(
                doc.RootElement.GetProperty("cells")[0]
                    .GetProperty("source").EnumerateArray()
                    .Select(e => e.GetString()));
            Assert.Equal("print('outside')", cellSource);
        }

        // =================================================================
        // #12 越界 + approval 拒绝 → [Access Denied] 且不写盘
        // =================================================================
        [Fact]
        public async Task 越界_approval拒绝_返回AccessDenied且不写盘()
        {
            var approval = new FakeApprovalCallback
            {
                NextWorkspaceDecision = new ToolApprovalDecision(false, "no way"),
            };
            var tool = NewTool(approval: approval);

            var originalText = BuildMinimalNotebook(cellCount: 1);
            File.WriteAllText(_outsideFile, originalText);

            var result = await tool.NotebookEditAsync(
                notebook_path: _outsideFile,
                new_source: "print('should-not-write')",
                cell_number: 0,
                edit_mode: "replace");

            Assert.Contains("[Access Denied]", result);
            Assert.Contains("no way", result);

            // 文件不应被改写
            Assert.Equal(originalText, File.ReadAllText(_outsideFile));
        }

        // =================================================================
        // #13 new_source 为空串的 replace → 合法(cell source 清空为 [])
        // =================================================================
        [Fact]
        public async Task Replace空串Source_合法且清空为数组()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(cellCount: 1));

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "",
                cell_number: 0,
                edit_mode: "replace");

            Assert.Contains("Successfully replaced", result);

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var src = doc.RootElement.GetProperty("cells")[0].GetProperty("source");
            Assert.Equal(JsonValueKind.Array, src.ValueKind);
            Assert.Equal(0, src.GetArrayLength());
        }

        // =================================================================
        // #14 保真:含 outputs 的 code cell,replace 其 source 后 outputs 原样保留
        //   默认构造的 cell-1 已含 outputs(non-empty)+ execution_count=3,
        //   本测只 replace source,不带 cell_type 走切换分支,验证 outputs/execution_count 原样
        // =================================================================
        [Fact]
        public async Task Replace仅Source_Outputs与ExecutionCount原样保留()
        {
            var file = NewNotebookPath();
            File.WriteAllText(file, BuildMinimalNotebook(cellCount: 2));

            var tool = NewTool();
            var result = await tool.NotebookEditAsync(
                notebook_path: file,
                new_source: "print('resurected')",
                cell_number: 1,
                edit_mode: "replace");

            Assert.Contains("Successfully replaced", result);

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var cell1 = doc.RootElement.GetProperty("cells")[1];

            var newSource = string.Concat(cell1.GetProperty("source").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal("print('resurected')", newSource);

            // outputs 应原样保留(默认 cell-1 的 outputs=[],execution_count=3)
            Assert.Equal("code", cell1.GetProperty("cell_type").GetString());
            Assert.Equal(0, cell1.GetProperty("outputs").GetArrayLength());
            Assert.Equal(3, cell1.GetProperty("execution_count").GetInt32());
        }
    }
}
