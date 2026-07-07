using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// tree-sitter 解析器抽象。每语言一个实现,负责 Parse + Query 缓存。
    /// 不负责 Symbol 翻译(那是 ISymbolExtractor 的活,Phase 2 引入)。
    ///
    /// 实现要点(从 CSharpAstParser 抽出):
    ///   - Parser 每次调用 new(线程安全 per-call)
    ///   - Query 走 ConcurrentDictionary 缓存(key 含 LanguageKind 防跨语言冲突)
    ///   - 入参 UTF-8 转换由 tree-sitter native 内部处理(Source ctor string 重载)
    /// </summary>
    internal interface ILanguageParser
    {
        /// <summary>该 parser 支持的语言(用于路由 / 调试 / Symbol.Language 标识)。</summary>
        LanguageKind Language { get; }

        /// <summary>
        /// 解析源码为 tree-sitter Tree。
        /// 返回的 Tree 持有 native 状态,Parser 可立即 Dispose。
        /// </summary>
        Tree Parse(string sourceCode);

        /// <summary>
        /// 拿一个 S-expression 对应的 Query(命中缓存或新编译)。
        /// 同一 (Language, sExpression) 不重复 CreateQuery。
        /// </summary>
        Query GetOrCreateQuery(string sExpression);
    }
}
