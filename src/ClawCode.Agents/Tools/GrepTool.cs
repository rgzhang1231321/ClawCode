using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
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
    ///   - path="src"                限定搜索范围
    /// 
    /// 流程:
    ///   (1) 解析 path(搜索根)—— 越界走 approval(operation="grep")
    ///   (2) 编译 regex(失败 → 立即返回错误,别让 LLM 看到空结果瞎调)
    ///   (3) 编译 includePattern(可选)—— 复用 Glob 的翻译逻辑
    ///   (4) 递归枚举文件,逐行读 + 正则匹配
    ///   (5) 截断到 maxResults(防止 context 撑爆)
    ///   (6) 输出 file:line: content(跟 ripgrep 默认格式一致)
    /// </remarks>
    public sealed class GrepTool
    {
        // 最多返回 100 条匹配 —— 超过的提示 LLM 缩小范围
        // 为什么是 100:ReadFileTool 一次最多读几屏,100 行匹配 + LLM 自己写的指令刚好够用
        // 真要全文搜,LLM 用 ReadFileTool 分页读更靠谱
        private const int MaxResults = 100;

        // 跟其他文件工具完全一样的模板
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;

        public GrepTool(string? workspaceRoot = null, IFrameworkApprovalCallback? approval = null, bool strictMode = false)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
        }

        [Description("Search for a regex pattern in file contents. Returns matching lines as 'file:line: content'. Use includePattern to filter by file glob (e.g. '**/*.cs').")]
        public async Task<string> GrepAsync(
            [Description("Regex pattern to search for. Special regex chars need escaping (e.g. '\\.' to match a literal dot).")]
            string pattern,
            [Description("Base directory to search in. Defaults to workspace root. Can be a relative path or absolute.")]
            string? path = null,
            [Description("Optional glob pattern to filter files (e.g. '**/*.cs' for all C# files recursively). Defaults to all files.")]
            string? includePattern = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                return "[Error] Grep requires a non-empty 'pattern' argument.";
            }
            // (1) 解析 path(搜索根,默认 workspace 根)
            var access = _paths.ResolveDirectoryPath(path);
            // (2) 越界处理 —— 跟其他工具一模一样的模式
            if (access.IsOutsideWorkspace)
            {
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path ?? "(workspace root)"}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                // operation="grep":UI/审计据此区分这次操作的类型(跟 "read"/"write"/"edit"/"glob" 平级)
                var decision = await _approval.RequestOutsideWorkspaceAccessAsync("grep", access.Path, cancellationToken).ConfigureAwait(false);
                if (!decision.Approved)
                {
                    return $"[Access Denied] {decision.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            var searchRoot = access.Path;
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
            // (5) 编译 includePattern(可选)—— 复用 Glob 的翻译逻辑
            //   TODO Phase 6+:把 GlobToRegex 提到独立文件,GlobTool 和 GrepTool 共用
            //   现在复制一份,先让 Phase 5 跑通
            //   只在用户传了 includePattern 时才编译(避免无谓开销)
            Regex? includeRegex = null;
            if (!string.IsNullOrWhiteSpace(includePattern))
            {
                includeRegex = GlobToRegex(includePattern);
            }
            // (6) 递归枚举 + 逐行搜索
            var results = new List<string>();
            var truncated = false;
            var enumerationOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
            };
            foreach (var file in Directory.EnumerateFiles(searchRoot, "*", enumerationOptions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (truncated) break;  // 达到上限后跳出外层循环
                // (6a) includePattern 过滤 —— 不匹配就跳过这个文件(连读都不读)
                //   relativePath 是相对 searchRoot 的(统一用 / 分隔)
                var relativePath = Path.GetRelativePath(searchRoot, file).Replace('\\', '/');
                if (includeRegex != null && !includeRegex.IsMatch(relativePath))
                {
                    continue;
                }
                // (6b) 读文件 + 逐行匹配
                //   try/catch 三个常见异常都选择跳过:Grep 是"搜索"工具,单个文件失败不该让整个搜索崩
                //   UnauthorizedAccessException:无权限(共享给 EnumerationOptions.IgnoreInaccessible 的兄弟逻辑,文件级也跳过)
                //   IOException:文件被锁/损坏(Windows 上经常发生,比如 .pdb/.exe 正在被 VS 编译)
                //   DecoderFallbackException:二进制文件(UTF-8 解码失败,直接当二进制跳过)
                try
                {
                    using var reader = new StreamReader(file, Encoding.UTF8);
                    int lineNo = 0;
                    string? line;
                    while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) != null)
                    {
                        lineNo++;
                        if (regex.IsMatch(line))
                        {
                            results.Add($"{relativePath}:{lineNo}: {line}");
                            // 达到 maxResults 就停,不浪费 IO 继续扫剩余文件
                            if (results.Count >= MaxResults)
                            {
                                truncated = true;
                                break;
                            }
                        }
                    }
                }
                catch (UnauthorizedAccessException) { /* 跳过无权限文件 */ }
                catch (IOException) { /* 跳过被锁/损坏的文件 */ }
                catch (DecoderFallbackException) { /* 跳过二进制文件 */ }
            }
            // (7) 格式化输出 —— 跟 ripgrep 默认格式一致(file:line: content)
            if (results.Count == 0)
            {
                return $"No matches found for pattern '{pattern}' in {searchRoot}.";
            }
            var header = $"Found {results.Count} matches for pattern '{pattern}'";
            if (includePattern != null) header += $" (in files matching '{includePattern}')";
            header += $" in {searchRoot}";
            var footer = truncated
                ? $"\n\n(Results truncated to {MaxResults} matches. Use a more specific pattern or includePattern to narrow results.)"
                : "";
            return header + ":\n" + string.Join("\n", results) + footer;
        }

        // =====================================================================
        // Glob → Regex 转换(从 GlobTool 复制)
        //   之所以复制:GrepTool 要"按 glob 过滤文件",GlobTool 要"按 glob 找文件",逻辑完全一样
        //   2 个工具时还能容忍,Phase 6+ 有 3+ 个工具用 glob 过滤时一定要抽到独立文件
        //   抽出来时这个方法跟着改名为 GlobMatcher.Compile
        // =====================================================================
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
