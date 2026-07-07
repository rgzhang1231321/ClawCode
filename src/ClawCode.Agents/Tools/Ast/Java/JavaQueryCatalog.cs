namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// Java tree-sitter S-expression query 集合。Phase 7 新增。
    /// 跟 <see cref="CSharpQueryCatalog"/> 平行,4 个 query 各管一种 ExploreTool action。
    ///
    /// Java grammar(tree-sitter-java master)关键节点名:
    ///   - class_declaration / interface_declaration / record_declaration / enum_declaration / annotation_type_declaration
    ///   - method_declaration / constructor_declaration / enum_constant
    ///   - name 字段:(identifier) —— 跟 C# 一致(class/method 都用 identifier,没 type_identifier)
    ///   - body 节点:(block) —— 跟 C# 一致(constructor_body 是例外,Phase 7 不查 constructor)
    ///   - identifier 节点:(identifier) —— 跟 C# 一致(Java 没独立的 type_identifier 节点)
    ///
    /// Java 跟 C# 的关键差异:
    ///   - Java 多 record_declaration / annotation_type_declaration(C# 用 record_declaration,没 annotation)
    ///   - Java 的 method_declaration.name 走 _method_declarator 链 —— 但 S-expression `name:` 仍能匹配
    ///     (tree-sitter 字段传播机制:子节点的 field 会自动出现在父节点的 field 集里)
    ///   - Java 的 enum 有 enum_constant(常量,如 RED / GREEN)—— 应作为 enum 的 Children
    ///   - Java 的 field_declaration 没 name 字段(跟 C# 一样)—— Phase 7 跳过 field
    ///   - Java 的注解在 modifiers wrapper 里,不是声明的直接子节点 —— Phase 7 不暴露注解
    ///
    /// 改这些 query 时 —— 用 `tree-sitter query` CLI 本地测过再改,别盲改
    /// </summary>
    internal static class JavaQueryCatalog
    {
        /// <summary>
        /// 列出文件骨架:class / interface / record / enum / annotation_type + 类内 method + enum constant。
        /// ExploreTool action=outline 跑这个。
        ///
        /// 5 种容器 + method + enum_constant 全部查 outline。
        /// constructor_declaration(构造函数)Phase 7 暂不查 —— 它的 body 是 constructor_body 不是 block,
        ///   单独处理会增加 query 复杂度,Phase 7+ 再加。
        /// </summary>
        public const string OutlineQuery = @"
            (class_declaration             name: (identifier) @cls)
            (interface_declaration          name: (identifier) @iface)
            (record_declaration             name: (identifier) @rec)
            (enum_declaration               name: (identifier) @enum)
            (annotation_type_declaration     name: (identifier) @anno)
            (method_declaration             name: (identifier) @method)
            (enum_constant                  name: (identifier) @enumConst)
        ";

        /// <summary>
        /// 找指定 class 的所有成员(类内的 method_declaration + enum 的 enum_constant)。
        /// 跟 C# ClassMembersQuery 平行 —— query 故意匹配所有 class + 所有 method + 所有 enumConstant,
        /// "name == X" 过滤放在 extractor 里做。
        ///
        /// 同时查 enum_constant 是因为 enum 的 Children 也走这个 query:
        ///   - class 的 Children = 类内 method
        ///   - enum 的 Children = enum constant + 类内 method
        ///   extractor 用 FindEnclosingContainer 区分 method 和 enumConstant 各属于哪个容器。
        ///
        /// field_declaration 故意不查(跟 C# 一致 —— field_declaration 没 name 字段,
        ///   字段名嵌在 variable_declarator 里,单独 query 麻烦)。
        /// </summary>
        public const string ClassMembersQuery = @"
            (class_declaration             name: (identifier) @cls)
            (interface_declaration          name: (identifier) @iface)
            (record_declaration             name: (identifier) @rec)
            (enum_declaration               name: (identifier) @enum)
            (annotation_type_declaration     name: (identifier) @anno)
            (method_declaration             name: (identifier) @method)
            (enum_constant                  name: (identifier) @enumConst)
        ";

        /// <summary>
        /// 找指定 method 的整段 body。
        /// 跟 C# 一样用 body: (block) 锚定。
        ///
        /// 注意:constructor_declaration 的 body 是 constructor_body(不是 block),Phase 7 不查 constructor。
        /// 如果用户传 constructor 名字(<ClassName>),GetSymbolBody 会找不到 —— Phase 7+ 再加 constructor 支持。
        /// </summary>
        public const string FunctionBodyQuery = @"
            (method_declaration name: (identifier) @method body: (block))
        ";

        /// <summary>
        /// identifier 引用查找:全文件内所有 (identifier) 节点。
        /// 跟 C# 完全一致 —— Java 只有 identifier 一种节点(没 type_identifier,即使语法上是类型也用 identifier)。
        /// </summary>
        public const string IdentifierReferencesQuery = @"
            (identifier) @id
        ";
    }
}
