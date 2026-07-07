using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// Go tree-sitter → Symbol 翻译器。Phase 6 新增。Phase 4-7 中最难的一个。
    ///
    /// 设计来源(<see cref="CSharpSymbolExtractor"/>):
    ///   - capture name → kind 映射 —— Go 有 4 种 capture(fn/method/type/typealias)
    ///   - function action 的 function_declaration / method_declaration body 提取
    ///   - references action 的 ±30 字符上下文(ExtractContext 跟 C# 完全一致)
    ///
    /// Go 跟其他语言的关键差异(为什么最难):
    ///   - Go 没 class —— struct + 它的 method 是分开的(method 在 package scope,不在 struct 内)
    ///   - Go 的 method_declaration.name 是 field_identifier(不是 identifier)
    ///   - Go 的 method 有 receiver(`func (r *Type) Method()`),要按 receiver type 分组到对应 struct 的 Children
    ///   - Go outline 必须 2-pass:先扫 type_spec 收集类型,再扫 method_declaration 按 receiver 分组
    ///   - Go 的 type_kind 看 type_spec.type 字段(struct_type/interface_type/其他)
    ///
    /// 不持有 tree-sitter Node 引用(Symbol 是纯数据)。所有 Node 引用只在方法内部存在。
    /// </summary>
    internal sealed class GoSymbolExtractor : ISymbolExtractor
    {
        private static readonly GoAstParser Parser = new();

        private static Query? _outlineQuery;
        private static Query? _classMembersQuery;
        private static Query? _functionBodyQuery;
        private static Query? _identifierRefsQuery;

        private static Query OutlineQuery
            => _outlineQuery ??= Parser.GetOrCreateQuery(GoQueryCatalog.OutlineQuery);
        private static Query ClassMembersQuery
            => _classMembersQuery ??= Parser.GetOrCreateQuery(GoQueryCatalog.ClassMembersQuery);
        private static Query FunctionBodyQuery
            => _functionBodyQuery ??= Parser.GetOrCreateQuery(GoQueryCatalog.FunctionBodyQuery);
        private static Query IdentifierReferencesQuery
            => _identifierRefsQuery ??= Parser.GetOrCreateQuery(GoQueryCatalog.IdentifierReferencesQuery);

        /// <inheritdoc />
        public LanguageKind Language => LanguageKind.Go;

        // ===================================================================
        // outline:2-pass 提取
        //   Pass 1: 扫所有 capture,收集 type_spec(容器)+ 散落 function + 所有 method(带 receiver type)
        //   Pass 2: 把 method 按 receiver type name 分组到对应 type 的 Children
        // ===================================================================
        public IReadOnlyList<Symbol> ExtractSymbols(Tree tree, string relativePath)
        {
            var root = tree.RootNode;

            // type name → type_spec 节点(用于分组 method)
            var typeByName = new Dictionary<string, Node>(StringComparer.Ordinal);
            // 容器列表
            var containers = new List<(Node Decl, string Kind, string Name, int Line, int EndLine)>();
            // 散落 function(无 receiver,顶层)
            var looseFunctions = new List<(Node Decl, string Name, int Line, int EndLine)>();
            // method 列表(带 receiver type name,用于分组)
            var methodsWithReceiver = new List<(string ReceiverType, string Name, int Line, int EndLine)>();

            using var cursor = new QueryCursor();
            cursor.Execute(OutlineQuery, root);
            foreach (var capture in cursor.Captures)
            {
                var node = capture.Node;
                var name = node.Text ?? "";
                var line = node.StartPosition.Row + 1;

                if (capture.Name == "type" || capture.Name == "typealias")
                {
                    // type_spec 或 type_alias 的 declaration 节点是 identifier 的 parent
                    var typeSpec = node.Parent;
                    if (typeSpec is null) continue;
                    var endLine = typeSpec.EndPosition.Row + 1;
                    var kind = DetermineTypeKind(typeSpec, capture.Name);
                    containers.Add((typeSpec, kind, name, line, endLine));
                    typeByName[name] = typeSpec;
                }
                else if (capture.Name == "fn")
                {
                    // 顶层 function
                    var decl = node.Parent ?? node;
                    var endLine = decl.EndPosition.Row + 1;
                    looseFunctions.Add((decl, name, line, endLine));
                }
                else if (capture.Name == "method")
                {
                    // method_declaration —— 沿 receiver 找 type
                    var methodDecl = node.Parent;
                    if (methodDecl is null) continue;
                    var endLine = methodDecl.EndPosition.Row + 1;
                    var receiver = methodDecl.GetChildForField("receiver");
                    var receiverType = ExtractReceiverTypeName(receiver);
                    if (receiverType is not null)
                    {
                        methodsWithReceiver.Add((receiverType, name, line, endLine));
                    }
                    // 没 receiver type 的 method —— Go 不允许,忽略
                }
            }

            // Pass 2: 把 method 按 receiver type name 分组到对应 type 的 Children
            var membersByTypeName = new Dictionary<string, List<(string Name, int Line, int EndLine)>>(StringComparer.Ordinal);
            foreach (var m in methodsWithReceiver)
            {
                if (!membersByTypeName.TryGetValue(m.ReceiverType, out var list))
                {
                    list = new List<(string, int, int)>();
                    membersByTypeName[m.ReceiverType] = list;
                }
                list.Add((m.Name, m.Line, m.EndLine));
            }

            var result = new List<Symbol>(containers.Count + looseFunctions.Count);

            // 容器(按行号排序)
            foreach (var c in containers.OrderBy(c => c.Line))
            {
                var children = membersByTypeName.TryGetValue(c.Name, out var ml)
                    ? ml.OrderBy(m => m.Line)
                        .Select(m => new Symbol(
                            Kind: SymbolKinds.Method,
                            Language: LanguageKind.Go,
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
                    Language: LanguageKind.Go,
                    Name: c.Name,
                    File: relativePath,
                    LineStart: c.Line,
                    LineEnd: c.EndLine,
                    Signature: c.Name,
                    Children: children));
            }

            // 散落 function(顶层)
            foreach (var f in looseFunctions.OrderBy(f => f.Line))
            {
                result.Add(new Symbol(
                    Kind: SymbolKinds.Function,
                    Language: LanguageKind.Go,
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
        // class action:找指定 struct/interface/alias,带 method Children
        //   多 type 同名 → 返回第一个(跟其他 extractor 行为一致)
        //   找不到 → 返回 null
        //
        //   注:Go 的"class"概念泛化 —— struct/interface/type_alias 都可作 kind 查找
        // ===================================================================
        public Symbol? FindSymbol(Tree tree, string relativePath, string name, string kind)
        {
            var symbols = ExtractSymbols(tree, relativePath);
            return symbols.FirstOrDefault(
                s => string.Equals(s.Kind, kind, StringComparison.Ordinal)
                     && string.Equals(s.Name, name, StringComparison.Ordinal));
        }

        // ===================================================================
        // function action:拉指定 function/method 的整段 body
        //   匹配 function_declaration(@fn) + method_declaration(@method)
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
                if (capture.Name != "fn" && capture.Name != "method") continue;
                if (!string.Equals(capture.Node.Text, symbolName, StringComparison.Ordinal)) continue;
                // capture.Node 是 identifier / field_identifier,父节点是 function_declaration / method_declaration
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
        //   Go 有 3 种 identifier 节点,references 同时查三种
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
                if (capture.Name != "id" && capture.Name != "tid" && capture.Name != "fid") continue;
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
        /// 根据 type_spec.type 字段决定 Symbol.Kind:
        ///   - struct_type → "struct"
        ///   - interface_type → "interface"
        ///   - 其他 → "typealias"
        /// type_alias 节点(capture.Name == "typealias")直接返回 "typealias"。
        /// </summary>
        private static string DetermineTypeKind(Node typeSpec, string captureName)
        {
            if (captureName == "typealias") return SymbolKinds.TypeAlias;

            var typeField = typeSpec.GetChildForField("type");
            return typeField?.Type switch
            {
                "struct_type" => SymbolKinds.Struct,
                "interface_type" => SymbolKinds.Interface,
                _ => SymbolKinds.TypeAlias,  // 其他类型(func type / named type / 等)归为 alias
            };
        }

        /// <summary>
        /// 从 method_declaration 的 receiver 字段提取 type name。
        /// receiver 是 parameter_list,里面第一个 parameter_declaration 的 type 字段是 type_identifier 或 pointer_type。
        ///
        /// 例子:
        ///   func (g Greeter) Foo()      → receiver type = "Greeter" (type_identifier)
        ///   func (g *Greeter) Foo()     → receiver type = "Greeter" (pointer_type → type_identifier)
        /// </summary>
        private static string? ExtractReceiverTypeName(Node? receiver)
        {
            if (receiver is null) return null;

            // receiver 是 parameter_list,遍历 named children 找 parameter_declaration
            foreach (var child in receiver.NamedChildren)
            {
                if (child.Type != "parameter_declaration") continue;

                var typeNode = child.GetChildForField("type");
                if (typeNode is null) continue;

                // type 可能是 type_identifier(直接)或 pointer_type(包一层)
                if (typeNode.Type == "type_identifier") return typeNode.Text;
                if (typeNode.Type == "pointer_type")
                {
                    // pointer_type 的唯一 named child 是 type_identifier
                    var inner = typeNode.NamedChildren.FirstOrDefault();
                    if (inner is not null && inner.Type == "type_identifier") return inner.Text;
                }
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
