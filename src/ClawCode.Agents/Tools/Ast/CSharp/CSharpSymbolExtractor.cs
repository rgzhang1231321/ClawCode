using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// C# tree-sitter → Symbol 翻译器。Phase 2 从 ExploreTool 抽出来。
    ///
    /// 设计来源(原 ExploreTool.cs):
    ///   - capture name → kind 映射("cls"→"class" 等)—— 见 ExtractSymbols/FindClassSymbol
    ///   - class action 的成员展开(FindEnclosingClass 沿 parent 链查 class_declaration)
    ///   - function action 的 method_declaration body 提取
    ///   - references action 的 ±30 字符上下文(ExtractContext)
    ///
    /// 关键映射(CSharpQueryCatalog 现有 capture → Symbol.Kind):
    ///   @cls → "class"    @iface → "interface"   @rec → "record"
    ///   @str → "struct"   @enum  → "enum"         @method → "method"
    ///   @prop → "property"
    ///
    /// 不持有 tree-sitter Node 引用(Symbol 是纯数据)。所有 Node 引用只在方法内部存在。
    /// </summary>
    internal sealed class CSharpSymbolExtractor : ISymbolExtractor
    {
        /// <summary>C# 解析器单例(其 QueryCache 是 static 跨实例共享)。</summary>
        private static readonly CSharpAstParser Parser = new();

        // 4 个 query 的 lazy 缓存(跟原 CSharpParserSingleton 等价)
        //   非线程安全 ??= —— 最坏情况是 query 被编译两次(Language.CreateQuery 是幂等的,只是浪费几 ms)
        //   跟原 ExploreTool.CSharpParserSingleton 行为一致
        private static Query? _outlineQuery;
        private static Query? _classMembersQuery;
        private static Query? _functionBodyQuery;
        private static Query? _identifierRefsQuery;

        private static Query OutlineQuery
            => _outlineQuery ??= Parser.GetOrCreateQuery(CSharpQueryCatalog.OutlineQuery);
        private static Query ClassMembersQuery
            => _classMembersQuery ??= Parser.GetOrCreateQuery(CSharpQueryCatalog.ClassMembersQuery);
        private static Query FunctionBodyQuery
            => _functionBodyQuery ??= Parser.GetOrCreateQuery(CSharpQueryCatalog.FunctionBodyQuery);
        private static Query IdentifierReferencesQuery
            => _identifierRefsQuery ??= Parser.GetOrCreateQuery(CSharpQueryCatalog.IdentifierReferencesQuery);

        /// <inheritdoc />
        public LanguageKind Language => LanguageKind.CSharp;

        // ===================================================================
        // outline:提取所有顶层符号 + 嵌套 Children
        //   顶层: class / interface / record / struct / enum + 散落 method/property
        //   Children: 类内的 method / property
        // ===================================================================
        public IReadOnlyList<Symbol> ExtractSymbols(Tree tree, string relativePath)
        {
            var root = tree.RootNode;

            // 容器节点(class/interface/record/struct/enum 的 declaration 节点)
            //   capture.Node 是 identifier;真正的 declaration 是 capture.Node.Parent
            var containers = new List<(Node Decl, string Kind, string Name, int Line, int EndLine)>();
            // 散落的 method/property(不在任何容器里 —— C# 罕见,但顶层 method 在脚本场景可能有)
            var looseMembers = new List<(Node Decl, string Kind, string Name, int Line, int EndLine)>();
            // 容器内的 method/property,带 Container 引用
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

                if (capture.Name == "method" || capture.Name == "prop")
                {
                    // method/property 的 declaration 节点是 identifier 的 parent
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
                    else
                    {
                        looseMembers.Add((decl ?? node, kind, name, line, endLine));
                    }
                }
                else
                {
                    // 容器节点:identifier 的 parent 才是 declaration
                    var decl = node.Parent ?? node;
                    var endLine = decl.EndPosition.Row + 1;
                    containers.Add((decl, kind, name, line, endLine));
                }
            }

            var result = new List<Symbol>(containers.Count + looseMembers.Count);

            // 容器(按行号排序,确定性输出)
            foreach (var c in containers.OrderBy(c => c.Line))
            {
                var children = membersByContainer.TryGetValue(c.Decl, out var ml)
                    ? ml.OrderBy(m => m.Line)
                        .Select(m => new Symbol(
                            Kind: m.Kind,
                            Language: LanguageKind.CSharp,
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
                    Language: LanguageKind.CSharp,
                    Name: c.Name,
                    File: relativePath,
                    LineStart: c.Line,
                    LineEnd: c.EndLine,
                    Signature: c.Name,
                    Children: children));
            }

            // 散落的 method/property(顶层)
            foreach (var m in looseMembers.OrderBy(m => m.Line))
            {
                result.Add(new Symbol(
                    Kind: m.Kind,
                    Language: LanguageKind.CSharp,
                    Name: m.Name,
                    File: relativePath,
                    LineStart: m.Line,
                    LineEnd: m.EndLine,
                    Signature: m.Name,
                    Children: Array.Empty<Symbol>()));
            }

            return result;
        }

        // ===================================================================
        // class action:找指定名称的 class,带 Children(成员)
        //   多 class 同名 → 返回第一个(按 Symbol? 签名)
        //   找不到 → 返回 null
        // ===================================================================
        public Symbol? FindSymbol(Tree tree, string relativePath, string name, string kind)
        {
            // "class" 走专用路径(ClassMembersQuery + FindEnclosingClass,跟原 ExploreTool 一致)
            if (kind == SymbolKinds.Class)
            {
                return FindClassSymbol(tree, relativePath, name);
            }

            // 其他 kind(interface/record/struct/enum)从 outline symbols 里筛
            var symbols = ExtractSymbols(tree, relativePath);
            return symbols.FirstOrDefault(
                s => string.Equals(s.Kind, kind, StringComparison.Ordinal)
                     && string.Equals(s.Name, name, StringComparison.Ordinal));
        }

        private static Symbol? FindClassSymbol(Tree tree, string relativePath, string name)
        {
            var root = tree.RootNode;

            // 收集所有 class_declaration(class capture 的 parent 节点)
            //   key: declaration 节点,value: (line, name)
            var classesByName = new Dictionary<string, List<(int Line, Node Decl)>>(StringComparer.Ordinal);
            // key: class 的 declaration 节点,value: 它的成员列表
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
                        // identifier 的 parent 是 class_declaration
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
                    case "prop":
                    case "field":
                        // 找最近的祖先 class_declaration(只认 class,不认 interface/struct —— 跟原 ExploreTool 一致)
                        var parentClass = FindEnclosingClass(node);
                        if (parentClass is not null)
                        {
                            if (!membersByClassDecl.TryGetValue(parentClass, out var ml))
                            {
                                ml = new List<(string, string, int, int)>();
                                membersByClassDecl[parentClass] = ml;
                            }
                            var memberKind = capture.Name switch
                            {
                                "method" => SymbolKinds.Method,
                                "prop" => SymbolKinds.Property,
                                "field" => SymbolKinds.Field,
                                _ => "?"
                            };
                            var memberDecl = node.Parent;
                            var endLine = memberDecl?.EndPosition.Row + 1 ?? line;
                            ml.Add((memberKind, text, line, endLine));
                        }
                        break;
                }
            }

            if (!classesByName.TryGetValue(name, out var matchingLines) || matchingLines.Count == 0)
            {
                return null;
            }

            // 取第一个匹配的 class(Symbol? 签名要求单返回;多 class 同名场景留给 v2)
            var first = matchingLines[0];
            var children = membersByClassDecl.TryGetValue(first.Decl, out var members)
                ? members.OrderBy(m => m.Line)
                    .Select(m => new Symbol(
                        Kind: m.Kind,
                        Language: LanguageKind.CSharp,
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
                Language: LanguageKind.CSharp,
                Name: name,
                File: relativePath,
                LineStart: first.Line,
                LineEnd: first.Decl.EndPosition.Row + 1,
                Signature: name,
                Children: children);
        }

        // ===================================================================
        // function action:拉指定方法的整段 method_declaration body
        //   多方法同名 → 全列(用 --- L{start}-{end} --- 分隔)
        //   找不到 → 返回 null
        //   返回的字符串已经包含 --- L{start}-{end} --- 头 + body 文本
        // ===================================================================
        public string? GetSymbolBody(Tree tree, string symbolName, string kind)
        {
            // kind 暂时不分(method/function 都映射到 method_declaration)—— C# 没有顶层 function 概念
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
        /// 不识别的 capture 返回 null(调用方跳过)。
        /// </summary>
        private static string? CaptureNameToKind(string captureName) => captureName switch
        {
            "cls" => SymbolKinds.Class,
            "iface" => SymbolKinds.Interface,
            "rec" => SymbolKinds.Record,
            "str" => SymbolKinds.Struct,
            "enum" => SymbolKinds.Enum,
            "method" => SymbolKinds.Method,
            "prop" => SymbolKinds.Property,
            _ => null,
        };

        /// <summary>
        /// 找最近的祖先容器节点(class/interface/record/struct/enum declaration)。
        /// outline 用 —— 任何容器内的 method/property 都挂到这个容器上。
        /// </summary>
        private static Node? FindEnclosingContainer(Node node)
        {
            for (var cur = node.Parent; cur is not null; cur = cur.Parent)
            {
                var t = cur.Type;
                if (t == "class_declaration"
                    || t == "interface_declaration"
                    || t == "record_declaration"
                    || t == "struct_declaration"
                    || t == "enum_declaration")
                {
                    return cur;
                }
            }
            return null;
        }

        /// <summary>
        /// 找最近的祖先 class_declaration 节点(只认 class,不认 interface/struct)。
        /// class action 用 —— 跟原 ExploreTool.FindEnclosingClass 行为一致。
        /// </summary>
        private static Node? FindEnclosingClass(Node node)
        {
            for (var cur = node.Parent; cur is not null; cur = cur.Parent)
            {
                if (cur.Type == "class_declaration") return cur;
            }
            return null;
        }

        /// <summary>
        /// 抽 ±window 字符上下文(跨行截断到本行)。
        /// 直接复制自原 ExploreTool.ExtractContext —— 行为已稳定,不改。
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
