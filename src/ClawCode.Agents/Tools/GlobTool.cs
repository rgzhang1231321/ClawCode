using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// Glob 模式搜索工具 —— 按文件名模式找文件。
    /// 行为:给个 glob 模式(如 **/*.cs) → 返回所有匹配的文件路径列表。
    /// </summary>
    /// <remarks>
    /// 支持的 glob 语法(简化版,够 LLM 用):
    ///   *    匹配除 / 外的任意字符(单段)
    ///   **   匹配任意字符(含 /,多段)
    ///   ?    匹配单个字符
    /// 不支持 []/{} 这类字符集 —— LLM 用不上,加了反而复杂
    /// 
    /// 典型 LLM 用法:
    ///   - pattern="**/*.cs"        找所有 C# 文件
    ///   - pattern="**/Program.cs"  按文件名找特定文件
    ///   - path="src"               限定搜索范围到 src/ 子目录
    /// 
    /// 流程:
    ///   (1) 解析 path(搜索根,默认 workspace 根)—— 越界走 approval
    ///   (2) 把 glob 模式编译成正则
    ///   (3) 递归枚举搜索根下所有文件
    ///   (4) 每个文件路径转成相对搜索根的路径,用正则匹配
    ///   (5) 排序后返回(确定性输出)
    /// </remarks>
    public sealed class GlobTool
    {
        // 跟 Read/Write/Edit 完全一样的模板:实例 + 构造注入
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;

        public GlobTool(string? workspaceRoot = null, IFrameworkApprovalCallback? approval = null, bool strictMode = false)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
        }

        [Description("Find files matching a glob pattern. Supports * (any chars except /), ** (any chars including /), and ? (single char). Returns paths relative to the search path.")]
        public async Task<string> GlobAsync(
            [Description("Glob pattern like '**/*.cs' or 'src/**/*.txt'. Matched against paths relative to the search path.")]
            string pattern,
            [Description("Base directory to search in. Defaults to workspace root. Can be a relative path (e.g. 'src') or absolute.")]
            string? path = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                return "[Error] Glob requires a non-empty 'pattern' argument (e.g. '**/*.cs').";
            }
            // (1) 解析 path(搜索根,默认 workspace 根)
            var access = _paths.ResolveDirectoryPath(path);
            // (2) 越界处理 —— 跟 Read/Write/Edit 一模一样的模式
            if (access.IsOutsideWorkspace)
            {
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path ?? "(workspace root)"}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                // operation="glob":UI/审计据此区分这次操作的类型(跟 "read"/"write"/"edit" 平级)
                var decision = await _approval.RequestOutsideWorkspaceAccessAsync("glob", access.Path, cancellationToken).ConfigureAwait(false);
                if (!decision.Approved)
                {
                    return $"[Access Denied] {decision.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            var searchRoot = access.Path;
            // (3) 检查搜索根是否存在 —— path 解析过了但物理上可能不存在
            if (!Directory.Exists(searchRoot))
            {
                return $"[Directory not found] {searchRoot}";
            }
            // (4) 编译 glob 模式 → 正则
            var regex = GlobToRegex(pattern);
            // (5) 递归枚举 —— EnumerationOptions 是新 API(.NET Core 3.0+),精细控制
            //   RecurseSubdirectories=true:递归子目录
            //   IgnoreInaccessible=true:撞到无权限目录(如 system32)安静跳过,不抛
            //   这点对 Glob 特别重要:搜整个 workspace 时肯定会撞到只读/系统目录
            var enumerationOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
            };
            var results = new List<string>();
            foreach (var file in Directory.EnumerateFiles(searchRoot, "*", enumerationOptions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 转成相对搜索根的路径(去掉 searchRoot 前缀,统一用 / 分隔)
                //   Windows 路径用 \,Linux 用 / —— 统一成 / 让 LLM 看到的格式跨平台稳定
                var relativePath = Path.GetRelativePath(searchRoot, file).Replace('\\', '/');
                if (regex.IsMatch(relativePath))
                {
                    results.Add(relativePath);
                }
            }
            // (6) 排序 —— 确定性输出,LLM 多次看到的顺序一致(对 diff/缓存友好)
            //   Ordinal 跟 ReadFileTool 的 StringComparison.Ordinal 保持一致
            results.Sort(StringComparer.Ordinal);
            // (7) 格式化输出 —— 包含 searchRoot 让 LLM 知道"这些路径是相对于哪个目录的"
            //   后续要把结果传给 ReadFileTool,需要把 searchRoot + relativePath 拼起来
            if (results.Count == 0)
            {
                return $"No files found matching pattern '{pattern}' in {searchRoot}.";
            }
            return $"Found {results.Count} files matching '{pattern}' in {searchRoot}:\n" + string.Join("\n", results);
        }

        // =====================================================================
        // Glob → Regex 转换
        //   **/  → (.*/)?    零或多个目录(含尾随 /)
        //   **   → .*         任意字符
        //   *    → [^/]*      任意非 / 字符
        //   ?    → .          单个字符
        //   其他 → 字面量(regex 元字符要转义)
        // =====================================================================
        // 关键技巧:用 \x00/\x01/\x02/\x03 做"占位符"
        //   步骤 1:把 glob 通配符替换成占位符(占位符是控制字符,正常文件名里没有)
        //   步骤 2:Regex.Escape 转义所有 regex 元字符(占位符不在元字符列表里,安全)
        //   步骤 3:把占位符换回真正的 regex 片段
        // 这样既不会把 * 错误地转义成 \*,又能处理 .( [ 这些 regex 元字符
        // 顺序敏感:**/ 必须先于 ** 替换(否则 **/ 会被分成两个 ** + /)
        private static Regex GlobToRegex(string pattern)
        {
            var normalized = pattern
                .Replace("**/", "\x00")  // 必须先于 ** 替换
                .Replace("**", "\x01")
                .Replace("*", "\x02")
                .Replace("?", "\x03");

            var escaped = Regex.Escape(normalized);

            var regexPattern = escaped
                .Replace("\x00", "(.*/)?")
                .Replace("\x01", ".*")
                .Replace("\x02", "[^/]*")
                .Replace("\x03", ".");

            return new Regex("^" + regexPattern + "$", RegexOptions.Compiled);
        }
    }
}
