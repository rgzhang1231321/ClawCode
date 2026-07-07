using ClawCode.Core.Observability;
using ClawCode.Core.Security;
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
        // ignore filter:挡 bin/ obj/ node_modules/ .git/ 等噪音(LLM 用 Glob 搜代码时不需要看到这些)
        //   构造时一次性读 .gitignore + .clawcodeignore + 内置默认
        //   workspaceRoot 为空时退到 Environment.CurrentDirectory(IgnoreFilter.WithDefaults 自己处理)
        private readonly IgnoreFilter _ignoreFilter;
        // 敏感路径探测:对搜索根(目录)做 content-based 检查
        //   跟 ReadFileTool 一样:命中走 approval,严格模式直接抛
        //   命中整个搜索根(例如搜 ~/.aws)比命中单文件更危险 —— 一次列完所有凭据
        private readonly SensitivePathMatcher? _sensitive;

        public GlobTool(string? workspaceRoot = null, IFrameworkApprovalCallback? approval = null, bool strictMode = false, SensitivePathMatcher? sensitivePaths = null)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            _ignoreFilter = IgnoreFilter.WithDefaults(workspaceRoot ?? Environment.CurrentDirectory);
            _sensitive = sensitivePaths;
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
            // (2) 越界读 —— 直接放行,不审批(Phase Y4:越界读不用审批,跟 ReadFileTool 同款)
            //   Glob 只列文件名,不读内容,安全风险更低
            var searchRoot = access.Path;
            // (2.5) 敏感路径探测 —— 搜索根本身在敏感位置(例如 ~/.aws)→ 拦,哪怕只列文件名
            //   content-based 越界也拦,跟 ReadFileTool 同款
            if (_sensitive?.IsSensitive(searchRoot) == true)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Refusing to enumerate sensitive path '{path}' in strict mode.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' matches a sensitive-path pattern and no approval callback is registered.";
                }
                var sensDecision = await _approval.RequestOutsideWorkspaceAccessAsync("glob-sensitive", searchRoot, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!sensDecision.Approved)
                {
                    return $"[Access Denied] {sensDecision.Reason ?? $"sensitive path '{path}' denied"}";
                }
            }
            // (3) 检查搜索根是否存在 —— path 解析过了但物理上可能不存在
            if (!Directory.Exists(searchRoot))
            {
                return $"[Directory not found] {searchRoot}";
            }
            // (4) 编译 glob 模式 → 正则
            var regex = GlobMatcher.Compile(pattern);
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
                // ignore filter 过滤 —— bin/ obj/ node_modules/ 等跳过
                if (_ignoreFilter.ShouldIgnore(relativePath))
                {
                    continue;
                }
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
    }
}
