using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// 把 tree-sitter 节点翻译成 ClawCode Symbol 列表。每语言一个实现。
    /// 输入是已 parse 的 Tree,输出是顶层 Symbol 列表(嵌套符号在 Children 里)。
    ///
    /// 设计约束:
    ///   - kind 参数是 string(不是 enum),因为 Symbol.Kind 是 string
    ///     (C# 的 "record" / Rust 的 "trait" / Go 的 "struct" 不通用,不能用 enum 收口)
    ///   - 实现不应持有 tree-sitter Node 引用(Symbol 是纯数据,Node 是 native 资源会被释放)
    ///   - 所有方法应该是无状态(只读 tree,产出 Symbol 副本)
    /// </summary>
    internal interface ISymbolExtractor
    {
        /// <summary>本 extractor 支持的语言(用于路由 / 调试 / Symbol.Language 标识)。</summary>
        LanguageKind Language { get; }

        /// <summary>
        /// 提取文件内所有顶层符号(类/函数/方法/import),嵌套符号递归进 Children。
        /// outline action 走这个。
        /// </summary>
        /// <param name="tree">已 parse 的 tree-sitter Tree</param>
        /// <param name="relativePath">工作区相对路径(放进 Symbol.File)</param>
        IReadOnlyList<Symbol> ExtractSymbols(Tree tree, string relativePath);

        /// <summary>
        /// 找特定名称 + kind 的符号(class action 用)。
        /// 返回 null 表示没找到。多 class 同名 → 都返回(序列化器决定怎么呈现)。
        /// </summary>
        /// <param name="kind">Symbol.Kind 字段对应的字符串(如 "class" / "interface")</param>
        Symbol? FindSymbol(Tree tree, string relativePath, string name, string kind);

        /// <summary>
        /// 提取符号的完整 body 文本(function action 用)。
        /// 多方法同名 → 返回所有匹配的 body(用换行分隔)。
        /// 返回 null 表示没找到。
        /// </summary>
        /// <param name="kind">"method" / "function" / 其他</param>
        string? GetSymbolBody(Tree tree, string symbolName, string kind);

        /// <summary>
        /// 找符号在文件内的所有引用位置(references action 用)。
        /// 返回 (line, context) 列表,context ≤ 80 字符(±30 字符 + ... 前后缀)。
        /// 同一行多个同名 identifier 只返回一次。
        /// </summary>
        /// <param name="maxResults">软上限,默认 200 行</param>
        IReadOnlyList<(int Line, string Context)> FindReferences(Tree tree, string symbolName, int maxResults = 200);
    }
}
