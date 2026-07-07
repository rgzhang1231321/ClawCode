namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// Python tree-sitter S-expression query 集合。Phase 4 新增。
    /// 跟 <see cref="CSharpQueryCatalog"/> 平行,4 个 query 各管一种 ExploreTool action。
    ///
    /// Python grammar(tree-sitter-python master)关键节点名:
    ///   - class_definition / function_definition
    ///   - decorated_definition(包装带 @decorator 的 class/function,definition 字段指向真正的声明)
    ///   - identifier —— class/function 名字 + 引用都用这个(Python 没 type_identifier)
    ///   - body 字段是 _suite 隐藏规则,不能直接在 query 里写 body: (block) 或 body: (_suite)
    ///     —— tree-sitter 不允许 query 隐藏规则;改为只匹配 name,extractor 用 Node.Text 拿整段 body
    ///
    /// Python vs C# 主要差异:
    ///   - Python 只有 class(没 interface/struct/record/enum)—— outline 只查 class_definition + function_definition
    ///   - Python 装饰器是 decorated_definition 包装,不是直接挂在 class/function 上
    ///     —— 这里只查裸 class_definition / function_definition,decorated_definition 的 definition
    ///        子节点本身就是 class_definition/function_definition,会自动命中(不会漏)
    ///   - Python 顶层 function 比 C# 常见(脚本场景),outline 必须列出来
    ///   - Python async 没独立节点(async 是前缀 token),不区分 sync/async
    ///
    /// 改这些 query 时 —— 用 `tree-sitter query` CLI 本地测过再改,别盲改
    /// </summary>
    internal static class PythonQueryCatalog
    {
        /// <summary>
        /// 列出文件骨架:class + 顶层 function + 类内 method。
        /// ExploreTool action=outline 跑这个。
        ///
        /// 注意:decorated_definition 的 definition 子节点是 class_definition / function_definition,
        ///   会被这两个 pattern 自动命中 —— 不需要单独查 decorated_definition。
        ///   decorator 信息在 extractor 里通过 Node.Parent 是否为 decorated_definition 判断(Phase 4 暂不暴露 decorator 名字)。
        ///
        /// Python 的 method 实际上就是 class 内的 function_definition(extractor 用 FindEnclosingContainer 区分)。
        /// </summary>
        public const string OutlineQuery = @"
            (class_definition    name: (identifier) @cls)
            (function_definition name: (identifier) @fn)
        ";

        /// <summary>
        /// 找指定 class 的所有成员(类内的 function_definition)。
        /// 跟 C# ClassMembersQuery 平行 —— query 故意只匹配所有 class + 所有 function,
        ///   "name == X" 过滤放在 extractor 里做(tree-sitter query 不支持任意语义谓词)。
        ///
        /// Python 没有 field_declaration(模块级 / 类级赋值是 expression_statement,不是声明节点)——
        ///   Phase 4 跳过类属性,只列方法(跟 C# 跳过 field_declaration 一致)。
        /// </summary>
        public const string ClassMembersQuery = @"
            (class_definition    name: (identifier) @cls)
            (function_definition name: (identifier) @fn)
        ";

        /// <summary>
        /// 找指定 function/method 的整段 body。
        /// 跟 C# 不一样:Python 不指定 body 字段 —— body 是 _suite 隐藏规则,
        ///   tree-sitter query 不允许匹配隐藏规则,只能匹配实际节点。
        ///   extractor 拿到 function_definition 节点后用 Node.Text 取整段(含 def 行 + body 缩进块)。
        ///
        /// 这个 query 实际上跟 OutlineQuery 第二行一样,保留单独的字符串是为了语义清晰 +
        /// 后续如果 Python grammar 改了(例如显式 block 节点)只改这一个 query。
        /// </summary>
        public const string FunctionBodyQuery = @"
            (function_definition name: (identifier) @fn)
        ";

        /// <summary>
        /// identifier 引用查找:全文件内所有 (identifier) 节点。
        /// 跟 C# 完全一致 —— Python 只有 identifier 一种节点,没有 type_identifier。
        /// </summary>
        public const string IdentifierReferencesQuery = @"
            (identifier) @id
        ";
    }
}
