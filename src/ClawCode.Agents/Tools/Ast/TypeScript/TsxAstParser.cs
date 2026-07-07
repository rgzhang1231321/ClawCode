using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// TSX tree-sitter 解析器。Phase 5 多语言扩展。
    /// 跟 <see cref="TypeScriptAstParser"/> 平行 —— 只是 NativeLanguage 换成 tree-sitter-tsx,
    /// 用于解析 .tsx 文件(含 JSX 语法的 TypeScript)。
    ///
    /// 跟 TS 共享 grammar(同一个 tree-sitter-typescript repo 的两个 entry point):
    ///   - 节点结构 100% 一致(class_declaration / interface_declaration / ... 都一样)
    ///   - 唯一差异:&lt;Foo&gt; 在 TS 里解析为 type_assertion(legacy cast),在 TSX 里解析为 jsx_element
    ///     —— 不影响 outline/class/function/references 任何一个 action(都不查 type_assertion)
    ///
    /// 因此 TS 和 TSX 共用 <see cref="TypeScriptSymbolExtractor"/>,只是注册时传入不同 parser + 不同 LanguageKind。
    /// </summary>
    internal sealed class TsxAstParser : LanguageParserBase
    {
        /// <summary>语言标识:路由表 / Symbol.Language 字段都用这个值。</summary>
        public override LanguageKind Language => LanguageKind.Tsx;

        /// <summary>
        /// TSX tree-sitter Language 实例。每次 new 一个 —— Language 是 P/Invoke 句柄,
        /// native 层有内部缓存(跟 CSharpAstParser 一致)。
        /// </summary>
        protected override Language NativeLanguage => new Language("tree-sitter-tsx", "tree_sitter_tsx");
    }
}
