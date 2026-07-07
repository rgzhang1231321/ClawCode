using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// Java tree-sitter → Symbol 翻译器。Phase 7 新增。
    ///
    /// 设计来源(<see cref="CSharpSymbolExtractor"/>):
    ///   - capture name → kind 映射 —— Java 有 7 种 capture(cls/iface/rec/enum/anno/method/enumConst)
    ///   - class action 的成员展开(FindEnclosingContainer 沿 parent 链查 5 种容器节点)
    ///   - function action 的 method_declaration body 提取
    ///   - references action 的 ±30 字符上下文(ExtractContext 跟 C# 完全一致)
    ///
    /// Java 跟 C# 的关键差异:
    ///   - Java 多 record / annotation_type(C# 用 record,没 annotation_type)
    ///   - Java 的 enum 有 enum_constant(常量)—— 作为 enum 的 Children(kind="enumconst")
    ///   - Java 的 method_declaration.name 走 _method_declarator 链 —— S-expression `name:` 仍能匹配(字段传播)
    ///   - Java 的注解在 modifiers wrapper 里 —— Phase 7 不暴露注解
    ///
    /// 不持有 tree-sitter Node 引用(Symbol 是纯数据)。所有 Node 引用只在方法内部存在。
    /// </summary>
    internal sealed class JavaSymbolExtractor : ISymbolExtractor
    {
        private static readonly JavaAstParser Parser = new();

        private static Query? _outlineQuery;
        private static Query? _classMembersQuery;
        private static Query? _functionBodyQuery;
        private static Query? _identifierRefsQuery;

        private static Query OutlineQuery
            => _outlineQuery ??= Parser.GetOrCreateQuery(JavaQueryCatalog.OutlineQuery);
        private static Query ClassMembersQuery
            => _classMembersQuery ??= Parser.GetOrCreateQuery(JavaQueryCatalog.ClassMembersQuery);
        private static Query FunctionBodyQuery
            => _functionBodyQuery ??= Parser.GetOrCreateQuery(JavaQueryCatalog.FunctionBodyQuery);
        private static Query IdentifierReferencesQuery
            => _identifierRefsQuery ??= Parser.GetOrCreateQuery(JavaQueryCatalog.IdentifierReferencesQuery);

        /// <inheritdoc />
        public LanguageKind Language => LanguageKind.Java;

        // ===================================================================
        // outline:提取所有顶层符号 + 嵌套 Children
        //   顶层: class / interface / record / enum / annotation_type
        //   Children: 类内的 method + enum 的 enum_constant
        // ===================================================================
        public IReadOnlyList<Symbol> ExtractSymbols(Tree tree, string relativePath)
        {
            var root = tree.RootNode;

            // 容器节点(class/interface/record/enum/annotation_type 的 declaration 节点)
            var containers = new List<(Node Decl, string Kind, string Name, int Line, int EndLine)>();
            // 类内的 method / enum_constant,带 Container 引用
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

                if (capture.Name == "method" || capture.Name == "enumConst")
                {
                    // method / enum_constant 的 declaration 节点是 identifier 的 parent
                    var decl = node.Parent;
                    var endLine = decl?.EndPosition.Row + 1 ?? line;
                    var container = FindEnclosingContainer(node);
                    if (container is not null)
                    {
                        if (!membersByContainer.TryGetValue(container, out var list))
                        {
                            list = new List<(string, string, int, int)>();
                            membersByContainer[container] = list;
                        }
                        list.Add((kind, name, line, endLine));
                    }
                    // 顶层 method 不存在(Java 所有 method 必须在容器内)—— 忽略
                }
                else
                {
                    // 容器节点:identifier 的 parent 才是 declaration
                    var decl = node.Parent ?? node;
                    var endLine = decl.EndPosition.Row + 1;
                    containers.Add((decl, kind, name, line, endLine));
                }
            }

            var result = new List<Symbol>(containers.Count);

            foreach (var c in containers.OrderBy(c => c.Line))
            {
                var children = membersByContainer.TryGetValue(c.Decl, out var ml)
                    ? ml.OrderBy(m => m.Line)
                        .Select(m => new Symbol(
                            Kind: m.Kind,
                            Language: LanguageKind.Java,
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
                    Language: LanguageKind.Java,
                    Name: c.Name,
                    File: relativePath,
                    LineStart: c.Line,
                    LineEnd: c.EndLine,
                    Signature: c.Name,
                    Children: children));
            }

            return result;
        }

        // ===================================================================
        // class action:找指定名称的 class,带 Children(成员)
        //   多 class 同名 → 返回第一个(跟 CSharpSymbolExtractor 行为一致)
        //   找不到 → 返回 null
        //
        //   注:除 class 外,interface/record/enum/annotation_type 走 fallback 路径(从 outline 筛)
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
                    case "enumConst":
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
                            var memberKind = capture.Name == "method" ? SymbolKinds.Method : SymbolKinds.EnumConstant;
                            ml.Add((memberKind, text, line, endLine));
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
                        Language: LanguageKind.Java,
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
                Language: LanguageKind.Java,
                Name: name,
                File: relativePath,
                LineStart: first.Line,
                LineEnd: first.Decl.EndPosition.Row + 1,
                Signature: name,
                Children: children);
        }

        // ===================================================================
        // function action:拉指定 method 的整段 body
        //   多 method 同名 → 全列(用 --- L{start}-{end} --- 分隔)
        //   找不到 → 返回 null
        //   返回的字符串已经包含 --- L{start}-{end} --- 头 + body 文本
        //
        // 注意:Phase 7 不查 constructor_declaration —— 它的 body 是 constructor_body 不是 block,
        //   用户传 constructor 名字(<ClassName>)会找不到,Phase 7+ 再加。
        // ===================================================================
        public string? GetSymbolBody(Tree tree, string symbolName, string kind)
        {
            var root = tree.RootNode;

            var matches = new List<(int StartLine, int EndLine, string Body)>();
            using var cursor = new QueryCursor();
            cursor.Execute(FunctionBodyQuery, root);
            foreach (var capture in cursor.Captures)
            {
                if (capture.Name != "method") continue;
                if (!string.Equals(capture.Node.Text, symbolName, StringComparison.Ordinal)) continue;
                // capture.Node 是 identifier(方法名),父节点才是 method_declaration
                var methodDecl = capture.Node.Parent;
                if (methodDecl is null) continue;
                matches.Add((
                    StartLine: methodDecl.StartPosition.Row + 1,
                    EndLine: methodDecl.EndPosition.Row + 1,
                    Body: methodDecl.Text ?? ""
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
        //   跟 CSharpSymbolExtractor 完全一致 —— Java 只有 identifier 一种节点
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
        /// Java 有 7 种 capture:cls/iface/rec/enum/anno/method/enumConst。
        /// 不识别的 capture 返回 null(调用方跳过)。
        /// </summary>
        private static string? CaptureNameToKind(string captureName) => captureName switch
        {
            "cls" => SymbolKinds.Class,
            "iface" => SymbolKinds.Interface,
            "rec" => SymbolKinds.Record,
            "enum" => SymbolKinds.Enum,
            "anno" => "annotation",  // 注解类型 —— 没在 SymbolKinds 里定义,Java 特有
            "method" => SymbolKinds.Method,
            "enumConst" => SymbolKinds.EnumConstant,
            _ => null,
        };

        /// <summary>
        /// 找最近的祖先容器节点(class/interface/record/enum/annotation_type declaration)。
        /// outline 用 —— 任何容器内的 method/enumConstant 都挂到这个容器上。
        /// </summary>
        private static Node? FindEnclosingContainer(Node node)
        {
            for (var cur = node.Parent; cur is not null; cur = cur.Parent)
            {
                var t = cur.Type;
                if (t == "class_declaration"
                    || t == "interface_declaration"
                    || t == "record_declaration"
                    || t == "enum_declaration"
                    || t == "annotation_type_declaration")
                {
                    return cur;
                }
            }
            return null;
        }

        /// <summary>
        /// 找最近的祖先 class_declaration 节点(只认 class,不认 interface/record/enum/annotation)。
        /// class action 用 —— 跟 CSharpSymbolExtractor.FindEnclosingClass 行为一致。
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
