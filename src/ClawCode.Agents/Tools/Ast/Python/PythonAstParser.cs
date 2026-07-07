using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// Python tree-sitter 解析器。Phase 4 多语言扩展。
    /// 跟 <see cref="CSharpAstParser"/> 平行 —— 只是 NativeLanguage 换成 tree-sitter-python,
    /// Language 标识换成 Python。
    ///
    /// native 库 tree-sitter-python.dll 由 TreeSitter.DotNet 1.3.0 NuGet 包自带,
    /// 不需要额外引依赖(见 Phase 4 plan 的 native 库说明)。
    ///
    /// Language ctor 必须双参(跟 C# 一致):
    ///   `new Language("tree-sitter-python", "tree_sitter_python")`
    ///   单参 ctor 走的 query path 不同,会抛 LanguageNotFound。
    /// </summary>
    internal sealed class PythonAstParser : LanguageParserBase
    {
        /// <summary>语言标识:路由表 / Symbol.Language 字段都用这个值。</summary>
        public override LanguageKind Language => LanguageKind.Python;

        /// <summary>
        /// Python tree-sitter Language 实例。每次 new 一个 —— Language 是 P/Invoke 句柄,
        /// native 层有内部缓存(跟 CSharpAstParser 一致)。
        /// </summary>
        protected override Language NativeLanguage => new Language("tree-sitter-python", "tree_sitter_python");
    }
}
