using ClawCode.Core.Observability;
using ClawCode.Core.Security;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 文件编辑工具 —— 5 个文件工具里**最复杂**的一个。
    /// 行为:把文件中**恰好出现 1 次**的 oldContent 替换成 newContent。
    /// </summary>
    /// <remarks>
    /// 关键设计 —— **唯一匹配**(oldContent 在文件中必须恰好出现 1 次):
    ///   - 找不到(0 次)→ 抛 InvalidOperationException,LLM 看错误信息调整 oldContent
    ///   - 多匹配(≥2 次)→ 抛 InvalidOperationException,LLM 加更多上下文缩小范围
    /// 这样设计是为了**安全**:Edit 不能误伤,任何"模糊"都让 LLM 重来
    ///
    /// 流程(Phase Y 加 diff preview 后):
    ///   (0) 参数兜底 + 权限策略检查
    ///   (1) WorkspacePathResolver 解析路径(归一化 + 越界判断)
    ///   (2) 文件存在性检查
    ///   (3) 读全文 + oldContent 唯一性检查 + 拼接新内容
    ///   (4) 越界 / 敏感路径审批 —— 带 diff preview(让用户看到"会改成什么样")
    ///   (5) 写回(UTF-8 无 BOM)
    ///
    /// Phase Y 调整:diff preview 需要先读文件,所以读文件从原来的 (5) 提前到 (3)。
    /// 副作用:outside 文件的"File Not Found"错误会在审批前返回(原来要等用户批完才发现)。
    /// 这个 side-channel 在 Edit 调用本身就能被滥用,差异可控。
    /// </remarks>
    public sealed class EditFileTool
    {
        // 跟 ReadFileTool/WriteFileTool 一样的模式:实例 + 构造注入
        //   approval 字段保持可空(跟兄弟工具一致),caller 不传也能跑
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        private readonly ICommandPermissionPolicy _permissions;
        // 敏感路径探测:命中 SSH key / .env / id_rsa 等仍走审批(无论是否越界)
        //   写敏感路径比读更危险 —— Edit 改 .env 会注入恶意 secrets,改 id_rsa 会替换 SSH key
        //   命中走 approval,严格模式直接抛
        private readonly SensitivePathMatcher? _sensitive;
        // 编译产物过滤:挡 bin/ obj/ node_modules/ .git/ 等(跟 Read/Write/Grep/Glob 同款)
        //   Edit 改编译产物是浪费(下次 build 覆盖),也防 LLM 不小心改 .git/ 破坏 VCS
        //   越界写不走这步(用户已通过越界审批/严格模式,有自己的理由)
        private readonly IgnoreFilter _ignoreFilter;

        public EditFileTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            SensitivePathMatcher? sensitivePaths = null)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            _permissions = permissions ?? new AllowAllPolicy();
            _sensitive = sensitivePaths;
            _ignoreFilter = IgnoreFilter.WithDefaults(workspaceRoot ?? Environment.CurrentDirectory);
        }

        [Description("Edit a file by replacing an exact string match with new content. " +
            "The oldContent must appear exactly once in the file — " +
            "if it appears multiple times, include more surrounding context to make it unique.")]
        public async Task<string> EditFileAsync(
            [Description("Absolute or relative file path. Relative paths are resolved against the current working directory.")]
            string path,
            [Description("The exact text to find in the file. Must match exactly (case-sensitive) and appear exactly once. Include enough surrounding context to ensure uniqueness.")]
            string oldContent,
            [Description("The text to replace oldContent with.")]
            string newContent,
            CancellationToken cancellationToken = default)
        {
            // 参数兜底:缺参时返回可恢复错误,不要让 ArgumentException/NullReferenceException 冒到上层
            if (string.IsNullOrWhiteSpace(path))
            {
                return "[Error] EditFile requires a non-empty 'path' argument. " +
                       "If you don't know the file path, use Glob/Grep first to locate it, or ask the user.";
            }
            if (string.IsNullOrEmpty(oldContent))
            {
                return "[Error] EditFile requires a non-empty 'oldContent' argument. Read the file first and provide an exact unique match.";
            }
            if (newContent is null)
            {
                return "[Error] EditFile requires a non-null 'newContent' argument.";
            }

            // ===== 第 0 步:权限策略(Phase X 新增)=====
            //   跟 WriteFileTool 完全同款:policy.Deny → [Blocked],policy.Ask → approval
            //   工具名 "Edit"(跟 "Write" 平级,不是 "Bash" 类)
            var decision = _permissions.Evaluate("Edit", path);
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
                var argsJson = JsonSerializer.Serialize(new { path, oldContentPreview = oldContent.Length > 100 ? oldContent[..100] + "..." : oldContent });
                var approved = await _approval.RequestApprovalAsync("edit", argsJson, cancellationToken).ConfigureAwait(false);
                if (!approved)
                {
                    return FormatBlocked(path, "user denied approval");
                }
            }

            // (1) 解析路径(归一化 + 越界判断)—— 跟 Read/Write 一模一样的入口
            var access = _paths.ResolveFilePath(path);
            var resolvedPath = access.Path;
            var needsApproval = access.IsOutsideWorkspace
                || _sensitive?.IsSensitive(resolvedPath) == true;

            // (1.5) 编译产物过滤 —— 跟 ReadFileTool/WriteFileTool/GrepTool/GlobTool 同款
            //   bin/ obj/ node_modules/ .git/ 等一律不改(下次 build 覆盖 / 改 VCS 是大事故)
            //   越界写不走这步(用户已通过越界审批/严格模式,有自己的理由;不能用 ignore 再挡一次)
            //   放在 File.Exists 检查之前 → ignore 命中直接返,根本不去碰磁盘
            if (!access.IsOutsideWorkspace)
            {
                var relPath = Path.GetRelativePath(_paths.WorkspaceRoot, resolvedPath).Replace('\\', '/');
                if (_ignoreFilter.ShouldIgnore(relPath))
                {
                    return $"[Ignored] {path}: matched ignore filter (compiled artifact or VCS metadata). " +
                           $"If you really need to edit here, ask the user to add a .clawcodeignore override.";
                }
            }

            // (2) 文件存在性检查 —— Edit 不能凭空创建文件(创建是 Write 的活)
            //   Phase Y 调整:提前到这里(原来是第 3 步),为了让 diff preview 在审批前可用
            //   副作用:outside 文件的 "File Not Found" 错误提前到审批前暴露(原来是审批后才暴露)
            if (!File.Exists(resolvedPath))
            {
                return $"[File Not Found] {path}";
            }

            string updatedContent;
            string? diffPreview = null;
            var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            try
            {
                var originalContent = File.ReadAllText(resolvedPath, System.Text.Encoding.UTF8);
                // (3a) 第一次找:Ordinal 严格匹配
                //   Ordinal vs CurrentCulture:"i" 在土耳其语里 CurrentCulture 匹配成 "İ"
                //   Edit 工具不能容忍这种"文化差异"——必须严格 byte-for-byte
                //   IndexOf 返回 -1 表示没找到
                var indexOfMatch = originalContent.IndexOf(oldContent, StringComparison.Ordinal);
                // (3b) 找不到 → 抛 InvalidOperationException(不是 Access Denied,是逻辑错误)
                if (indexOfMatch == -1)
                {
                    return $"[Edit Error] {path}: oldContent not found in file. Check whitespace, indentation, line endings.";
                }
                // (3c) 多匹配 → 业务逻辑错,返回字符串
                // 唯一性检查 —— 这是 EditFileTool 的** 核心安全机制**
                if (originalContent.IndexOf(oldContent, indexOfMatch + oldContent.Length, StringComparison.Ordinal) != -1)
                {
                    return $"[Edit Error] {path}: oldContent appears multiple times. Include more surrounding context to make it unique.";
                }
                // (3d) 拼接新内容 + 计算 diff preview(只在需要审批时算)
                updatedContent = originalContent.Substring(0, indexOfMatch)
                    + newContent
                    + originalContent.Substring(indexOfMatch + oldContent.Length);
                if (needsApproval)
                {
                    diffPreview = DiffRenderer.MakeUnified(originalContent, updatedContent, path, contextLines: 3);
                }
            }
            catch (IOException ex)
            {
                return $"[Edit Error] {path}: {ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"[Edit Error] {path}: {ex.Message}";
            }

            // (4) 越界 / 敏感路径审批(带 diff preview)
            //   顺序:先 outside,再 sensitive —— 跟原代码一致
            //   两处都传 diffPreview,让用户在拍板前看到"会改成什么样"
            if (access.IsOutsideWorkspace)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Path '{path}' resolves outside the workspace root '{_paths.WorkspaceRoot}'.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                var decision2 = await _approval.RequestOutsideWorkspaceAccessAsync("edit", access.Path, diffPreview, cancellationToken).ConfigureAwait(false);
                if (!decision2.Approved)
                {
                    return $"[Access Denied] {decision2.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            if (_sensitive?.IsSensitive(resolvedPath) == true)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Refusing to edit sensitive path '{path}' in strict mode.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' matches a sensitive-path pattern and no approval callback is registered.";
                }
                var sensDecision = await _approval.RequestOutsideWorkspaceAccessAsync("edit-sensitive", resolvedPath, diffPreview, cancellationToken).ConfigureAwait(false);
                if (!sensDecision.Approved)
                {
                    return $"[Access Denied] {sensDecision.Reason ?? $"sensitive path '{path}' denied"}";
                }
            }

            // (5) 写回 —— UTF-8 无 BOM,跟 WriteFileTool 一样的编码策略
            try
            {
                await File.WriteAllTextAsync(resolvedPath, updatedContent, utf8NoBom, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                return $"[Edit Error] {path}: {ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"[Edit Error] {path}: {ex.Message}";
            }

            // 返回结果:让 LLM 知道成功 + 改了多大一块(字符数 LLM 能直接判断"改对了没")
            return $"Successfully replaced {oldContent.Length} characters with {newContent.Length} characters in file: {path}.";
        }

        // 跟 WriteFileTool.FormatBlocked 同款前缀风格
        private static string FormatBlocked(string path, string? reason)
        {
            return $"[Blocked] edit: {path}\nReason: {reason ?? "policy denied"}";
        }
    }
}