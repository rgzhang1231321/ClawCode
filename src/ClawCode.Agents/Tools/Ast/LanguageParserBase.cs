using System;
using System.Collections.Concurrent;
using TreeSitter;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// tree-sitter 解析器抽象基类。集中 Parser / Language / Query 缓存逻辑。
    /// 子类只需提供 NativeLanguage(每语言一个 Language 实例)和 Language 标识。
    ///
    /// 设计迁移自 CSharpAstParser(Phase 19 单语言版本),关键点:
    ///   - Language ctor 必须双参:`new Language(library, function)`
    ///     单参会抛 LanguageNotFound —— TreeSitter.DotNet 1.3.0 单参走的 query path 不同,
    ///     会自动拼 dll 名但找错导出函数。后续语言子类要照此格式传双参。
    ///   - Parser 实例非线程安全(tree-sitter 文档明确:一个 Parser 同时只能跑一个 Parse)
    ///     做法:每次 Parse 都 new Parser()(一次 Parse <30ms,new 一两次没压力)
    ///   - Query 缓存 thread-safe(ConcurrentDictionary)
    ///   - Query cache key 用 (LanguageKind, sExpression) 元组,避免跨语言相同 S-expression 复用错 Query
    ///     (虽然每语言有独立 Language 实例,但缓存表是 static 跨语言共享)
    /// </summary>
    internal abstract class LanguageParserBase : ILanguageParser
    {
        // 跨语言共享的 Query 缓存。key 含 LanguageKind 防止
        // "(class_declaration name: (identifier) @cls)" 在 C# 和别的语言里语义不同时被误用
        private static readonly ConcurrentDictionary<(LanguageKind, string), Query> QueryCache = new();

        /// <summary>该 parser 支持的语言标识。子类 override 返回常量。</summary>
        public abstract LanguageKind Language { get; }

        /// <summary>
        /// 该语言的 tree-sitter Language 实例。
        /// 子类必须双参 ctor:`new Language("tree-sitter-c-sharp", "tree_sitter_c_sharp")`
        /// (library 名 + native 导出函数名)
        /// </summary>
        protected abstract Language NativeLanguage { get; }

        /// <summary>
        /// 解析源码为 tree-sitter Tree。
        /// 每次调用 new Parser()(thread-safe per-call,内部 Parse 串行)
        /// </summary>
        public Tree Parse(string sourceCode)
        {
            if (sourceCode is null)
            {
                throw new ArgumentNullException(nameof(sourceCode));
            }
            var parser = new Parser(NativeLanguage);
            try
            {
                // tree-sitter native 吃 UTF-8 byte;Source 给 string 时内部会做一次 Encoding 转换
                //   Source 是 ctor string 重载(我们这里就用这条 —— 简单)
                var tree = parser.Parse(sourceCode);
                // Parser 立即释放 —— Tree 持有 native 状态,独立存活
                parser.Dispose();
                return tree ?? throw new InvalidOperationException("tree-sitter Parse returned null");
            }
            catch
            {
                parser.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 拿到一个 S-expression 对应的 Query(命中缓存或新编译)。
        /// 命中:ConcurrentDictionary.TryGetValue 一次哈希 + 等价比较,无锁
        /// 不命中:Language.CreateQuery 编译,放进缓存
        /// </summary>
        public Query GetOrCreateQuery(string sExpression)
        {
            if (string.IsNullOrEmpty(sExpression))
            {
                throw new ArgumentException("S-expression must not be empty.", nameof(sExpression));
            }
            return QueryCache.GetOrAdd(
                (Language, sExpression),
                _ => NativeLanguage.CreateQuery(sExpression));
        }

        /// <summary>
        /// 拿 node 在源文件里的整段文本(包含声明 + body)。
        /// tree-sitter Node.Text 本身就支持,不需要手动按 byte 切
        /// </summary>
        public static string GetNodeText(Node node)
        {
            return node.Text ?? string.Empty;
        }
    }
}
