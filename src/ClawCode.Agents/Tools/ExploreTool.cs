using ClawCode.Agents.Tools.Ast;
using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.Security;
using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TreeSitter;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// smart-explore 工具 —— Phase 19 → Phase 2 多语言抽象改造。
    /// 用 tree-sitter 把文件结构化成大纲 / 类成员 / 方法体 / 标识符引用,
    /// 让 LLM 不用全文 read 就能"看"代码骨架,大幅省 context。
    ///
    /// 四种 action(每个 ≤ 5KB 输出,防 LLM context 撑爆):
    ///   - outline    列出 class/interface/record/struct/enum/method/property 名字 + 行号
    ///   - class      找指定类的所有成员(method/property/field),按行号排序
    ///   - function   拉指定方法的整段方法体(含 body),省去 LLM 全文 read
    ///   - references 在指定文件里找 identifier 的所有出现位置(行号 + 上下文 30 字符)
    ///
    /// 走 ReadFileTool 同款模式:WorkspacePathResolver + IgnoreFilter + SensitivePathMatcher
    ///   越界读不审批(跟 ReadFile 一致,纯只读工具)
    ///   sensitive 路径仍然走 approval
    ///
    /// Phase 2 改造:
    ///   - 不再直接调具体 parser,改走 LanguageParserRegistry + SymbolExtractorRegistry 路由
    ///   - 不再有 C# 特化逻辑(capture name switch / FindEnclosingClass / ExtractContext)
    ///     全部下沉到各语言的 ISymbolExtractor 实现
    ///   - 输出格式由 SymbolTextSerializer 统一序列化(所有语言共用)
    ///   - 5KB 截断逻辑保留,作用在序列化后的文本上(走 SymbolTextSerializer.Truncate)
    /// </summary>
    public sealed class ExploreTool
    {
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        private readonly SensitivePathMatcher? _sensitive;
        // ignore filter:挡 bin/ obj/ node_modules/ .git/ 等(跟 Read/Glob/Grep 同款)
        private readonly IgnoreFilter _ignoreFilter;

        public ExploreTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            SensitivePathMatcher? sensitivePaths = null)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            _sensitive = sensitivePaths;
            _ignoreFilter = IgnoreFilter.WithDefaults(workspaceRoot ?? Environment.CurrentDirectory);
        }

        [Description("Explore a source file's structure with tree-sitter (AST-based). " +
            "Use this instead of ReadFile when you only need the skeleton (outline), members of a class, " +
            "the body of a function, or where a symbol is referenced. " +
            "Output is capped at 5KB per call. " +
            "Supported actions: 'outline' (file skeleton, no symbol), 'class' (members of a class, requires symbol), " +
            "'function' (whole method body, requires symbol), 'references' (identifier occurrences in file, requires symbol).")]
        public async Task<string> ExploreAsync(
            [Description("Action to perform: 'outline' | 'class' | 'function' | 'references'.")]
            string action,
            [Description("Absolute or relative path to a source file. Must be inside the workspace (or explicitly approved for outside access).")]
            string path,
            [Description("Symbol name (class/function/identifier) — required for 'class'/'function'/'references', ignored for 'outline'.")]
            string? symbol = null,
            CancellationToken cancellationToken = default)
        {
            // 1. 参数兜底
            if (string.IsNullOrWhiteSpace(action))
            {
                return "[Error] Explore requires a non-empty 'action' argument. " +
                       "Valid values: outline, class, function, references.";
            }
            if (string.IsNullOrWhiteSpace(path))
            {
                return "[Error] Explore requires a non-empty 'path' argument.";
            }
            var act = action.Trim().ToLowerInvariant();
            if (act != "outline" && act != "class" && act != "function" && act != "references")
            {
                return $"[Error] Explore: unknown action '{action}'. Valid: outline, class, function, references.";
            }
            if ((act == "class" || act == "function" || act == "references") && string.IsNullOrWhiteSpace(symbol))
            {
                return $"[Error] Explore action '{act}' requires a non-empty 'symbol' argument.";
            }

            // 2. 解析路径(越界严格模式抛;非严格走 approval)
            var access = _paths.ResolveFilePath(path);
            var resolvedPath = access.Path;
            cancellationToken.ThrowIfCancellationRequested();

            // 3. 敏感路径探测(跟 ReadFileTool 一致)
            if (_sensitive?.IsSensitive(resolvedPath) == true)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Refusing to access sensitive path '{path}' in strict mode.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' matches a sensitive-path pattern and no approval callback is registered.";
                }
                var sensDecision = await _approval.RequestOutsideWorkspaceAccessAsync("read-sensitive", resolvedPath, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!sensDecision.Approved)
                {
                    return $"[Access Denied] {sensDecision.Reason ?? $"sensitive path '{path}' denied"}";
                }
            }

            // 4. 越界走 approval(跟 ReadFile 一致:读不修改文件系统,走 approval 但有 approval 即可)
            if (access.IsOutsideWorkspace)
            {
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                var dirDecision = await _approval.RequestOutsideWorkspaceAccessAsync("read", resolvedPath, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!dirDecision.Approved)
                {
                    return $"[Access Denied] {dirDecision.Reason ?? "user denied access to path outside workspace"}";
                }
            }

            // 5. 文件存在性
            if (!File.Exists(resolvedPath))
            {
                return $"[File Not Found] {path}";
            }

            // 6. ignore filter(workspace 内的 bin/obj/node_modules 等)
            if (!access.IsOutsideWorkspace)
            {
                var relPathIgnore = Path.GetRelativePath(_paths.WorkspaceRoot, resolvedPath).Replace('\\', '/');
                if (_ignoreFilter.ShouldIgnore(relPathIgnore))
                {
                    return $"[Ignored] {path}: matched ignore filter (compiled artifact or VCS metadata). " +
                           "If you really need to explore this, ask the user to add a .clawcodeignore override.";
                }
            }

            // 7. 扩展名路由(替换原 .cs 硬限制 —— Phase 2 多语言抽象)
            //   跟 ReadFile 不一样:ReadFile 不在意扩展名,Explore 强限定
            //   因为 tree-sitter 不支持的 grammar 会大量产生 error node,输出乱七八糟
            var ext = Path.GetExtension(resolvedPath);
            var parser = LanguageParserRegistry.ForExtension(ext);
            var extractor = SymbolExtractorRegistry.ForExtension(ext);
            if (parser is null || extractor is null)
            {
                return $"[Unsupported] Explore currently supports: {LanguageParserRegistry.SupportedExtensionsList}. " +
                       $"Got extension '{ext}'. Use ReadFile for other languages.";
            }

            // 8. 读源码 + parse
            string source;
            try
            {
                source = await File.ReadAllTextAsync(resolvedPath, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                return $"[Read Error] {path}: {ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"[Read Error] {path}: {ex.Message}";
            }

            // 9. parse + 路由到 action handler
            //   relPath 用于 Symbol.File 字段(给 LLM 看的相对路径,跨语言统一)
            //   原始 path 用于 File: 头(用户给什么就显示什么,跟原行为一致)
            Tree? tree = null;
            try
            {
                tree = parser.Parse(source);
                var relPath = Path.GetRelativePath(_paths.WorkspaceRoot, resolvedPath).Replace('\\', '/');

                // 10. 路由到 ISymbolExtractor + SymbolTextSerializer
                string output = act switch
                {
                    "outline" => RenderOutline(extractor, tree, relPath, path),
                    "class" => RenderClass(extractor, tree, relPath, path, symbol!),
                    "function" => RenderFunction(extractor, tree, path, symbol!),
                    "references" => RenderReferences(extractor, tree, path, symbol!),
                    _ => "[Error] internal action routing failed"  // 不会走到(action 上面校验过)
                };

                // 11. 截断到 5KB(footer 跟 ReadFile 风格对齐)
                return SymbolTextSerializer.Truncate(output);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // tree-sitter 解析失败(语法错 / 文件损坏) → 显式错误,LLM 看到换工具
                return $"[Parse Error] {path}: {ex.GetType().Name}: {ex.Message}. " +
                       "The source may have syntax errors. Use ReadFile to inspect the file directly.";
            }
            finally
            {
                tree?.Dispose();
            }
        }

        // ===================================================================
        // 4 个 action handler —— 全部走 ISymbolExtractor + SymbolTextSerializer
        //   ExploreTool 自己不持有任何 tree-sitter 节点字面量 / capture name
        //   (grep 验证:ExploreTool.cs 里没有 tree-sitter 节点字面量 / capture name)
        // ===================================================================

        private static string RenderOutline(
            ISymbolExtractor extractor, Tree tree, string relPath, string path)
        {
            var symbols = extractor.ExtractSymbols(tree, relPath);
            return SymbolTextSerializer.SerializeOutline(path, symbols);
        }

        private static string RenderClass(
            ISymbolExtractor extractor, Tree tree, string relPath, string path, string symbol)
        {
            // class action 只查 kind="class"(跟原 ExploreTool 行为一致 —— 不查 interface/struct)
            var classSymbol = extractor.FindSymbol(tree, relPath, symbol, SymbolKinds.Class);
            return SymbolTextSerializer.SerializeClass(path, symbol, classSymbol);
        }

        private static string RenderFunction(
            ISymbolExtractor extractor, Tree tree, string path, string symbol)
        {
            // function action 走 method body 提取(extractor 把 SymbolKind.Method 翻译到具体节点)
            var body = extractor.GetSymbolBody(tree, symbol, SymbolKinds.Method);
            return SymbolTextSerializer.SerializeFunction(path, symbol, body);
        }

        private static string RenderReferences(
            ISymbolExtractor extractor, Tree tree, string path, string symbol)
        {
            var refs = extractor.FindReferences(tree, symbol);
            return SymbolTextSerializer.SerializeReferences(path, symbol, refs);
        }
    }
}
