namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// Go tree-sitter S-expression query 集合。Phase 6 新增。
    /// 跟 <see cref="CSharpQueryCatalog"/> 平行,4 个 query 各管一种 ExploreTool action。
    ///
    /// Go grammar(tree-sitter-go master)关键节点名:
    ///   - function_declaration / method_declaration
    ///   - type_declaration → type_spec(包含 struct_type / interface_type)/ type_alias
    ///   - name 字段类型:
    ///     * function_declaration.name 是 (identifier)
    ///     * method_declaration.name 是 (field_identifier) —— 跟 function 不同!
    ///     * type_spec.name 是 (type_identifier)
    ///     * type_alias.name 是 (type_identifier)
    ///   - body 节点:(block) —— 跟 C# 一致
    ///   - identifier 节点:Go 有 3 种 —— (identifier) / (type_identifier) / (field_identifier)
    ///
    /// Go 跟 C#/Java 的关键差异(为什么最难):
    ///   - Go 没 class —— struct + 它的 method 是分开的(method 在 package scope,不在 struct 内)
    ///   - Go 的 method_declaration.name 是 field_identifier(不是 identifier)
    ///   - Go 的 method 有 receiver(`func (r *Type) Method()`),要按 receiver type 分组到对应 struct 的 Children
    ///   - Go outline 必须 2-pass:先收集 type,再扫 method 按 receiver 分组(extractor 实现)
    ///
    /// 改这些 query 时 —— 用 `tree-sitter query` CLI 本地测过再改,别盲改
    /// </summary>
    internal static class GoQueryCatalog
    {
        /// <summary>
        /// 列出文件骨架:类型(struct/interface/typealias)+ 函数 + 方法。
        /// ExploreTool action=outline 跑这个。
        ///
        /// method 的 receiver type 由 extractor 沿 AST 找 —— query 不查 receiver
        ///   (在 S-expression 里查 receiver 要深入 4 层,可读性差 + 性能差)。
        ///   extractor 拿到 method_declaration 节点后用 ChildByFieldName("receiver") 找 receiver type。
        ///
        /// type_spec 不带 type 类型过滤 —— extractor 看 type_spec.type 字段决定 kind(struct / interface / typealias)。
        /// type_alias 是单独节点(type `A = int`),单独查。
        /// </summary>
        public const string OutlineQuery = @"
            (function_declaration name: (identifier) @fn)
            (method_declaration  name: (field_identifier) @method)
            (type_spec           name: (type_identifier) @type)
            (type_alias          name: (type_identifier) @typealias)
        ";

        /// <summary>
        /// 找指定 struct/interface 的所有 method(按 receiver type post-filter)。
        /// 跟 C# ClassMembersQuery 平行 —— query 故意匹配所有 type + 所有 method,
        /// "name == X" 过滤放在 extractor 里做。
        ///
        /// extractor 拿到 method_declaration 节点后用 ChildByFieldName("receiver") 找 receiver type,
        ///   过滤 receiver type == symbol 名字。
        /// </summary>
        public const string ClassMembersQuery = @"
            (type_spec          name: (type_identifier) @type)
            (type_alias         name: (type_identifier) @typealias)
            (method_declaration name: (field_identifier) @method)
        ";

        /// <summary>
        /// 找指定 function/method 的整段 body。
        /// 跟 C# 一样用 body: (block) 锚定。
        ///
        /// function_declaration.name 是 (identifier),method_declaration.name 是 (field_identifier) ——
        ///   两种 pattern 都要查,否则 function action 会漏掉 method。
        /// </summary>
        public const string FunctionBodyQuery = @"
            (function_declaration name: (identifier) @fn body: (block))
            (method_declaration   name: (field_identifier) @method body: (block))
        ";

        /// <summary>
        /// identifier 引用查找:全文件内所有 (identifier) + (type_identifier) + (field_identifier) 节点。
        /// Go 有 3 种 identifier 节点,references 必须同时查三种,否则会漏:
        ///   - (identifier):变量 / 函数引用
        ///   - (type_identifier):类型引用(struct 名出现在类型位置时)
        ///   - (field_identifier):字段引用 / 方法名引用
        /// </summary>
        public const string IdentifierReferencesQuery = @"
            (identifier) @id
            (type_identifier) @tid
            (field_identifier) @fid
        ";
    }
}
