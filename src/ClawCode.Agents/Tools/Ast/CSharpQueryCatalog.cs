namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// C# tree-sitter S-expression query 集合。
    /// 集中维护,4 个 query 各管一种 ExploreTool action。
    ///
    /// 关于 tree-sitter C# grammar 的节点类型(以 v0.23+ 为准,跟 TreeSitter.DotNet 1.3.0 捆绑的版本一致):
    ///   - class_declaration / interface_declaration / record_declaration / struct_declaration / enum_declaration
    ///   - method_declaration / property_declaration / field_declaration
    ///   - identifier 节点:既出现在声明侧(name: (identifier) @name),也出现在引用侧(裸 (identifier) @id)
    ///   - block 节点:方法体(出现在 method_declaration.body 字段)
    ///
    /// 改这些 query 时 —— 用 `tree-sitter query` CLI 本地测过再改,别盲改
    /// </summary>
    internal static class CSharpQueryCatalog
    {
        /// <summary>
        /// 列出文件骨架:class / interface / record / struct / enum / method / property 名字。
        /// ExploreTool action=outline 跑这个。
        /// 一个 method_declaration 节点可能命中两次(method 名字 + property 名字 if 结构特殊),
        ///   实际去重由 ExploreTool 用 (kind, name, line) 三元组判重
        /// </summary>
        public const string OutlineQuery = @"
            (class_declaration    name: (identifier) @cls)
            (interface_declaration name: (identifier) @iface)
            (record_declaration   name: (identifier) @rec)
            (struct_declaration   name: (identifier) @str)
            (enum_declaration     name: (identifier) @enum)
            (method_declaration   name: (identifier) @method)
            (property_declaration name: (identifier) @prop)
        ";

        /// <summary>
        /// 找指定类(class_declaration name == symbol)的所有成员。
        /// 注意:tree-sitter 的 query 不支持任意语义谓词(没法直接做"name == X"过滤),
        ///   改用 post-filter:ExploreTool 在 QueryMatch.Captures 里筛 @cls 名字等于 symbol 的
        ///   match,再取同 match 里的 @method / @prop / @field。
        /// 这里 query 故意只匹配所有类的所有成员,过滤放在外面做(简单 + 稳定)
        ///
        /// field 故意不查:
        ///   tree-sitter-c-sharp 里 field_declaration 没有 `name` 字段,字段名是
        ///   嵌在 variable_declaration → variable_declarator.name 里
        ///   跟 method/property 形态完全不同,单独写一个 query 麻烦
        ///   Phase 19 暂不列 field,Phase 19+ 再加
        /// </summary>
        public const string ClassMembersQuery = @"
            (class_declaration    name: (identifier) @cls)
            (method_declaration   name: (identifier) @method)
            (property_declaration name: (identifier) @prop)
        ";

        /// <summary>
        /// 找指定方法(method_declaration name == symbol)的整段方法体。
        /// post-filter 同上:ExploreTool 在 captures 里筛 @method 名字等于 symbol,
        ///   再读 Node.Text(从 method_declaration 节点拉,自带 body 块 + signature)
        /// 注意:不要在 name 和 body 之间加 `.`(next-sibling),name 跟 body 中间隔着
        ///   parameter_list 等节点,`.` 会让 query 编译失败(structure error)
        /// </summary>
        public const string FunctionBodyQuery = @"
            (method_declaration name: (identifier) @method body: (block))
        ";

        /// <summary>
        /// identifier 引用查找:全文件内所有 (identifier) 节点。
        /// ExploreTool action=references 用这个,然后按 symbol 名 post-filter
        /// </summary>
        public const string IdentifierReferencesQuery = @"
            (identifier) @id
        ";
    }
}
