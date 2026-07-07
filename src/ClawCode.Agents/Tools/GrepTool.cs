using ClawCode.Core.Observability;
using ClawCode.Core.Security;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 内容搜索工具 —— 在文件**内容**里搜正则(跟 Glob 搜文件名是孪生兄弟)。
    /// 行为:给个 regex 模式 → 返回所有匹配的行,格式:"file:line: content"。
    /// </summary>
    /// <remarks>
    /// 跟 Glob 的区别:
    ///   Glob  搜文件名(路径匹配) → 返回文件路径列表
    ///   Grep  搜文件内容(内容匹配) → 返回匹配行(file:line: content)
    ///
    /// pattern 是 **regex**(不是字面量):"hello|world" 匹配 "hello" 或 "world"
    ///   LLM 想搜字面量,需要转义特殊字符(如 "\." 匹配真正的点)
    ///   这跟 ripgrep/grep -E 一致
    ///
    /// 典型 LLM 用法:
    ///   - pattern="class.*Tool"     找所有类定义
    ///   - pattern="TODO"            找所有 TODO 注释
    ///   - includePattern="**/*.cs"  只搜 .cs 文件(注意 **/ 必须有才能递归)
    ///   - type="ts"                等同 includePattern="*.ts",语义更直观
    ///   - path="src"                限定搜索范围
    ///   - contextLines=3            像 grep -C 3,匹配行前后各 3 行
    ///   - outputMode="files_with_matches"  只列文件不展开内容(像 ripgrep -l)
    ///   - outputMode="count"        每文件一行 "file: count"
    ///
    /// 流程:
    ///   (1) 解析 path(搜索根)—— 越界走 approval(operation="grep")
    ///   (2) 编译 regex(失败 → 立即返回错误,别让 LLM 看到空结果瞎调)
    ///   (3) 编译 includePattern(可选)—— 复用 GlobMatcher;type 翻译成 glob
    ///   (4) 递归枚举文件,逐行读 + 正则匹配
    ///   (5) 截断到 maxResults(防止 context 撑爆)
    ///   (6) 按 outputMode 格式化输出(content 默认 / files_with_matches / count)
    /// </remarks>
    public sealed class GrepTool
    {
        // 默认 + 硬上限,防 DoS(LLM 传 int.MaxValue)
        private const int DefaultMaxResults = 100;
        private const int MaxResultsHardCap = 1_000;

        // type → glob 翻译表
        //   LLM 写 type="ts" 比 includePattern="*.ts" 更直观
        //   简表 —— LLM 真正常用的大约 8 种,其它走 includePattern
        private static readonly IReadOnlyDictionary<string, string> TypeToGlob =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["cs"] = "*.cs", ["ts"] = "*.ts", ["tsx"] = "*.tsx",
                ["js"] = "*.js", ["jsx"] = "*.jsx", ["mjs"] = "*.mjs",
                ["py"] = "*.py", ["go"] = "*.go", ["rs"] = "*.rs", ["java"] = "*.java",
                ["cpp"] = "*.cpp", ["cc"] = "*.cc", ["cxx"] = "*.cxx",
                ["c"] = "*.c", ["h"] = "*.h", ["hpp"] = "*.hpp",
                ["sh"] = "*.sh", ["bash"] = "*.bash", ["zsh"] = "*.zsh",
                ["rb"] = "*.rb", ["php"] = "*.php", ["swift"] = "*.swift", ["kt"] = "*.kt",
                ["json"] = "*.json", ["yaml"] = "*.yaml", ["yml"] = "*.yml",
                ["xml"] = "*.xml", ["html"] = "*.html", ["css"] = "*.css", ["scss"] = "*.scss",
                ["sql"] = "*.sql", ["md"] = "*.md", ["toml"] = "*.toml",
            };

        // 跟其他文件工具完全一样的模板
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        // ignore filter:挡 bin/ obj/ node_modules/ .git/ 等(跟 GlobTool 同款)
        private readonly IgnoreFilter _ignoreFilter;
        // 敏感路径探测:对搜索根(目录)做 content-based 检查,跟 GlobTool 同款
        private readonly SensitivePathMatcher? _sensitive;

        public GrepTool(string? workspaceRoot = null, IFrameworkApprovalCallback? approval = null, bool strictMode = false, SensitivePathMatcher? sensitivePaths = null)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            _ignoreFilter = IgnoreFilter.WithDefaults(workspaceRoot ?? Environment.CurrentDirectory);
            _sensitive = sensitivePaths;
        }

        [Description("Search for a regex pattern in file contents. Returns matching lines as 'file:line: content' by default. " +
            "Use includePattern or type to filter by file extension. " +
            "outputMode can be 'content' (default), 'files_with_matches' (just file paths), or 'count' (per-file match count). " +
            "contextLines=N adds N lines before and after each match (like grep -C).")]
        public async Task<string> GrepAsync(
            [Description("Regex pattern to search for. Special regex chars need escaping (e.g. '\\.' to match a literal dot).")]
            string pattern,
            [Description("Base directory to search in. Defaults to workspace root. Can be a relative path or absolute.")]
            string? path = null,
            [Description("Optional glob pattern to filter files (e.g. '**/*.cs' for all C# files recursively). Overrides type if both are given.")]
            string? includePattern = null,
            [Description("Context lines before and after each match (like grep -C). 0 = show only matching lines. Default 0. Must be >= 0.")]
            int? contextLines = null,
            [Description("Max number of matches (or files) to return. 1-1000, default 100. Limits output size to avoid context blow-up.")]
            int? maxResults = null,
            [Description("Output mode: 'content' (default, file:line: content), 'files_with_matches' (just file paths), 'count' (per-file match count). Case-insensitive.")]
            string? outputMode = null,
            [Description("File type filter, e.g. 'cs', 'ts', 'py', 'go'. Maps to '*.cs' / '*.ts' etc. Equivalent to setting includePattern='*.<type>'. Ignored if includePattern is also given.")]
            string? type = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                return "[Error] Grep requires a non-empty 'pattern' argument.";
            }

            // 参数校验 —— 错误尽早暴露,LLM 看到 [Error] 会改自己的调用
            var ctx = contextLines ?? 0;
            if (ctx < 0)
            {
                return "[Error] Grep contextLines must be >= 0.";
            }
            var max = maxResults ?? DefaultMaxResults;
            if (max < 1 || max > MaxResultsHardCap)
            {
                return $"[Error] Grep maxResults must be between 1 and {MaxResultsHardCap}.";
            }
            var mode = (outputMode ?? "content").Trim().ToLowerInvariant();
            if (mode != "content" && mode != "files_with_matches" && mode != "count")
            {
                return "[Error] Grep outputMode must be 'content', 'files_with_matches', or 'count'.";
            }

            // type 翻译:includePattern 优先(type 跟它冲突时静默忽略 type,跟工具注释一致)
            string? effectiveInclude = includePattern;
            if (string.IsNullOrWhiteSpace(effectiveInclude) && !string.IsNullOrWhiteSpace(type))
            {
                if (!TypeToGlob.TryGetValue(type.Trim(), out var glob))
                {
                    var supported = string.Join(", ", TypeToGlob.Keys.OrderBy(k => k));
                    return $"[Error] Grep received unknown type '{type}'. Supported: {supported}.";
                }
                effectiveInclude = glob;
            }

            // (1) 解析 path(搜索根,默认 workspace 根)
            var access = _paths.ResolveDirectoryPath(path);
            // (2) 越界读 —— 直接放行,不审批(Phase Y4:越界读不用审批,跟 ReadFileTool/GlobTool 同款)
            //   Grep 跟 Glob 同款安全等级:只读文件内容不修改
            var searchRoot = access.Path;
            // (2.5) 敏感路径探测 —— 搜索根本身在敏感位置 → 拦,跟 GlobTool 同款
            if (_sensitive?.IsSensitive(searchRoot) == true)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Refusing to search sensitive path '{path}' in strict mode.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' matches a sensitive-path pattern and no approval callback is registered.";
                }
                var sensDecision = await _approval.RequestOutsideWorkspaceAccessAsync("grep-sensitive", searchRoot, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!sensDecision.Approved)
                {
                    return $"[Access Denied] {sensDecision.Reason ?? $"sensitive path '{path}' denied"}";
                }
            }
            // (3) 检查搜索根是否存在
            if (!Directory.Exists(searchRoot))
            {
                return $"[Directory not found] {searchRoot}";
            }
            // (4) 编译 regex —— 失败立即返回,别让 LLM 看到空结果误以为"没找到"
            //   越早暴露错误越好:LLM 看到 "[Invalid regex]" 会立刻修自己的 pattern
            //   ArgumentException 是 Regex 构造失败时唯一会抛的异常
            Regex regex;
            try
            {
                regex = new Regex(pattern, RegexOptions.Compiled);
            }
            catch (ArgumentException ex)
            {
                return $"[Invalid regex pattern] {ex.Message}";
            }
            // (5) 编译 includePattern(可选)—— 复用 GlobMatcher(GlobTool 和 ConfigurablePermissionPolicy 共享)
            //   防止三份 glob 语义不同步(Phase 6 policy 是 `*`=`.*`,Phase 5 glob 是 `*`=`[^/]*` 那种坑不再有)
            //   只在用户传了 includePattern 时才编译(避免无谓开销)
            Regex? includeRegex = null;
            if (!string.IsNullOrWhiteSpace(effectiveInclude))
            {
                includeRegex = GlobMatcher.Compile(effectiveInclude);
            }

            // (6) 递归枚举 + 逐行搜索 —— 三种 outputMode 走同一 enumeration
            //   content:每行 match 单独累加(可能含 context)
            //   files_with_matches:每文件去重一次(只记 "该文件有 match")
            //   count:每文件累加 match 数
            //
            //   contextLines 模式(content 模式专用):
            //     - beforeBuffer 滚动存最近 N 行(lineNo, line)
            //     - match 行触发 group:发 before buffer(去重)→ 发 match 行 → 进 after 模式读 N 行
            //     - 跟上一 group 不连续时加 "--" 分隔(像 ripgrep 默认)
            //     - 文件边界清空 buffer(buffer 不能跨文件,lineNo 也不连续)
            var contentLines = new List<string>();
            var fileSet = new SortedSet<string>(StringComparer.Ordinal);
            var fileCount = new Dictionary<string, int>(StringComparer.Ordinal);
            var truncated = false;
            var contentResultCount = 0;  // content 模式下独立计数(达到 maxResults 就停)
            var enumerationOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
            };
            foreach (var file in Directory.EnumerateFiles(searchRoot, "*", enumerationOptions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (truncated) break;  // 达到上限后跳出外层循环

                var relativePath = Path.GetRelativePath(searchRoot, file).Replace('\\', '/');
                if (includeRegex != null && !includeRegex.IsMatch(relativePath))
                {
                    continue;
                }
                // ignore filter:挡 bin/ obj/ node_modules/ 等噪音
                if (_ignoreFilter.ShouldIgnore(relativePath))
                {
                    continue;
                }

                // content 模式 + ctx>0 时启用 buffer;其它情况用简化路径
                var beforeBuffer = (mode == "content" && ctx > 0) ? new Queue<(int lineNo, string line)>() : null;
                var afterLinesLeft = 0;
                var lastEmittedLine = -1;  // 当前 group 已发到的行号(per-file reset)

                try
                {
                    using var reader = new StreamReader(file, Encoding.UTF8);
                    int lineNo = 0;
                    string? line;
                    var perFileMatches = 0;
                    var anyInFile = false;
                    while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) != null)
                    {
                        lineNo++;
                        if (regex.IsMatch(line))
                        {
                            perFileMatches++;
                            anyInFile = true;
                            if (mode == "content" && !truncated)
                            {
                                // (a) 跟上一 group 不连续 → 加 "--"
                                if (lastEmittedLine != -1 && lineNo - ctx > lastEmittedLine + 1 && contentLines.Count > 0)
                                {
                                    contentLines.Add("--");
                                }
                                // (b) 发 before buffer(去重:只发 lineNo > lastEmittedLine 的)
                                if (beforeBuffer != null)
                                {
                                    while (beforeBuffer.Count > 0)
                                    {
                                        var (bLineNo, bLine) = beforeBuffer.Dequeue();
                                        if (bLineNo > lastEmittedLine)
                                        {
                                            contentLines.Add($"{relativePath}:{bLineNo}: {bLine}");
                                            contentResultCount++;
                                        }
                                    }
                                }
                                // (c) 发 match 行
                                contentLines.Add($"{relativePath}:{lineNo}: {line}");
                                contentResultCount++;
                                lastEmittedLine = lineNo;
                                // (d) 进 after 模式
                                afterLinesLeft = ctx;
                                if (contentResultCount >= max)
                                {
                                    truncated = true;
                                    break;
                                }
                            }
                        }
                        else if (mode == "content" && afterLinesLeft > 0 && !truncated)
                        {
                            // after 模式:直接发
                            contentLines.Add($"{relativePath}:{lineNo}: {line}");
                            contentResultCount++;
                            lastEmittedLine = lineNo;
                            afterLinesLeft--;
                            if (contentResultCount >= max)
                            {
                                truncated = true;
                                break;
                            }
                        }
                        else if (beforeBuffer != null)
                        {
                            // normal 模式:滚 before buffer
                            if (beforeBuffer.Count >= ctx) beforeBuffer.Dequeue();
                            beforeBuffer.Enqueue((lineNo, line));
                        }
                    }
                    if (anyInFile)
                    {
                        if (mode == "files_with_matches")
                        {
                            if (fileSet.Count < max) fileSet.Add(relativePath);
                            else { truncated = true; }
                        }
                        else if (mode == "count")
                        {
                            if (fileCount.Count < max) fileCount[relativePath] = perFileMatches;
                            else { truncated = true; }
                        }
                    }
                }
                catch (UnauthorizedAccessException) { /* 跳过无权限文件 */ }
                catch (IOException) { /* 跳过被锁/损坏的文件 */ }
                catch (DecoderFallbackException) { /* 跳过二进制文件 */ }
            }

            // (7) 格式化输出 —— 按 outputMode 分支
            return mode switch
            {
                "content" => FormatContent(pattern, includePattern, searchRoot, contentLines, contentResultCount, max, truncated),
                "files_with_matches" => FormatFilesWithMatches(pattern, searchRoot, fileSet, truncated),
                "count" => FormatCount(pattern, searchRoot, fileCount, truncated),
                _ => "[Error] Grep internal: unknown outputMode after validation (this should be impossible)."  // 不可能到这
            };
        }

        // content 模式输出 —— 跟 ripgrep 默认格式一致
        private static string FormatContent(
            string pattern, string? includePattern, string searchRoot,
            List<string> lines, int count, int max, bool truncated)
        {
            if (count == 0)
            {
                return $"No matches found for pattern '{pattern}' in {searchRoot}.";
            }
            var header = $"Found {count} matches for pattern '{pattern}'";
            if (includePattern != null) header += $" (in files matching '{includePattern}')";
            header += $" in {searchRoot}";
            var footer = truncated
                ? $"\n\n(Results truncated to {max} matches. Use a more specific pattern or includePattern to narrow results.)"
                : "";
            return header + ":\n" + string.Join("\n", lines) + footer;
        }

        // files_with_matches 模式输出 —— 像 ripgrep -l
        private static string FormatFilesWithMatches(
            string pattern, string searchRoot, SortedSet<string> files, bool truncated)
        {
            if (files.Count == 0)
            {
                return $"No files matched pattern '{pattern}' in {searchRoot}.";
            }
            return $"Found {files.Count} files matching pattern '{pattern}' in {searchRoot}:\n" +
                   string.Join("\n", files) +
                   (truncated ? "\n\n(Results truncated. Use a more specific pattern to narrow results.)" : "");
        }

        // count 模式输出 —— 每文件一行 "file: count"
        private static string FormatCount(
            string pattern, string searchRoot, Dictionary<string, int> counts, bool truncated)
        {
            if (counts.Count == 0)
            {
                return $"No matches for pattern '{pattern}' in {searchRoot}.";
            }
            var total = counts.Values.Sum();
            var sb = new StringBuilder();
            sb.AppendLine($"Found {total} matches in {counts.Count} files for pattern '{pattern}' in {searchRoot}:");
            foreach (var (file, count) in counts)
            {
                sb.AppendLine($"{file}: {count}");
            }
            if (truncated)
            {
                sb.AppendLine();
                sb.AppendLine("(Results truncated. Use a more specific pattern to narrow results.)");
            }
            return sb.ToString().TrimEnd();
        }
    }
}
