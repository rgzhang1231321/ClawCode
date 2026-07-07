using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// Python tree-sitter → Symbol 翻译器。Phase 4 新增。
    ///
    /// 设计来源(<see cref="CSharpSymbolExtractor"/>):
    ///   - capture name → kind 映射 —— Python 只有 @cls(class) 和 @fn(class 内 = method,顶层 = function)
    ///   - class action 的成员展开(FindEnclosingClassDefinition 沿 parent 链查 class_definition)
    ///   - function action 的 function_definition body 提取
    ///   - references action 的 ±30 字符上下文(ExtractContext 跟 C# 完全一致 —— 语言无关)
    ///
    /// Python 跟 C# 的关键差异:
    ///   - Python 只有 class_definition / function_definition 两种声明节点(没 interface/struct/record/enum)
    ///   - Python 的 method 实际上是 class 内的 function_definition —— 用 FindEnclosingClassDefinition 区分
    ///   - Python body 是 _suite 隐藏规则,不能在 query 里写 body: (block),
    ///     所以 FunctionBodyQuery 只匹配 name,extractor 用 Node.Parent.Text 拿整段
    ///   - Python 顶层 function 比 C# 常见(脚本场景),outline 必须列出来(kind="function")
    ///
    /// 不持有 tree-sitter Node 引用(Symbol 是纯数据)。所有 Node 引用只在方法内部存在。
    /// </summary>
    internal sealed class PythonSymbolExtractor : ISymbolExtractor
    {
        /// <summary>Python 解析器单例(其 QueryCache 是 static 跨实例共享)。</summary>
        private static readonly PythonAstParser Parser = new();

        // 4 个 query 的 lazy 缓存(跟 CSharpSymbolExtractor 等价)
        private static Query? _outlineQuery;
        private static Query? _classMembersQuery;
        private static Query? _functionBodyQuery;
        private static Query? _identifierRefsQuery;

        private static Query OutlineQuery
            => _outlineQuery ??= Parser.GetOrCreateQuery(PythonQueryCatalog.OutlineQuery);
        private static Query ClassMembersQuery
            => _classMembersQuery ??= Parser.GetOrCreateQuery(PythonQueryCatalog.ClassMembersQuery);
        private static Query FunctionBodyQuery
            => _functionBodyQuery ??= Parser.GetOrCreateQuery(PythonQueryCatalog.FunctionBodyQuery);
        private static Query IdentifierReferencesQuery
            => _identifierRefsQuery ??= Parser.GetOrCreateQuery(PythonQueryCatalog.IdentifierReferencesQuery);

        /// <inheritdoc />
        public LanguageKind Language => LanguageKind.Python;

        // ===================================================================
        // outline:提取所有顶层符号 + 嵌套 Children
        //   顶层: class + 散落 function(模块级 def,不在任何 class 内)
        //   Children: 类内的 function_definition —— 在 outline 里 kind="method"
        // ===================================================================
        public IReadOnlyList<Symbol> ExtractSymbols(Tree tree, string relativePath)
        {
            var root = tree.RootNode;

            // 容器节点(class_definition 节点)
            //   capture.Node 是 identifier;真正的 declaration 是 capture.Node.Parent
            var containers = new List<(Node Decl, string Kind, string Name, int Line, int EndLine)>();
            // 散落的 function(顶层 def,不在 class 内)
            var looseFunctions = new List<(Node Decl, string Kind, string Name, int Line, int EndLine)>();
            // 类内的 function_definition,带 Container 引用
            var membersByContainer = new Dictionary<Node, List<(string Kind, string Name, int Line, int EndLine)>>();

            using var cursor = new QueryCursor();
            cursor.Execute(OutlineQuery, root);
            foreach (var capture in cursor.Captures)
            {
                var node = capture.Node;
                var name = node.Text ?? "";
                var line = node.StartPosition.Row + 1;
                var kind = CaptureNameToKind(capture.Name);
                if (kind is null) continue;

                if (capture.Name == "fn")
                {
                    // function_definition 的 declaration 节点是 identifier 的 parent
                    var decl = node.Parent;
                    var endLine = decl?.EndPosition.Row + 1 ?? line;
                    var container = FindEnclosingClassDefinition(node);
                    if (container is not null)
                    {
                        // 类内 function —— kind 降级为 "method"(outline 视角)
                        if (!membersByContainer.TryGetValue(container, out var list))
                        {
                            list = new List<(string, string, int, int)>();
                            membersByContainer[container] = list;
                        }
                        list.Add((SymbolKinds.Method, name, line, endLine));
                    }
                    else
                    {
                        // 顶层 function —— kind 保持 "function"
                        looseFunctions.Add((decl ?? node, SymbolKinds.Function, name, line, endLine));
                    }
                }
                else
                {
                    // 容器节点(class_definition):identifier 的 parent 才是 declaration
                    var decl = node.Parent ?? node;
                    var endLine = decl.EndPosition.Row + 1;
                    containers.Add((decl, kind, name, line, endLine));
                }
            }

            var result = new List<Symbol>(containers.Count + looseFunctions.Count);

            // 容器(按行号排序,确定性输出)
            foreach (var c in containers.OrderBy(c => c.Line))
            {
                var children = membersByContainer.TryGetValue(c.Decl, out var ml)
                    ? ml.OrderBy(m => m.Line)
                        .Select(m => new Symbol(
                            Kind: m.Kind,
                            Language: LanguageKind.Python,
                            Name: m.Name,
                            File: relativePath,
                            LineStart: m.Line,
                            LineEnd: m.EndLine,
                            Signature: m.Name,
                            Children: Array.Empty<Symbol>()))
                        .ToList()
                    : new List<Symbol>();

                result.Add(new Symbol(
                    Kind: c.Kind,
                    Language: LanguageKind.Python,
                    Name: c.Name,
                    File: relativePath,
                    LineStart: c.Line,
                    LineEnd: c.EndLine,
                    Signature: c.Name,
                    Children: children));
            }

            // 散落的 function(顶层)
            foreach (var f in looseFunctions.OrderBy(f => f.Line))
            {
                result.Add(new Symbol(
                    Kind: f.Kind,
                    Language: LanguageKind.Python,
                    Name: f.Name,
                    File: relativePath,
                    LineStart: f.Line,
                    LineEnd: f.EndLine,
                    Signature: f.Name,
                    Children: Array.Empty<Symbol>()));
            }

            return result;
        }

        // ===================================================================
        // class action:找指定名称的 class,带 Children(成员)
        //   多 class 同名 → 返回第一个(跟 CSharpSymbolExtractor 行为一致)
        //   找不到 → 返回 null
        // ===================================================================
        public Symbol? FindSymbol(Tree tree, string relativePath, string name, string kind)
        {
            // 只支持 class —— Python 没 interface/struct/record/enum
            if (kind != SymbolKinds.Class)
            {
                // 其他 kind 不支持 —— 从 outline symbols 里筛(找不到返回 null)
                var symbols = ExtractSymbols(tree, relativePath);
                return symbols.FirstOrDefault(
                    s => string.Equals(s.Kind, kind, StringComparison.Ordinal)
                         && string.Equals(s.Name, name, StringComparison.Ordinal));
            }

            return FindClassSymbol(tree, relativePath, name);
        }

        private static Symbol? FindClassSymbol(Tree tree, string relativePath, string name)
        {
            var root = tree.RootNode;

            // 收集所有 class_definition(cls capture 的 parent 节点)
            //   key: declaration 节点,value: (line, name)
            var classesByName = new Dictionary<string, List<(int Line, Node Decl)>>(StringComparer.Ordinal);
            // key: class 的 declaration 节点,value: 它的成员列表(类内 function_definition)
            var membersByClassDecl = new Dictionary<Node, List<(string Kind, string Name, int Line, int EndLine)>>();

            using var cursor = new QueryCursor();
            cursor.Execute(ClassMembersQuery, root);
            foreach (var capture in cursor.Captures)
            {
                var node = capture.Node;
                var line = node.StartPosition.Row + 1;
                var text = node.Text ?? "";
                switch (capture.Name)
                {
                    case "cls":
                        // identifier 的 parent 是 class_definition
                        var classDecl = node.Parent;
                        if (classDecl is null) break;
                        if (!classesByName.TryGetValue(text, out var list))
                        {
                            list = new List<(int, Node)>();
                            classesByName[text] = list;
                        }
                        list.Add((line, classDecl));
                        if (!membersByClassDecl.ContainsKey(classDecl))
                        {
                            membersByClassDecl[classDecl] = new List<(string, string, int, int)>();
                        }
                        break;
                    case "fn":
                        // 找最近的祖先 class_definition
                        var parentClass = FindEnclosingClassDefinition(node);
                        if (parentClass is not null)
                        {
                            if (!membersByClassDecl.TryGetValue(parentClass, out var ml))
                            {
                                ml = new List<(string, string, int, int)>();
                                membersByClassDecl[parentClass] = ml;
                            }
                            var memberDecl = node.Parent;
                            var endLine = memberDecl?.EndPosition.Row + 1 ?? line;
                            ml.Add((SymbolKinds.Method, text, line, endLine));
                        }
                        break;
                }
            }

            if (!classesByName.TryGetValue(name, out var matchingLines) || matchingLines.Count == 0)
            {
                return null;
            }

            // 取第一个匹配的 class(跟 CSharpSymbolExtractor 行为一致 —— 多 class 同名留给 v2)
            var first = matchingLines[0];
            var children = membersByClassDecl.TryGetValue(first.Decl, out var members)
                ? members.OrderBy(m => m.Line)
                    .Select(m => new Symbol(
                        Kind: m.Kind,
                        Language: LanguageKind.Python,
                        Name: m.Name,
                        File: relativePath,
                        LineStart: m.Line,
                        LineEnd: m.EndLine,
                        Signature: m.Name,
                        Children: Array.Empty<Symbol>()))
                    .ToList()
                : new List<Symbol>();

            return new Symbol(
                Kind: SymbolKinds.Class,
                Language: LanguageKind.Python,
                Name: name,
                File: relativePath,
                LineStart: first.Line,
                LineEnd: first.Decl.EndPosition.Row + 1,
                Signature: name,
                Children: children);
        }

        // ===================================================================
        // function action:拉指定 function/method 的整段 body
        //   多 function 同名 → 全列(用 --- L{start}-{end} --- 分隔)
        //   找不到 → 返回 null
        //   返回的字符串已经包含 --- L{start}-{end} --- 头 + body 文本
        //
        // 注意:Python 的 method 跟 function 都是 function_definition 节点,
        //   kind 参数对 Python 无意义,统一查 function_definition
        // ===================================================================
        public string? GetSymbolBody(Tree tree, string symbolName, string kind)
        {
            var root = tree.RootNode;

            var matches = new List<(int StartLine, int EndLine, string Body)>();
            using var cursor = new QueryCursor();
            cursor.Execute(FunctionBodyQuery, root);
            foreach (var capture in cursor.Captures)
            {
                if (capture.Name != "fn") continue;
                if (!string.Equals(capture.Node.Text, symbolName, StringComparison.Ordinal)) continue;
                // capture.Node 是 identifier(函数名),父节点才是 function_definition
                var funcDecl = capture.Node.Parent;
                if (funcDecl is null) continue;
                matches.Add((
                    StartLine: funcDecl.StartPosition.Row + 1,
                    EndLine: funcDecl.EndPosition.Row + 1,
                    Body: funcDecl.Text ?? ""
                ));
            }

            if (matches.Count == 0)
            {
                return null;
            }

            var sb = new StringBuilder();
            foreach (var m in matches)
            {
                sb.AppendLine($"--- L{m.StartLine}-{m.EndLine} ---");
                sb.AppendLine(m.Body);
            }
            return sb.ToString();
        }

        // ===================================================================
        // references action:找指定 identifier 在文件内的所有出现位置
        //   跟 CSharpSymbolExtractor 完全一致 —— Python 只有 identifier 一种节点
        //   返回 (line, context ±30 chars) 列表
        //   同一行多个同名 identifier 只返回一次
        //   软上限 200 行(防 LLM context 撑爆)
        // ===================================================================
        public IReadOnlyList<(int Line, string Context)> FindReferences(Tree tree, string symbolName, int maxResults = 200)
        {
            var root = tree.RootNode;
            var source = tree.Source ?? "";

            var seenLines = new HashSet<int>();
            var result = new List<(int Line, string Context)>();

            using var cursor = new QueryCursor();
            cursor.Execute(IdentifierReferencesQuery, root);
            foreach (var capture in cursor.Captures)
            {
                if (capture.Name != "id") continue;
                if (!string.Equals(capture.Node.Text, symbolName, StringComparison.Ordinal)) continue;
                var line = capture.Node.StartPosition.Row + 1;
                if (!seenLines.Add(line)) continue;  // 同一行去重
                var ctx = ExtractContext(source, capture.Node.StartIndex, capture.Node.EndIndex, 30);
                result.Add((line, ctx));
                if (result.Count >= maxResults)
                {
                    break;
                }
            }

            return result;
        }

        // ===================================================================
        // 辅助方法
        // ===================================================================

        /// <summary>
        /// capture name → Symbol.Kind 字符串映射(outline query 用)。
        /// Python 只有 cls / fn 两种 capture。
        /// fn 在 outline 里要根据是否在 class 内决定是 "method" 还是 "function" —— 由调用方判断,这里只返回基础 kind。
        /// 不识别的 capture 返回 null(调用方跳过)。
        /// </summary>
        private static string? CaptureNameToKind(string captureName) => captureName switch
        {
            "cls" => SymbolKinds.Class,
            "fn" => SymbolKinds.Function,  // 顶层 function;类内的会被调用方改成 "method"
            _ => null,
        };

        /// <summary>
        /// 找最近的祖先 class_definition 节点。
        /// Python 没有其他容器类型(没 interface/struct/record/enum),只查 class_definition 一种。
        /// </summary>
        private static Node? FindEnclosingClassDefinition(Node node)
        {
            for (var cur = node.Parent; cur is not null; cur = cur.Parent)
            {
                if (cur.Type == "class_definition") return cur;
            }
            return null;
        }

        /// <summary>
        /// 抽 ±window 字符上下文(跨行截断到本行)。
        /// 跟 CSharpSymbolExtractor.ExtractContext 完全一致 —— 语言无关的纯字符串操作。
        /// </summary>
        private static string ExtractContext(string source, int startIndex, int endIndex, int window)
        {
            if (string.IsNullOrEmpty(source)) return "";
            var lineStart = source.LastIndexOf('\n', Math.Max(0, startIndex - 1));
            if (lineStart < 0) lineStart = 0;
            else lineStart += 1;  // 跳过 \n 本身
            var nextLineEnd = source.IndexOf('\n', endIndex);
            var lineEnd = nextLineEnd < 0 ? source.Length : nextLineEnd;
            var from = Math.Max(lineStart, startIndex - window);
            var to = Math.Min(lineEnd, endIndex + window);
            var prefix = from > lineStart ? "..." : "";
            var suffix = to < lineEnd ? "..." : "";
            return prefix + source[from..to] + suffix;
        }
    }
}
