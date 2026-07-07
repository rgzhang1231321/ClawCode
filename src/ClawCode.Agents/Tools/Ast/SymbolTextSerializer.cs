using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// 统一 Symbol 序列化器。所有语言的 Symbol 列表都走这一份代码,产出给 LLM 看的文本。
    /// Phase 2 引入,替代 ExploreTool 里散落的 StringBuilder 拼接。
    ///
    /// 4 个序列化模式 + 1 个截断方法:
    ///   - SerializeOutline  outline action:顶层 Symbol + 缩进 Children
    ///   - SerializeClass    class action:单 Symbol 详情 + 成员列表
    ///   - SerializeFunction function action:body 文本(由 extractor 提供,带 --- L{start}-{end} --- 头)
    ///   - SerializeReferences references action:(line, context) 列表
    ///   - Truncate          5KB 截断(对齐 ReadFileTool 风格,带 [Truncated: ...] footer)
    ///
    /// 设计原则:
    ///   - 序列化器是 stateless(纯函数),线程安全
    ///   - 不依赖 tree-sitter(Symbol 已经是纯数据)
    ///   - 输出格式跟原 ExploreTool 行为等价(语义不变,细节可微调)
    /// </summary>
    internal static class SymbolTextSerializer
    {
        /// <summary>
        /// 单 action 输出上限 —— 防 LLM 一次调用撑爆 context
        ///   5KB ≈ 1000 个 token,够看 50 个 method 名字或 1 个长方法体
        ///   超出截断加 footer(跟 ReadFile 风格一致,LLM 已知)
        /// </summary>
        public const int MaxOutputBytes = 5_000;

        // ===================================================================
        // outline:列文件骨架
        //   格式:
        ///     File: {path} (outline, {N} entries)
        ///     L{line}: {kind} {name} ({lang}) [{file}]
        ///       L{line}: {kind} {name}
        ///       ...
        ///   顶层 Symbol 带 language + file 标识;Children 缩进 2 空格不带(继承父节点语言)
        /// </summary>
        public static string SerializeOutline(string path, IReadOnlyList<Symbol> symbols)
        {
            if (symbols is null || symbols.Count == 0)
            {
                return $"File: {path} (no top-level types or members found)";
            }
            var sb = new StringBuilder();
            sb.AppendLine($"File: {path} (outline, {symbols.Count} entries)");
            foreach (var s in symbols)
            {
                sb.Append("L").Append(s.LineStart).Append(": ")
                  .Append(s.Kind).Append(' ').Append(s.Name)
                  .Append(" (").Append(LanguageLabel(s.Language)).Append(')')
                  .Append(" [").Append(s.File).Append(']').AppendLine();
                foreach (var c in s.Children)
                {
                    sb.Append("  L").Append(c.LineStart).Append(": ")
                      .Append(c.Kind).Append(' ').Append(c.Name).AppendLine();
                }
            }
            return sb.ToString();
        }

        // ===================================================================
        // class:列指定类的成员
        //   格式:
        ///     File: {path} (class: {symbol})
        ///     --- class {symbol} (L{lineStart}) ---
        ///     L{line}: {kind} {name}
        ///     ...
        ///   classSymbol 为 null → 返回 "Class '{symbol}' not found in {path}."
        /// </summary>
        public static string SerializeClass(string path, string symbolName, Symbol? classSymbol)
        {
            if (classSymbol is null)
            {
                return $"Class '{symbolName}' not found in {path}.";
            }
            var sb = new StringBuilder();
            sb.AppendLine($"File: {path} (class: {symbolName})");
            sb.AppendLine($"--- class {symbolName} (L{classSymbol.LineStart}) ---");
            if (classSymbol.Children.Count == 0)
            {
                sb.AppendLine("(no members found)");
            }
            else
            {
                foreach (var m in classSymbol.Children)
                {
                    sb.Append("L").Append(m.LineStart).Append(": ")
                      .Append(m.Kind).Append(' ').Append(m.Name).AppendLine();
                }
            }
            return sb.ToString();
        }

        // ===================================================================
        // function:拉指定方法的整段 body
        ///   body 是 extractor 产出的格式化字符串,已经包含 --- L{start}-{end} --- 头 + body 文本
        ///   body 为 null → 返回 "Method '{symbolName}' not found in {path}."
        /// </summary>
        public static string SerializeFunction(string path, string symbolName, string? body)
        {
            if (string.IsNullOrEmpty(body))
            {
                return $"Method '{symbolName}' not found in {path}.";
            }
            var sb = new StringBuilder();
            sb.AppendLine($"File: {path} (function: {symbolName})");
            // body 已经包含 --- L{start}-{end} --- 头 + 源码文本,直接追加
            sb.Append(body);
            return sb.ToString();
        }

        // ===================================================================
        // references:列 identifier 在文件内的出现位置
        ///   格式:
        ///     File: {path} (references: '{symbol}')
        ///     ({count} line(s) with references)
        ///     L{line}: {context}
        ///     ...
        ///   空列表 → 返回 "No references to '{symbol}' found in {path}."
        /// </summary>
        public static string SerializeReferences(
            string path,
            string symbolName,
            IReadOnlyList<(int Line, string Context)> refs)
        {
            if (refs is null || refs.Count == 0)
            {
                return $"No references to '{symbolName}' found in {path}.";
            }
            var sb = new StringBuilder();
            sb.AppendLine($"File: {path} (references: '{symbolName}')");
            sb.AppendLine($"({refs.Count} line(s) with references)");
            foreach (var r in refs)
            {
                sb.Append("L").Append(r.Line).Append(": ").AppendLine(r.Context);
            }
            return sb.ToString();
        }

        // ===================================================================
        // 5KB 截断(对齐 ReadFileTool 风格)
        ///   超过 maxBytes 时按字节截,修尾不切 high surrogate,加 [Truncated: ...] footer
        ///   简化版:explore 输出 ASCII 偏多,surrogate pair 极少(严格 surrogate-safe 见 OutputTruncator)
        /// </summary>
        public static string Truncate(string content, int maxBytes = MaxOutputBytes)
        {
            if (string.IsNullOrEmpty(content)) return content;
            if (Encoding.UTF8.GetByteCount(content) <= maxBytes) return content;
            var bytes = Encoding.UTF8.GetBytes(content);
            var truncated = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, maxBytes));
            // 修尾巴:别切在 high surrogate
            while (truncated.Length > 0 && char.IsHighSurrogate(truncated[^1]))
            {
                truncated = truncated[..^1];
            }
            truncated += $"\n[Truncated: explore output exceeded 5KB. " +
                         "Use ReadFile with offset/limit for raw content, or narrow the symbol.]";
            return truncated;
        }

        /// <summary>
        /// LanguageKind → 给 LLM 看的语言标签(如 "C#" / "TypeScript" / "C++")。
        /// 跟 Symbol.Language 字段一起输出,让 LLM 区分多语言混合场景。
        /// </summary>
        private static string LanguageLabel(LanguageKind lang) => lang switch
        {
            LanguageKind.CSharp => "C#",
            LanguageKind.TypeScript => "TypeScript",
            LanguageKind.Tsx => "TSX",
            LanguageKind.JavaScript => "JavaScript",
            LanguageKind.Python => "Python",
            LanguageKind.Go => "Go",
            LanguageKind.Java => "Java",
            LanguageKind.Rust => "Rust",
            LanguageKind.C => "C",
            LanguageKind.Cpp => "C++",
            _ => lang.ToString(),
        };
    }
}
