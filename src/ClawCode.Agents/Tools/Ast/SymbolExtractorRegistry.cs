using System;
using System.Collections.Generic;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// 扩展名 → ISymbolExtractor 路由表。Phase 2 只注册 CSharpSymbolExtractor,
    /// 其他语言(Phase 4 TypeScript / Phase 5 Tsx / Phase 6 Python / ...)各自 phase 完成时往 _byExtension 加一行。
    ///
    /// 跟 LanguageParserRegistry 平行存在:
    ///   - LanguageParserRegistry: 扩展名 → ILanguageParser(parse 用)
    ///   - SymbolExtractorRegistry: 扩展名 → ISymbolExtractor(Symbol 翻译用)
    /// 两者注册表必须同步(支持某扩展名 ⇔ 同时有 parser + extractor)。
    /// ExploreTool 同时查两张表,任一返回 null 都视为不支持。
    /// </summary>
    internal static class SymbolExtractorRegistry
    {
        // OrdinalIgnoreCase:.CS/.Cs/.cs 都认
        // value 是 ISymbolExtractor 实例 —— 每语言单例(extractor 是 stateless)
        // Phase 4:加 Python
        // Phase 5.1:加 JavaScript(.js + .jsx 共享一个 extractor)
        // Phase 5:加 TypeScript + TSX(共享一个 extractor 类,两个实例)
        // Phase 7:加 Java
        // Phase 6:加 Go
        private static readonly Dictionary<string, ISymbolExtractor> _byExtension
            = new(StringComparer.OrdinalIgnoreCase)
            {
                [".cs"] = new CSharpSymbolExtractor(),
                [".py"] = new PythonSymbolExtractor(),
                [".js"] = new JavaScriptSymbolExtractor(),
                [".jsx"] = new JavaScriptSymbolExtractor(),
                [".ts"] = new TypeScriptSymbolExtractor(new TypeScriptAstParser(), LanguageKind.TypeScript),
                [".tsx"] = new TypeScriptSymbolExtractor(new TsxAstParser(), LanguageKind.Tsx),
                [".java"] = new JavaSymbolExtractor(),
                [".go"] = new GoSymbolExtractor(),
            };

        /// <summary>
        /// 按扩展名拿 extractor。无注册返回 null(ExploreTool 决定怎么提示)。
        /// </summary>
        public static ISymbolExtractor? ForExtension(string ext)
            => _byExtension.TryGetValue(ext, out var e) ? e : null;

        /// <summary>快速判断扩展名是否支持(进 extract 前先过滤)。</summary>
        public static bool Supports(string ext) => _byExtension.ContainsKey(ext);
    }
}
