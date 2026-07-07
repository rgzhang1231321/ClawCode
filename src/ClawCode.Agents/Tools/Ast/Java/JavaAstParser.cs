using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// Java tree-sitter 解析器。Phase 7 多语言扩展。
    /// 跟 <see cref="CSharpAstParser"/> 平行 —— NativeLanguage 换成 tree-sitter-java,
    /// Language 标识换成 Java。
    ///
    /// native 库 tree-sitter-java.dll 由 TreeSitter.DotNet 1.3.0 NuGet 包自带。
    /// </summary>
    internal sealed class JavaAstParser : LanguageParserBase
    {
        /// <summary>语言标识:路由表 / Symbol.Language 字段都用这个值。</summary>
        public override LanguageKind Language => LanguageKind.Java;

        /// <summary>
        /// Java tree-sitter Language 实例。每次 new 一个 —— Language 是 P/Invoke 句柄,
        /// native 层有内部缓存(跟 CSharpAstParser 一致)。
        /// </summary>
        protected override Language NativeLanguage => new Language("tree-sitter-java", "tree_sitter_java");
    }
}
