using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// TypeScript tree-sitter → Symbol 翻译器。Phase 5 新增。
    /// 一个 extractor 类同时服务 .ts(TypeScriptAstParser)和 .tsx(TsxAstParser)——
    ///   ctor 传入 parser + LanguageKind,Language 字段返回传入值。
    ///
    /// 设计来源(<see cref="CSharpSymbolExtractor"/>):
    ///   - capture name → kind 映射 —— TS 有 8 种 capture(cls/abscls/iface/typealias/enum/fn/genfn/method)
    ///   - class action 的成员展开(FindEnclosingClassDeclaration 沿 parent 链查 class_declaration)
    ///   - function action 的 function_declaration / method_definition body 提取
    ///   - references action 的 ±30 字符上下文(ExtractContext 跟 C# 完全一致)
    ///
    /// TS 跟 C#/JS 的关键差异:
    ///   - TS class.name 是 (type_identifier)(不是 identifier!),enum.name 是 (identifier)(例外!)
    ///   - TS body 是 (statement_block)(不是 C# 的 block)
    ///   - TS 有 interface / type alias / enum / abstract class —— 4 种 TS-only 容器
    ///   - TS 有 type_identifier 节点 —— references 必须同时查 identifier + type_identifier + property_identifier
    ///   - TS 和 TSX 共享 grammar,extractor 用 ctor 传入的 parser —— 不能用 static field 持有 parser
    ///
    /// 不持有 tree-sitter Node 引用(Symbol 是纯数据)。所有 Node 引用只在方法内部存在。
    /// </summary>
    internal sealed class TypeScriptSymbolExtractor : ISymbolExtractor
    {
        private readonly ILanguageParser _parser;
        private readonly LanguageKind _language;

        // instance-level query cache —— TS 和 TSX 各持一份
        //   (LanguageParserBase.QueryCache 是 static 跨实例共享,所以 query 实际不会重复创建)
        private Query? _outlineQuery;
        private Query? _classMembersQuery;
        private Query? _functionBodyQuery;
        private Query? _identifierRefsQuery;

        private Query OutlineQuery
            => _outlineQuery ??= _parser.GetOrCreateQuery(TypeScriptQueryCatalog.OutlineQuery);
        private Query ClassMembersQuery
            => _classMembersQuery ??= _parser.GetOrCreateQuery(TypeScriptQueryCatalog.ClassMembersQuery);
        private Query FunctionBodyQuery
            => _functionBodyQuery ??= _parser.GetOrCreateQuery(TypeScriptQueryCatalog.FunctionBodyQuery);
        private Query IdentifierReferencesQuery
            => _identifierRefsQuery ??= _parser.GetOrCreateQuery(TypeScriptQueryCatalog.IdentifierReferencesQuery);

        /// <summary>
        /// ctor:传入 parser 和 LanguageKind。注册时为 TS 和 TSX 各创建一个实例。
        /// </summary>
        public TypeScriptSymbolExtractor(ILanguageParser parser, LanguageKind language)
        {
            _parser = parser ?? throw new ArgumentNullException(nameof(parser));
            _language = language;
        }

        /// <inheritdoc />
        public LanguageKind Language => _language;

        // ===================================================================
        // outline:提取所有顶层符号 + 嵌套 Children
        //   顶层: class / abstract class / interface / type alias / enum + 散落 function
        //   Children: 类内的 method_definition —— kind="method"
        // ===================================================================
        public IReadOnlyList<Symbol> ExtractSymbols(Tree tree, string relativePath)
        {
            var root = tree.RootNode;

            // 容器节点(class/abstract class/interface/type_alias/enum)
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
                var kind = CaptureNameToKind(capture.Name);
                if (kind is null) continue;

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
                    // 顶层 method 不存在(TS method 必须在 class 内),忽略
                }
                else if (capture.Name == "fn" || capture.Name == "genfn")
                {
                    // function_declaration / generator_function_declaration 顶层
                    var decl = node.Parent ?? node;
                    var endLine = decl.EndPosition.Row + 1;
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
                    else
                    {
                        looseFunctions.Add((decl, SymbolKinds.Function, name, line, endLine));
                    }
                }
                else
                {
                    // 容器节点(class / abstract class / interface / type_alias / enum)
                    var decl = node.Parent ?? node;
                    var endLine = decl.EndPosition.Row + 1;
                    containers.Add((decl, kind, name, line, endLine));
                }
            }

            var result = new List<Symbol>(containers.Count + looseFunctions.Count);

            foreach (var c in containers.OrderBy(c => c.Line))
            {
                var children = membersByContainer.TryGetValue(c.Decl, out var ml)
                    ? ml.OrderBy(m => m.Line)
                        .Select(m => new Symbol(
                            Kind: m.Kind,
                            Language: _language,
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
                    Language: _language,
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
                    Language: _language,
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
        //   abstract class 走 fallback 路径(从 outline symbols 筛,不进专用路径)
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

        private Symbol? FindClassSymbol(Tree tree, string relativePath, string name)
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
                        Language: _language,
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
                Language: _language,
                Name: name,
                File: relativePath,
                LineStart: first.Line,
                LineEnd: first.Decl.EndPosition.Row + 1,
                Signature: name,
                Children: children);
        }

        // ===================================================================
        // function action:拉指定 function/method 的整段 body
        //   匹配 function_declaration + generator_function_declaration + method_definition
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
        //   TS 有三种 identifier 节点,references 必须同时查三种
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
                if (capture.Name != "id" && capture.Name != "tid" && capture.Name != "pid") continue;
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
        /// capture name → Symbol.Kind 字符串映射(outline query 用)。
        /// @cls / @abscls 都映射到 "class"(抽象类也是 class)。
        /// @fn / @genfn 都映射到 "function"(generator 也是 function)。
        /// @method 映射到 "method" —— 但 outline 里 method 实际进 class 的 Children,
        ///   不会作为顶层 symbol 出现(ExtractSymbols 里有专门分支处理 method)。
        /// 不识别的 capture 返回 null(调用方跳过)。
        /// </summary>
        private static string? CaptureNameToKind(string captureName) => captureName switch
        {
            "cls" => SymbolKinds.Class,
            "abscls" => SymbolKinds.Class,  // 抽象类也是 class
            "iface" => SymbolKinds.Interface,
            "typealias" => SymbolKinds.TypeAlias,
            "enum" => SymbolKinds.Enum,
            "fn" => SymbolKinds.Function,
            "genfn" => SymbolKinds.Function,
            "method" => SymbolKinds.Method,  // 必须有,否则被 kind=null 检查跳过
            _ => null,
        };

        /// <summary>
        /// 找最近的祖先 class_declaration 节点。
        /// 只查 class_declaration 和 abstract_class_declaration。
        /// </summary>
        private static Node? FindEnclosingClassDeclaration(Node node)
        {
            for (var cur = node.Parent; cur is not null; cur = cur.Parent)
            {
                if (cur.Type == "class_declaration" || cur.Type == "abstract_class_declaration") return cur;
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
