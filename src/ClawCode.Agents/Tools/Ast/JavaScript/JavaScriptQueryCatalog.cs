namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// JavaScript tree-sitter S-expression query 集合。Phase 5.1 新增。
    /// 跟 <see cref="CSharpQueryCatalog"/> 平行,4 个 query 各管一种 ExploreTool action。
    ///
    /// JavaScript grammar(tree-sitter-javascript master)关键节点名:
    ///   - class_declaration / function_declaration / generator_function_declaration / method_definition
    ///   - name 字段类型:class/function 用 (identifier),method 用 (property_identifier)
    ///   - body 节点:(statement_block) —— 跟 C# 的 (block) 不同
    ///   - identifier 节点:JS 只有 (identifier),没 type_identifier
    ///
    /// 跟 TypeScript 的关键差异(为什么不能复用 query):
    ///   - JS class_declaration.name 是 (identifier)
    ///   - TS class_declaration.name 是 (type_identifier)
    ///   - JS 没 interface_declaration / type_alias_declaration / enum_declaration(TS only)
    ///   - JS 没 abstract_class_declaration(TS only)
    ///
    /// 改这些 query 时 —— 用 `tree-sitter query` CLI 本地测过再改,别盲改
    /// </summary>
    internal static class JavaScriptQueryCatalog
    {
        /// <summary>
        /// 列出文件骨架:class + 顶层 function(含 generator)。
        /// ExploreTool action=outline 跑这个。
        ///
        /// JS 没 interface / type alias / enum —— outline 只查 class_declaration + function_declaration。
        /// method_definition 不在顶层(只在 class_body 内),会被 FindEnclosingClassDefinition 归到 class 的 Children。
        ///
        /// generator_function_declaration 是独立节点(`function* foo() {}`),必须单独查,否则漏。
        /// </summary>
        public const string OutlineQuery = @"
            (class_declaration                name: (identifier) @cls)
            (function_declaration             name: (identifier) @fn)
            (generator_function_declaration   name: (identifier) @genfn)
            (method_definition                name: (property_identifier) @method)
        ";

        /// <summary>
        /// 找指定 class 的所有成员(class_body 内的 method_definition)。
        /// 跟 C# ClassMembersQuery 平行 —— query 故意匹配所有 class + 所有 method,
        /// "name == X" 过滤放在 extractor 里做(tree-sitter query 不支持任意语义谓词)。
        ///
        /// JS 没有 field_declaration 节点(class 字段是 assignment_expression,不是声明节点)——
        ///   Phase 5.1 跳过 class 字段,只列 method(跟 C# 跳过 field_declaration 一致)。
        /// </summary>
        public const string ClassMembersQuery = @"
            (class_declaration name: (identifier) @cls)
            (method_definition  name: (property_identifier) @method)
        ";

        /// <summary>
        /// 找指定 function/method 的整段 body。
        /// 跟 C# 一样用 body: (statement_block) 锚定 —— JS 的 body 节点是 statement_block(不是 C# 的 block)。
        ///
        /// 同时匹配 function_declaration / generator_function_declaration / method_definition ——
        ///   function action 用 symbol 名字 post-filter,三种节点都会被命中,各取 body。
        /// </summary>
        public const string FunctionBodyQuery = @"
            (function_declaration             name: (identifier) @fn body: (statement_block))
            (generator_function_declaration   name: (identifier) @genfn body: (statement_block))
            (method_definition                name: (property_identifier) @method body: (statement_block))
        ";

        /// <summary>
        /// identifier 引用查找:全文件内所有 (identifier) + (property_identifier) 节点。
        /// JS 的 method 名字是 property_identifier(不是 identifier),如果只查 (identifier) 会漏掉方法引用。
        /// 同时查两种,extractor 合并去重(同 line 去重)。
        /// </summary>
        public const string IdentifierReferencesQuery = @"
            (identifier) @id
            (property_identifier) @pid
        ";
    }
}
