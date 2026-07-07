namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// TypeScript tree-sitter S-expression query 集合。Phase 5 新增。
    /// 跟 <see cref="CSharpQueryCatalog"/> 平行,4 个 query 各管一种 ExploreTool action。
    ///
    /// TS grammar(tree-sitter-typescript master)关键节点名:
    ///   - class_declaration / abstract_class_declaration / interface_declaration / type_alias_declaration / enum_declaration
    ///   - function_declaration / generator_function_declaration / method_definition
    ///   - name 字段类型:
    ///     * class/abstract_class/interface/type_alias 用 (type_identifier) —— 跟 JS 的 (identifier) 不同!
    ///     * enum 用 (identifier) —— 例外!
    ///     * function/generator_function 用 (identifier)
    ///     * method 用 (property_identifier)
    ///   - body 节点:(statement_block) —— 跟 JS 一致,跟 C# 的 (block) 不同
    ///   - identifier 节点:(identifier) + (type_identifier) + (property_identifier) —— references 要查三种
    ///
    /// 跟 JavaScript 的关键差异(为什么 query 不能复用):
    ///   - TS class_declaration.name 是 (type_identifier),JS 是 (identifier)
    ///   - TS 有 interface/type_alias/enum/abstract_class/interface/module —— JS 都没有
    ///   - TS enum_declaration.name 是 (identifier)(不是 type_identifier!)
    ///
    /// 改这些 query 时 —— 用 `tree-sitter query` CLI 本地测过再改,别盲改
    /// </summary>
    internal static class TypeScriptQueryCatalog
    {
        /// <summary>
        /// 列出文件骨架:class + interface + type alias + enum + 顶层 function + 类内 method。
        /// ExploreTool action=outline 跑这个。
        ///
        /// 注意 name 字段类型差异:
        ///   - class/abstract_class/interface/type_alias 用 type_identifier
        ///   - enum 用 identifier(例外!)
        ///   - function/generator_function 用 identifier
        ///   - method 用 (_) 通配符 —— TS 的 method_definition.name 是 _property_name 隐藏规则,
        ///     可能解析为 property_identifier / private_property_identifier / computed_property_name,
        ///     用通配符避免漏匹配(extractor 取 capture.Node.Text 拿方法名,跟节点类型无关)
        ///
        /// Phase 5 暂不查 namespace / module(internal_module 节点)——
        ///   TS 的 namespace 用法较少,Phase 5+ 再加。
        /// </summary>
        public const string OutlineQuery = @"
            (class_declaration                name: (type_identifier) @cls)
            (abstract_class_declaration       name: (type_identifier) @abscls)
            (interface_declaration            name: (type_identifier) @iface)
            (type_alias_declaration           name: (type_identifier) @typealias)
            (enum_declaration                 name: (identifier) @enum)
            (function_declaration             name: (identifier) @fn)
            (generator_function_declaration    name: (identifier) @genfn)
            (method_definition                name: (_) @method)
        ";

        /// <summary>
        /// 找指定 class 的所有成员(class_body 内的 method_definition)。
        /// 跟 C# ClassMembersQuery 平行 —— query 故意匹配所有 class + 所有 method,
        /// "name == X" 过滤放在 extractor 里做。
        ///
        /// method name 用 (_) 通配符,理由同 OutlineQuery。
        /// Phase 5 暂只支持 class —— interface 的成员是 method_signature 不是 method_definition,
        ///   需要单独 query,Phase 5+ 再加。
        /// </summary>
        public const string ClassMembersQuery = @"
            (class_declaration name: (type_identifier) @cls)
            (method_definition  name: (_) @method)
        ";

        /// <summary>
        /// 找指定 function/method 的整段 body。
        /// 跟 JS 一样用 body: (statement_block) 锚定,匹配 function/generator/method 三种节点。
        /// method name 用 (_) 通配符,理由同 OutlineQuery。
        /// </summary>
        public const string FunctionBodyQuery = @"
            (function_declaration             name: (identifier) @fn body: (statement_block))
            (generator_function_declaration   name: (identifier) @genfn body: (statement_block))
            (method_definition                name: (_) @method body: (statement_block))
        ";

        /// <summary>
        /// identifier 引用查找:全文件内所有 (identifier) + (type_identifier) + (property_identifier) 节点。
        /// TS 有三种 identifier 节点,references 必须同时查三种,否则会漏:
        ///   - (identifier):变量 / 函数引用
        ///   - (type_identifier):类型引用(类名出现在类型位置时)
        ///   - (property_identifier):属性引用(方法名出现在调用点时)
        /// </summary>
        public const string IdentifierReferencesQuery = @"
            (identifier) @id
            (type_identifier) @tid
            (property_identifier) @pid
        ";
    }
}
