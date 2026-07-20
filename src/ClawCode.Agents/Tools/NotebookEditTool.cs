using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using ClawCode.Core.Security;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// Jupyter notebook cell editor —— 跟 WriteFileTool/EditFileTool 同款"实例 + 构造注入"模式。
    /// 行为:按 cell 定位(优先 cell_id,其次 cell_number)对 .ipynb 做 replace / insert / delete。
    /// </summary>
    /// <remarks>
    /// 关键设计:
    ///   - 用 System.Text.Json.Nodes(JsonNode/JsonObject/JsonArray)做原地编辑,保真度最高
    ///     —— 不重建 cell,不改字段顺序,不改 metadata/outputs 形态;只动 cell.source / cell_type。
    ///     (JsonDocument 只读,不能用;否则会丢 nbformat 各种非标字段。)
    ///   - 写回对齐 Jupyter 1 空格缩进(Utf8JsonWriter + IndentSize=1),末尾补 \n,UTF-8 无 BOM。
    ///   - nbformat source 字符串数组约定:每行保留结尾 \n,最后一行不带;空内容 → []。
    ///   - 工具描述面向任意语言用户,禁止出现 .NET/C# 字样。
    ///   - 越界 / 敏感路径走 RequestOutsideWorkspaceAccessAsync("edit" / "edit-sensitive"),
    ///     复用 EditFileTool 的 diff preview 写法(改后文本 vs 原文本)。
    /// </remarks>
    public sealed class NotebookEditTool
    {
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        private readonly ICommandPermissionPolicy _permissions;
        // 敏感路径探测:命中 SSH key / .env / id_rsa 等仍走审批(无论是否越界)
        //   跟 Write/Edit 同款:写敏感路径比读更危险,所以严格模式抛,非严格走 approval
        private readonly SensitivePathMatcher? _sensitive;
        // 编译产物过滤:挡 bin/ obj/ node_modules/ .git/ 等(跟 Read/Write/Edit/Grep/Glob 同款)
        //   越界写不走这步(用户已通过越界审批/严格模式,有自己的理由)
        private readonly IgnoreFilter _ignoreFilter;
        // Plan mode 状态 -- 非 null 且 active 时,所有写操作直接拒(返字符串不抛,跟 strictMode/approval 同款)
        private readonly PlanModeState? _planMode;

        public NotebookEditTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            SensitivePathMatcher? sensitivePaths = null,
            PlanModeState? planMode = null)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            // 跟 BashTool 一样:null 时用安全默认(AllowAllPolicy = 全 Ask)
            _permissions = permissions ?? new AllowAllPolicy();
            _sensitive = sensitivePaths;
            _ignoreFilter = IgnoreFilter.WithDefaults(workspaceRoot ?? Environment.CurrentDirectory);
            _planMode = planMode;
        }

        [Description("Edit a cell in a Jupyter notebook (.ipynb) file. "
            + "Replace a cell's source, insert a new cell, or delete a cell. Cells are located by 0-based index.")]
        public async Task<string> NotebookEditAsync(
            [Description("Absolute or relative path to the .ipynb notebook file.")] string notebook_path,
            [Description("The new source content for the cell. Required for replace and insert; ignored for delete.")] string? new_source = null,
            [Description("0-based index of the target cell. For insert, the new cell is placed at this index.")] int? cell_number = null,
            [Description("Optional cell id. If provided, locates the cell by its id (takes precedence over cell_number).")] string? cell_id = null,
            [Description("Cell type for insert: 'code' or 'markdown'. Required when edit_mode is 'insert'.")] string? cell_type = null,
            [Description("One of 'replace' (default), 'insert', or 'delete'.")] string edit_mode = "replace",
            CancellationToken cancellationToken = default)
        {
            // 0) 参数兜底:任何缺参 / 非法 mode 都给清晰 [Error],不让 ArgumentException 冒到上层
            //   LLM 偶尔会传 null / 拼错 mode,不拦下来一路抛到上层会让上游 API 直接拒绝请求
            if (string.IsNullOrWhiteSpace(notebook_path))
            {
                return "[Error] NotebookEdit requires a non-empty 'notebook_path' argument. " +
                       "If you don't know the target path, ask the user or use Glob first to locate the .ipynb file.";
            }
            var mode = (edit_mode ?? string.Empty).Trim().ToLowerInvariant();
            if (mode != "replace" && mode != "insert" && mode != "delete")
            {
                return "[Error] edit_mode must be one of: replace, insert, delete.";
            }
            if (mode == "insert" && string.IsNullOrWhiteSpace(cell_type))
            {
                return "[Error] cell_type is required when edit_mode is 'insert' (use 'code' or 'markdown').";
            }
            if (mode != "delete" && new_source is null)
            {
                // 空串合法(清空 cell source),仅 null 不合法 → 用 is null 判空
                return "[Error] new_source is required for replace/insert. " +
                       "Pass an empty string to clear a cell's source.";
            }
            if (cell_id is null && cell_number is null)
            {
                return "[Error] provide cell_number or cell_id to locate the target cell.";
            }
            string? cellTypeNormalized = null;
            if (mode == "insert")
            {
                var ct = (cell_type ?? string.Empty).Trim().ToLowerInvariant();
                if (ct != "code" && ct != "markdown")
                {
                    return "[Error] cell_type must be 'code' or 'markdown'.";
                }
                cellTypeNormalized = ct;
            }

            // Plan mode 门禁:active 时拒所有写操作(返字符串不抛,跟 strictMode/approval 同款)
            //   必须先于路径解析 + approval 触发,否则会先弹越界审批才发现 plan mode 拒了,体验割裂
            if (_planMode?.IsPlanModeActive() == true)
            {
                return "[Plan Mode] Plan mode is active. Call ExitPlanMode to get user approval before modifying files or running commands.";
            }

            // ===== 第 1 步:路径解析(同 ReadFileTool / WriteFileTool / EditFileTool) =====
            var access = _paths.ResolveFilePath(notebook_path);
            var resolvedPath = access.Path;
            var needsApproval = access.IsOutsideWorkspace
                || _sensitive?.IsSensitive(resolvedPath) == true;

            // ===== 第 2 步:越界处理(operation="edit",跟 EditFileTool 对齐) =====
            // NotebookEdit 是编辑性质,沿用 edit/edit-sensitive 两个 operation 值,保持 UI 文案一致
            if (access.IsOutsideWorkspace)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Path '{notebook_path}' resolves outside the workspace root '{_paths.WorkspaceRoot}'.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{notebook_path}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
            }

            // ===== 第 3 步:文件存在性检查 =====
            // NotebookEdit 不凭空创建 notebook(创建 .ipynb 是 Write 的活)
            if (!File.Exists(resolvedPath))
            {
                return $"[Notebook Not Found] {notebook_path}";
            }

            // ===== 第 4 步:编译产物过滤(放在文件存在之后,notebook 不该出现在 bin/obj) =====
            //   越界写不走这步(用户已通过越界审批/严格模式,有自己的理由)
            if (!access.IsOutsideWorkspace)
            {
                var relPath = Path.GetRelativePath(_paths.WorkspaceRoot, resolvedPath).Replace('\\', '/');
                if (_ignoreFilter.ShouldIgnore(relPath))
                {
                    return $"[Ignored] {notebook_path}: matched ignore filter (compiled artifact or VCS metadata). " +
                           $"If you really need to edit here, ask the user to add a .clawcodeignore override.";
                }
            }

            // ===== 第 5 步:读取 + 解析 notebook =====
            //   File.ReadAllText + Encoding.UTF8(允许 BOM 但写回强制无 BOM) → JsonNode.Parse
            //   解析失败 / 缺 cells / nbformat != 4 都返 [Notebook Error]
            string originalText;
            JsonObject? root;
            try
            {
                originalText = File.ReadAllText(resolvedPath, Encoding.UTF8);
                var parsed = JsonNode.Parse(originalText);
                if (parsed is null)
                {
                    return $"[Notebook Error] {notebook_path}: parsed to null (empty document).";
                }
                root = parsed as JsonObject;
                if (root is null)
                {
                    return $"[Notebook Error] {notebook_path}: root is not a JSON object (nbformat 4 expected).";
                }
            }
            catch (JsonException ex)
            {
                return $"[Notebook Error] {notebook_path}: not valid JSON. {ex.Message}";
            }
            catch (IOException ex)
            {
                return $"[Notebook Error] {notebook_path}: {ex.Message}";
            }

            var cellsNode = root["cells"];
            if (cellsNode is null || cellsNode is not JsonArray)
            {
                // 兼容:cell 序列化为 JsonArray 但可能字段顺序/类型有偏差,这里直接拒
                return $"[Notebook Error] {notebook_path}: missing 'cells' array (nbformat 4 expected).";
            }
            var cells = (JsonArray)cellsNode;

            // nbformat 版本检查:仅支持 4(v4 是当前主流,5 还在提案)
            //   不支持时不试图"修复",直接告诉 LLM 不行,避免静默写出无效 notebook
            var nbformatNode = root["nbformat"];
            int nbformat = nbformatNode is JsonValue nbv && nbv.TryGetValue<int>(out var nbi) ? nbi : 0;
            if (nbformat != 4)
            {
                return $"[Notebook Error] {notebook_path}: unsupported nbformat version (expected 4, got {nbformatNode?.ToJsonString() ?? "missing"}).";
            }

            // ===== 第 6 步:定位 cell =====
            //   cell_id 非空 → 按 cell["id"] 匹配(优先,跟 Claude Code 行为一致)
            //   否则用 0-based cell_number
            int index = -1;
            JsonObject? targetCell = null;
            if (cell_id is not null)
            {
                for (int i = 0; i < cells.Count; i++)
                {
                    if (cells[i] is JsonObject c && c["id"] is JsonValue idv && idv.TryGetValue<string>(out var ids) && ids == cell_id)
                    {
                        index = i;
                        targetCell = c;
                        break;
                    }
                }
                if (targetCell is null)
                {
                    return $"[Notebook Error] cell not found by id '{cell_id}' in {notebook_path}.";
                }
            }
            else
            {
                // cell_number is non-null here(参数兜底已检查)
                var n = cell_number!.Value;
                if (n < 0 || n >= cells.Count)
                {
                    return $"[Notebook Error] cell not found at index {n} in {notebook_path} (cells.Count={cells.Count}).";
                }
                if (cells[n] is not JsonObject c)
                {
                    return $"[Notebook Error] cell at index {n} is not a JSON object.";
                }
                index = n;
                targetCell = c;
            }

            // ===== 第 7 步:应用编辑(在 JsonNode 上原地改) =====
            //   diff preview 需要"改后文本"——但 JsonNode 是结构化数据,转成 string 再喂给 DiffRenderer
            //   only 计算 when needsApproval,套 EditFileTool 的 L160-163 写法
            string? diffPreview = null;
            string action;
            try
            {
                switch (mode)
                {
                    case "replace":
                        {
                            targetCell["source"] = SplitToNbformatSource(new_source!);
                            // 若同时传 cell_type 且与原 cell_type 不同 → 改 cell_type 并规整 code/markdown 专属字段
                            if (cell_type is not null)
                            {
                                var newType = (cell_type ?? string.Empty).Trim().ToLowerInvariant();
                                if (newType != "code" && newType != "markdown")
                                {
                                    return $"[Error] cell_type must be 'code' or 'markdown'.";
                                }
                                var oldTypeNode = targetCell["cell_type"];
                                var oldType = oldTypeNode is JsonValue ov && ov.TryGetValue<string>(out var os) ? os : "";
                                if (oldType != newType)
                                {
                                    targetCell["cell_type"] = newType;
                                    // 切换 cell_type 时清掉对方专属字段(防止 code → markdown 残留 outputs)
                                    if (newType == "code")
                                    {
                                        targetCell["outputs"] = new JsonArray();
                                        targetCell["execution_count"] = null;
                                    }
                                    else
                                    {
                                        targetCell.Remove("outputs");
                                        targetCell.Remove("execution_count");
                                    }
                                }
                            }
                            action = "replaced";
                            break;
                        }
                    case "insert":
                        {
                            var newCell = BuildNewCell(cellTypeNormalized!, new_source!, cell_id);
                            // insert at index(允许 index == cells.Count 表示末尾追加)
                            if (index < 0 || index > cells.Count)
                            {
                                return $"[Notebook Error] insert index {index} out of range (cells.Count={cells.Count}).";
                            }
                            cells.Insert(index, newCell);
                            action = "inserted";
                            break;
                        }
                    case "delete":
                        {
                            cells.RemoveAt(index);
                            action = "deleted";
                            break;
                        }
                    default:
                        // 不可达(mode 已在参数兜底校验过)
                        return "[Error] edit_mode must be one of: replace, insert, delete.";
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return $"[Notebook Error] {notebook_path}: failed to apply edit. {ex.Message}";
            }

            // ===== 第 8 步:序列化(对齐 Jupyter 1 空格缩进,降 diff 噪声) =====
            //   net10 Utf8JsonWriter + JsonWriterOptions { Indented=true, IndentCharacter=' ', IndentSize=1 }
            //   末尾补 \n,UTF-8 无 BOM
            string newText;
            try
            {
                newText = SerializeNotebook(root);
            }
            catch (JsonException ex)
            {
                return $"[Notebook Error] {notebook_path}: failed to serialize notebook. {ex.Message}";
            }

            if (needsApproval)
            {
                diffPreview = DiffRenderer.MakeUnified(originalText, newText, notebook_path, contextLines: 3);
            }

            // ===== 第 9 步:越界 / 敏感路径审批(带 diff preview) =====
            //   顺序:先 outside,再 sensitive —— 跟 EditFileTool 完全一致
            if (access.IsOutsideWorkspace)
            {
                var decision = await _approval!.RequestOutsideWorkspaceAccessAsync("edit", access.Path, diffPreview, cancellationToken).ConfigureAwait(false);
                if (!decision.Approved)
                {
                    return $"[Access Denied] {decision.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            if (_sensitive?.IsSensitive(resolvedPath) == true)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Refusing to edit sensitive path '{notebook_path}' in strict mode.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{notebook_path}' matches a sensitive-path pattern and no approval callback is registered.";
                }
                var sensDecision = await _approval.RequestOutsideWorkspaceAccessAsync("edit-sensitive", resolvedPath, diffPreview, cancellationToken).ConfigureAwait(false);
                if (!sensDecision.Approved)
                {
                    return $"[Access Denied] {sensDecision.Reason ?? $"sensitive path '{notebook_path}' denied"}";
                }
            }

            // ===== 第 10 步:写回 UTF-8 无 BOM =====
            //   跟 WriteFileTool / EditFileTool 同款:new UTF8Encoding(false)
            try
            {
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                await File.WriteAllTextAsync(resolvedPath, newText, utf8NoBom, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                return $"[Notebook Error] {notebook_path}: {ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"[Notebook Error] {notebook_path}: {ex.Message}";
            }

            return $"Successfully {action} cell at index {index} in notebook: {notebook_path}.";
        }


        // ===== 辅助:nbformat source 字符串数组编码 =====
        //   按 Jupyter 惯例:按 \n 切行,每行保留结尾 \n,最后一行不带;空内容 → []
        //   string.Concat 反向即可还原(读时用,但 NotebookEdit 自己不需要,因为原地改 source)
        private static JsonArray SplitToNbformatSource(string s)
        {
            var arr = new JsonArray();
            if (string.IsNullOrEmpty(s))
            {
                return arr;
            }
            // Split('\n') 会丢弃 \n 字符,我们再手工补回去(除最后一段外)
            var parts = s.Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                if (i < parts.Length - 1)
                {
                    arr.Add(parts[i] + "\n");
                }
                else
                {
                    // 最后一段:不带 \n
                    arr.Add(parts[i]);
                }
            }
            return arr;
        }

        // ===== 辅助:构造新 cell =====
        //   公共字段:cell_type / source / metadata={} / id
        //   code 额外:outputs=[] / execution_count=null
        //   id 8 位随机字母数字(nbformat 允许 1-64 字符字母数字/-/_)
        private static JsonObject BuildNewCell(string cellType, string source, string? providedId)
        {
            var cell = new JsonObject
            {
                ["cell_type"] = cellType,
                ["source"] = SplitToNbformatSource(source),
                ["metadata"] = new JsonObject(),
                ["id"] = providedId ?? GenerateCellId(),
            };
            if (cellType == "code")
            {
                cell["outputs"] = new JsonArray();
                cell["execution_count"] = null;
            }
            return cell;
        }

        private static string GenerateCellId()
        {
            const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            var rng = System.Security.Cryptography.RandomNumberGenerator.Create();
            try
            {
                var bytes = new byte[8];
                rng.GetBytes(bytes);
                var sb = new StringBuilder(8);
                for (int i = 0; i < bytes.Length; i++)
                {
                    sb.Append(alphabet[bytes[i] % alphabet.Length]);
                }
                return sb.ToString();
            }
            finally
            {
                rng.Dispose();
            }
        }

        // ===== 辅助:对齐 Jupyter 1 空格缩进序列化 =====
        //   Utf8JsonWriter + JsonWriterOptions { Indented=true, IndentCharacter=' ', IndentSize=1 }
        //   net10 已支持 IndentCharacter / IndentSize
        //   末尾补 \n(对齐 Jupyter 文件惯例,避免 git 末尾空行噪声)
        private static string SerializeNotebook(JsonObject root)
        {
            var writerOptions = new JsonWriterOptions
            {
                Indented = true,
                IndentCharacter = ' ',
                IndentSize = 1,
            };
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, writerOptions))
            {
                root.WriteTo(writer);
            }
            // Utf8JsonWriter 不补结尾换行;Jupyter 文件惯例是 \n 结尾
            ms.WriteByte((byte)'\n');
            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}