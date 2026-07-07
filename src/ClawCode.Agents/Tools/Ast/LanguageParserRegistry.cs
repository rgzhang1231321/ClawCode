using System.Collections.Generic;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// 扩展名 → ILanguageParser 路由表。Phase 1 只注册 CSharpAstParser,
    /// 其他语言(Phase 4 TypeScript / Phase 5 Tsx / Phase 6 Python / ...)
    /// 各自 phase 完成时往 _byExtension 加一行。
    ///
    /// SupportedExtensionsList 提示信息现在就列出全部 13 个扩展名,
    /// 这样 Phase 1 后用户就能看到"ClawCode 支持 .cs/.ts/..."的完整提示
    /// (实际路由只有 .cs 走得通,其余会在 ForExtension 返回 null 后被 ExploreTool 拒)。
    /// </summary>
    internal static class LanguageParserRegistry
    {
        // OrdinalIgnoreCase:C#/.CS/.Cs 都认
        // value 是 ILanguageParser 实例 —— 每语言单例(内部 Parser/QueryCache 都是 static 或 thread-safe)
        private static readonly Dictionary<string, ILanguageParser> _byExtension = new(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = new CSharpAstParser(),
        };

        /// <summary>
        /// 按扩展名拿 parser。无注册返回 null(ExploreTool 决定怎么提示)。
        /// </summary>
        public static ILanguageParser? ForExtension(string ext)
            => _byExtension.TryGetValue(ext, out var p) ? p : null;

        /// <summary>快速判断扩展名是否支持(进 parse 前先过滤)。</summary>
        public static bool Supports(string ext) => _byExtension.ContainsKey(ext);

        /// <summary>
        /// 给用户/LLM 看的"支持扩展名列表"。现在就完整(13 个),
        /// 实际能 parse 的看 _byExtension 注册情况。
        /// </summary>
        public static string SupportedExtensionsList => ".cs, .ts, .tsx, .js, .jsx, .py, .java, .go, .rs, .c, .h, .cpp, .hpp";
    }
}
