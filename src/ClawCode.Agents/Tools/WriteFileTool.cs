using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using ClawCode.Core.Observability;
using ClawCode.Core.Security;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 文件写入工具 —— 跟 ReadFileTool 对称,同样是"实例 + 构造注入"模式。
    /// 行为:覆盖写入(整篇覆盖,不是追加);父目录不存在自动创建;UTF-8 无 BOM。
    /// </summary>
    /// <remarks>
    /// 与 ReadFileTool 的关键区别:
    /// (1) Write 是写操作,越界时 operation="write",UI 弹窗提示更严重
    /// (2) Write 失败不应该像 Read 那样抛 FileNotFoundException(写失败一般是权限/磁盘满)
    /// (3) Write 返回"成功"消息(字符数 + 行数),LLM 用作"我确认写完了"的反馈
    ///
    /// Phase X 扩展:加 ICommandPermissionPolicy hook
    ///   流程变成 4 步:policy → 路径解析 → 越界审批 → 写
    ///   跟 BashTool 同款:policy.Deny 直接返回 [Blocked],policy.Ask 走 approval callback
    ///   工具名用 "Write"(用户规则形如 "Write(/etc/**)" 而不是 "Bash(Write ...)" —
    ///   Write/Edit 是独立工具,跟 shell 工具是平级)
    /// </remarks>
    public sealed class WriteFileTool
    {
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        private readonly ICommandPermissionPolicy _permissions;
        // 敏感路径探测:命中 SSH key / .env / id_rsa 等仍走审批(无论是否越界)
        //   写敏感路径比读更危险 —— 写 .env 会污染 secrets,写 id_rsa 会替换 SSH key
        //   所以这里跟读同款严格:命中走 approval,严格模式直接抛
        private readonly SensitivePathMatcher? _sensitive;
        // 编译产物过滤:挡 bin/ obj/ node_modules/ .git/ 等(跟 Read/Grep/Glob 同款)
        //   写编译产物是浪费(下次 build 覆盖掉),也防 LLM 不小心改 .git/ 破坏 VCS
        //   越界写不走这步(用户已通过越界审批/严格模式,有自己的理由)
        private readonly IgnoreFilter _ignoreFilter;

        public WriteFileTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            SensitivePathMatcher? sensitivePaths = null)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            // 跟 BashTool 一样:null 时用安全默认(AllowAllPolicy = 全 Ask)
            //   没人传 policy → 落到 approval,行为不变(同 Phase 6/7)
            _permissions = permissions ?? new AllowAllPolicy();
            _sensitive = sensitivePaths;
            _ignoreFilter = IgnoreFilter.WithDefaults(workspaceRoot ?? Environment.CurrentDirectory);
        }

        [Description("Write content to a file. Creates the file if it does not exist, " +
            "overwrites it entirely if it already exists. Parent directories are created if missing. " +
            "Use this for creating new files. To modify only parts of an existing file, prefer edit_file.")]
        public async Task<string> WriteFileAsync(
            [Description("Absolute or relative file path to write to.")]
            string path,
            [Description("The complete text content to write into the file.")]
            string content, CancellationToken cancellationToken = default)
        {
            // 0) 参数兜底:path / content 缺失 → 明确报错,而不是让异常冒上去触发后续 400
            //   LLM 偶尔会传 null 或空字符串,不拦下来一路抛到上层会让上游 API 直接拒绝请求
            //   拦在这里 → LLM 收到清晰的 [Error] 反馈,可以重新决策(询问用户 / 改用 Edit)
            if (string.IsNullOrWhiteSpace(path))
            {
                return "[Error] WriteFile requires a non-empty 'path' argument. " +
                       "If you don't know the target path, ask the user via AskUserQuestion or describe what you're about to do and stop the turn.";
            }
            if (content is null)
            {
                return "[Error] WriteFile requires a non-null 'content' argument. " +
                       "If you don't have the content yet, gather it first (AskUserQuestion, ReadFile, etc.) before calling WriteFile.";
            }

            // ===== 第 1 步:权限策略(Phase X 新增)=====
            //   在路径解析前检查,避免提前暴露目标路径
            //   用 user-provided path 做匹配(LLM 看到的意图 = 它的输入)
            //   规则例:"Write(/etc/**)" → 拒绝; "Write(**/*.cs)" → 允许
            var decision = _permissions.Evaluate("Write", path);
            if (decision.Verdict == CommandVerdict.Deny)
            {
                return FormatBlocked(path, decision.Reason);
            }
            if (decision.Verdict == CommandVerdict.Ask)
            {
                if (_approval is null)
                {
                    return FormatBlocked(path, "approval required but no callback registered");
                }
                // 给 approval 的 argsJson:用户看到的是 path,UI 据此弹"是否允许写 path"
                var argsJson = JsonSerializer.Serialize(new { path });
                var approved = await _approval.RequestApprovalAsync("write", argsJson, cancellationToken).ConfigureAwait(false);
                if (!approved)
                {
                    return FormatBlocked(path, "user denied approval");
                }
            }
            // Allow:直通,不问

            // ===== 第 2 步:路径解析(同 ReadFileTool) =====
            var access = _paths.ResolveFilePath(path);

            // ===== 第 3 步:越界处理(注意 operation="write") =====
            // "write" 比 "read" 更敏感,UI 弹窗要更明确地警告用户"这是覆盖/创建文件"
            if (access.IsOutsideWorkspace)
            {
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                // 调 approval:Phase 5 DefaultApprovalCallback 放行,Phase 7 TuiApprovalCallback 真正问用户
                var decision2 = await _approval.RequestOutsideWorkspaceAccessAsync("write", access.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!decision2.Approved)
                {
                    return $"[Access Denied] {decision2.Reason ?? "user denied access to path outside workspace"}";
                }
            }

            var resolvedPath = access.Path;

            // ===== 第 3.5 步:敏感路径探测(content-based)=====
            //   越界检查只看 location,敏感路径检查看路径形态
            //   命中 SSH key / .env / id_rsa 等:严格模式抛,非严格走 approval
            //   operation="write-sensitive" 让 UI 提示用户"这是敏感路径写"
            if (_sensitive?.IsSensitive(resolvedPath) == true)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Refusing to write sensitive path '{path}' in strict mode.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' matches a sensitive-path pattern and no approval callback is registered.";
                }
                var sensDecision = await _approval.RequestOutsideWorkspaceAccessAsync("write-sensitive", resolvedPath, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!sensDecision.Approved)
                {
                    return $"[Access Denied] {sensDecision.Reason ?? $"sensitive path '{path}' denied"}";
                }
            }
            // 编译产物过滤 —— 跟 ReadFileTool/GrepTool/GlobTool 同款
            //   bin/ obj/ node_modules/ .git/ 等一律不写(下次 build 覆盖 / 改 VCS 是大事故)
            //   越界写不走这步(用户已通过越界审批/严格模式,有自己的理由;不能用 ignore 再挡一次)
            if (!access.IsOutsideWorkspace)
            {
                var relPath = Path.GetRelativePath(_paths.WorkspaceRoot, resolvedPath).Replace('\\', '/');
                if (_ignoreFilter.ShouldIgnore(relPath))
                {
                    return $"[Ignored] {path}: matched ignore filter (compiled artifact or VCS metadata). " +
                           $"If you really need to write here, ask the user to add a .clawcodeignore override.";
                }
            }
            try
            {
                var directory = Path.GetDirectoryName(resolvedPath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    // CreateDirectory 自动递归创建中间层:写 src/agents/notes/x.cs 会顺带建 src/agents/notes
                    // 已存在不抛(Directory.CreateDirectory 是幂等的)
                    Directory.CreateDirectory(directory);
                }
                // ===== 第 4 步:UTF-8 无 BOM 写入 =====
                // 为什么"无 BOM":
                //   (1) 跨平台兼容:Windows 记事本用 BOM,Linux/Mac 工具普遍不要 BOM
                //   (2) .NET 默认 UTF8Encoding 带 BOM,File.WriteAllText(path, content) 默认会写 BOM
                //   (3) 显式 new UTF8Encoding(false) 强制无 BOM,跟 Git、Linux 工具链一致
                //   (4) 跟 Phase 5 后面的 EditFileTool 读出来再写回去时,无 BOM 不会污染内容
                var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                File.WriteAllText(resolvedPath, content, utf8NoBom);
            }
            catch (IOException ex)
            {
                return $"[Write Error] {path}: {ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"[Write Error] {path}: {ex.Message}";
            }
            // ===== 第 5 步:返回成功消息 =====
            // LLM 拿到这个反馈知道"写完了" + 写了多少内容
            // 字符数 vs 字节数:这里用 char 数(content.Length),不是字节数
            //   - LLM 关心"我传了多少字",不是"占了多少磁盘"
            //   - 字节数对 Unicode 字符不友好(中文字符占 3 字节 UTF-8,LLM 会困惑)
            var lineCount = content.Split('\n').Length;
            return $"Successfully wrote {content.Length} characters ({lineCount} lines) to {path}.";
        }

        // 跟 BashTool.FormatBlocked 同款前缀风格 —— LLM 看到 [Blocked] 知道要换路径
        private static string FormatBlocked(string path, string? reason)
        {
            return $"[Blocked] write: {path}\nReason: {reason ?? "policy denied"}";
        }
    }
}
