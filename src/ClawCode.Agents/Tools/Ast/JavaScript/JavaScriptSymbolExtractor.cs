using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// JavaScript tree-sitter → Symbol 翻译器。Phase 5.1 新增。
    ///
    /// 设计来源(<see cref="CSharpSymbolExtractor"/>):
    ///   - capture name → kind 映射 —— JS 有 @cls / @fn / @genfn / @method 四种 capture
    ///   - class action 的成员展开(FindEnclosingClassDeclaration 沿 parent 链查 class_declaration)
    ///   - function action 的 function_declaration / method_definition body 提取
    ///   - references action 的 ±30 字符上下文(ExtractContext 跟 C# 完全一致 —— 语言无关)
    ///
    /// JS 跟 C# 的关键差异:
    ///   - JS class.name 是 (identifier),method.name 是 (property_identifier)(两种 capture)
    ///   - JS body 是 (statement_block),不是 C# 的 (block) —— extractor 不直接查 body,只用 Node.Text
    ///   - JS 有 generator function(`function* foo()`)—— 单独节点 generator_function_declaration,kind 统一为 "function"
    ///   - JS 没 interface/struct/record/enum —— 只有 class
    ///   - JS method 名是 property_identifier —— references 必须同时查 (identifier) 和 (property_identifier) 才不漏
    ///
    /// 不持有 tree-sitter Node 引用(Symbol 是纯数据)。所有 Node 引用只在方法内部存在。
    /// </summary>
    internal sealed class JavaScriptSymbolExtractor : ISymbolExtractor
    {
        /// <summary>JavaScript 解析器单例(其 QueryCache 是 static 跨实例共享)。</summary>
        private static readonly JavaScriptAstParser Parser = new();

        private static Query? _outlineQuery;
        private static Query? _classMembersQuery;
        private static Query? _functionBodyQuery;
        private static Query? _identifierRefsQuery;

        private static Query OutlineQuery
            => _outlineQuery ??= Parser.GetOrCreateQuery(JavaScriptQueryCatalog.OutlineQuery);
        private static Query ClassMembersQuery
            => _classMembersQuery ??= Parser.GetOrCreateQuery(JavaScriptQueryCatalog.ClassMembersQuery);
        private static Query FunctionBodyQuery
            => _functionBodyQuery ??= Parser.GetOrCreateQuery(JavaScriptQueryCatalog.FunctionBodyQuery);
        private static Query IdentifierReferencesQuery
            => _identifierRefsQuery ??= Parser.GetOrCreateQuery(JavaScriptQueryCatalog.IdentifierReferencesQuery);

        /// <inheritdoc />
        public LanguageKind Language => LanguageKind.JavaScript;

        // ===================================================================
        // outline:提取所有顶层符号 + 嵌套 Children
        //   顶层: class + 散落 function(含 generator)
        //   Children: 类内的 method_definition —— kind="method"
        // ===================================================================
        public IReadOnlyList<Symbol> ExtractSymbols(Tree tree, string relativePath)
        {
            var root = tree.RootNode;

            // 容器节点(class_declaration)
            var containers = new List<(Node Decl, string Kind, string Name, int Line, int EndLine)>();
            // 散落的 function / generator function(顶层)
            var looseFunctions = new List<(Node Decl, string Kind, string Name, int Line, int EndLine)>();
            // 类内的 method_definition
            var membersByContainer = new Dictionary<Node, List<(string Kind, string Name, int Line, int EndLine)>>();

            using var cursor = new QueryCursor();
            cursor.Execute(OutlineQuery, root);
            foreach (var capture in cursor.Captures)
            {
                var node = capture.Node;
                var name = node.Text ?? "";
                var line = node.StartPosition.Row + 1;

                if (capture.Name == "method")
                {
                    // method_definition 在 class_body 内,declaration 节点是 identifier 的 parent
                    var decl = node.Parent;
                    var endLine = decl?.EndPosition.Row + 1 ?? line;
                    var container = FindEnclosingClassDeclaration(node);
                    if (container is not null)
                    {
                        if (!membersByContainer.TryGetValue(container, out var list))
                        {
                            list = new List<(string, string, int, int)>();
                            membersByContainer[container] = list;
                        }
                        list.Add((SymbolKinds.Method, name, line, endLine));
                    }
                    // 顶层 method 不存在(JS method 必须在 class 内),忽略
                }
                else if (capture.Name == "cls")
                {
                    var decl = node.Parent ?? node;
                    var endLine = decl.EndPosition.Row + 1;
                    containers.Add((decl, SymbolKinds.Class, name, line, endLine));
                }
                else if (capture.Name == "fn" || capture.Name == "genfn")
                {
                    // function_declaration / generator_function_declaration 顶层
                    var decl = node.Parent ?? node;
                    var endLine = decl.EndPosition.Row + 1;
                    // 类内的 function_expression 也会被匹配 —— 用 FindEnclosingClassDeclaration 判断
                    var container = FindEnclosingClassDeclaration(node);
                    if (container is not null)
                    {
                        // 罕见:class 内的 function_declaration(实际很少这么写,但语法允许)
                        if (!membersByContainer.TryGetValue(container, out var list))
                        {
                            list = new List<(string, string, int, int)>();
                            membersByContainer[container] = list;
                        }
                        list.Add((SymbolKinds.Method, name, line, endLine));
                    }
                    else
                    {
                        looseFunctions.Add((decl, SymbolKinds.Function, name, line, endLine));
                    }
                }
            }

            var result = new List<Symbol>(containers.Count + looseFunctions.Count);

            foreach (var c in containers.OrderBy(c => c.Line))
            {
                var children = membersByContainer.TryGetValue(c.Decl, out var ml)
                    ? ml.OrderBy(m => m.Line)
                        .Select(m => new Symbol(
                            Kind: m.Kind,
                            Language: LanguageKind.JavaScript,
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
                    Language: LanguageKind.JavaScript,
                    Name: c.Name,
                    File: relativePath,
                    LineStart: c.Line,
                    LineEnd: c.EndLine,
                    Signature: c.Name,
                    Children: children));
            }

            foreach (var f in looseFunctions.OrderBy(f => f.Line))
            {
                result.Add(new Symbol(
                    Kind: f.Kind,
                    Language: LanguageKind.JavaScript,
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
            if (kind != SymbolKinds.Class)
            {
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

            var classesByName = new Dictionary<string, List<(int Line, Node Decl)>>(StringComparer.Ordinal);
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
                    case "method":
                        var parentClass = FindEnclosingClassDeclaration(node);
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

            var first = matchingLines[0];
            var children = membersByClassDecl.TryGetValue(first.Decl, out var members)
                ? members.OrderBy(m => m.Line)
                    .Select(m => new Symbol(
                        Kind: m.Kind,
                        Language: LanguageKind.JavaScript,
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
                Language: LanguageKind.JavaScript,
                Name: name,
                File: relativePath,
                LineStart: first.Line,
                LineEnd: first.Decl.EndPosition.Row + 1,
                Signature: name,
                Children: children);
        }

        // ===================================================================
        // function action:拉指定 function/method 的整段 body
        //   匹配 function_declaration(@fn) + method_definition(@method) 两种节点
        //   多 function 同名 → 全列(用 --- L{start}-{end} --- 分隔)
        //   找不到 → 返回 null
        // ===================================================================
        public string? GetSymbolBody(Tree tree, string symbolName, string kind)
        {
            var root = tree.RootNode;

            var matches = new List<(int StartLine, int EndLine, string Body)>();
            using var cursor = new QueryCursor();
            cursor.Execute(FunctionBodyQuery, root);
            foreach (var capture in cursor.Captures)
            {
                if (capture.Name != "fn" && capture.Name != "genfn" && capture.Name != "method") continue;
                if (!string.Equals(capture.Node.Text, symbolName, StringComparison.Ordinal)) continue;
                // capture.Node 是 identifier / property_identifier,父节点是 function_declaration / generator_function_declaration / method_definition
                var decl = capture.Node.Parent;
                if (decl is null) continue;
                matches.Add((
                    StartLine: decl.StartPosition.Row + 1,
                    EndLine: decl.EndPosition.Row + 1,
                    Body: decl.Text ?? ""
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
        //   跟 CSharpSymbolExtractor 类似,但 JS 多查 property_identifier(method 名字)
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
                if (capture.Name != "id" && capture.Name != "pid") continue;
                if (!string.Equals(capture.Node.Text, symbolName, StringComparison.Ordinal)) continue;
                var line = capture.Node.StartPosition.Row + 1;
                if (!seenLines.Add(line)) continue;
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
        /// 找最近的祖先 class_declaration 节点。
        /// JS 没有其他容器类型(没 interface/struct/record/enum),只查 class_declaration。
        /// </summary>
        private static Node? FindEnclosingClassDeclaration(Node node)
        {
            for (var cur = node.Parent; cur is not null; cur = cur.Parent)
            {
                if (cur.Type == "class_declaration") return cur;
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
            else lineStart += 1;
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
