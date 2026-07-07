using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// JavaScript tree-sitter 解析器。Phase 5.1 多语言扩展。
    /// 跟 <see cref="CSharpAstParser"/> 平行 —— NativeLanguage 换成 tree-sitter-javascript,
    /// Language 标识换成 JavaScript。
    ///
    /// 扩展名覆盖:.js + .jsx(共享一个 parser)—— JS 没有独立的 JSX grammar,
    /// `.jsx` 文件用 JS grammar 解析也能跑(JSX 语法在 tree-sitter-javascript 里有 jsx_element 节点)。
    ///
    /// 跟 TypeScript 的差异:虽然 grammar 节点结构类似,但 name 字段类型不同
    ///   - JS: class_declaration.name 是 (identifier)
    ///   - TS: class_declaration.name 是 (type_identifier)
    /// 因此 JS 跟 TS 必须用各自的 query + extractor,不能复用。
    /// </summary>
    internal sealed class JavaScriptAstParser : LanguageParserBase
    {
        /// <summary>语言标识:路由表 / Symbol.Language 字段都用这个值。</summary>
        public override LanguageKind Language => LanguageKind.JavaScript;

        /// <summary>
        /// JavaScript tree-sitter Language 实例。每次 new 一个 —— Language 是 P/Invoke 句柄,
        /// native 层有内部缓存(跟 CSharpAstParser 一致)。
        /// </summary>
        protected override Language NativeLanguage => new Language("tree-sitter-javascript", "tree_sitter_javascript");
    }
}
