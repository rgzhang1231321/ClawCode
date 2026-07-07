using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// TypeScript tree-sitter 解析器。Phase 5 多语言扩展。
    /// 跟 <see cref="CSharpAstParser"/> 平行 —— NativeLanguage 换成 tree-sitter-typescript,
    /// Language 标识换成 TypeScript。
    ///
    /// 跟 <see cref="TsxAstParser"/> 的差异:NativeLanguage 不同(tree-sitter-typescript vs tree-sitter-tsx),
    /// 但 query + extractor 共享(grammar 一样,只是 TSX 把 &lt;Foo&gt; 解析为 JSX 而非 type assertion)。
    ///
    /// 跟 <see cref="JavaScriptAstParser"/> 的关键差异(为什么必须独立):
    ///   - TS class_declaration.name 是 (type_identifier),JS 是 (identifier) —— query 不能复用
    ///   - TS 有 interface_declaration / type_alias_declaration / enum_declaration / abstract_class_declaration
    ///   - JS 都没有上述节点
    /// </summary>
    internal sealed class TypeScriptAstParser : LanguageParserBase
    {
        /// <summary>语言标识:路由表 / Symbol.Language 字段都用这个值。</summary>
        public override LanguageKind Language => LanguageKind.TypeScript;

        /// <summary>
        /// TypeScript tree-sitter Language 实例。每次 new 一个 —— Language 是 P/Invoke 句柄,
        /// native 层有内部缓存(跟 CSharpAstParser 一致)。
        /// </summary>
        protected override Language NativeLanguage => new Language("tree-sitter-typescript", "tree_sitter_typescript");
    }
}
