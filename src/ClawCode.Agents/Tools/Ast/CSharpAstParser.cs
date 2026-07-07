using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// C# tree-sitter 解析器。Phase 1 多语言抽象后,本类只是 LanguageParserBase 的一个薄子类,
    /// 提供 NativeLanguage(每语言唯一的 Language 实例)和 Language 标识。
    ///
    /// 实际的 Parse / GetOrCreateQuery / QueryCache 全部在 LanguageParserBase 里(线程安全 + 跨语言缓存)。
    ///
    /// 双参 ctor 必须保留(从原版迁来):
    ///   `new Language("tree-sitter-c-sharp", "tree_sitter_c_sharp")`
    ///   - 第一参:library 名,TreeSitter.DotNet native resolver 会自动从
    ///     runtimes/<rid>/native/ 找 tree-sitter-c-sharp.dll
    ///   - 第二参:function 名,是 dll 里的导出函数(tree_sitter_c_sharp)
    ///   - 单参 ctor 会走不同 query path,LanguageNotFound 抛出 —— 后续加新语言子类要照此双参格式
    ///
    /// ExploreTool 还在调本类的实例 Parse / GetOrCreateQuery,以及静态 GetNodeText(Phase 2 迁完后可删)。
    /// </summary>
    internal sealed class CSharpAstParser : LanguageParserBase
    {
        /// <summary>语言标识:路由表 / Symbol.Language 字段都用这个值。</summary>
        public override LanguageKind Language => LanguageKind.CSharp;

        /// <summary>
        /// C# tree-sitter Language 实例。每次访问 new 一个 —— Language 是 P/Invoke 句柄,
        /// native 层有内部缓存,new Language 本身只是个薄包装(没重新加载 dll)。
        /// 不缓存为 static 是为了让基类的 QueryCache 在跨语言共享时不依赖具体子类实例的初始化顺序。
        /// </summary>
        protected override Language NativeLanguage => new Language("tree-sitter-c-sharp", "tree_sitter_c_sharp");

        /// <summary>
        /// 拿 node 在源文件里的整段文本。转发给 LanguageParserBase.GetNodeText。
        /// ExploreTool 还在调 CSharpAstParser.GetNodeText(Phase 2 迁到 SymbolExtractor 后可删)。
        /// </summary>
        public static new string GetNodeText(Node node) => LanguageParserBase.GetNodeText(node);
    }
}
