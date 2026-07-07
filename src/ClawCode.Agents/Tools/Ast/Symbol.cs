using System;

namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// ClawCode 统一符号模型。所有语言的 tree-sitter AST 都翻译成这个结构再给 LLM。
    /// 字段语义:
    ///   Kind      — 原生类型名(不映射,是 record 就写 "record",是 struct 就写 "struct",是 trait 就写 "trait")
    ///               常见值见 SymbolKinds 常量类,但允许语言自由扩展(如 Solidity 的 "contract")
    ///   Language  — 所属语言,序列化时跟 Kind 一起输出(如 "record (C#)" / "trait (Rust)" / "struct (Go)")
    ///   Name      — 简单名(不含 namespace/包前缀)
    ///   File      — 工作区相对路径
    ///   LineStart / LineEnd — 1-based,包含声明头到 body 结束
    ///   Signature — 单行字符串(返回类型 + 名字 + 参数列表,含 where clause / lifetime 等完整信息)
    ///   Children  — 嵌套符号(类内方法/字段;空集合表示无子节点)
    ///
    /// 设计约束:
    ///   - Kind 必须是 string,不能改成 enum(用户明确要求 —— 不同语言类型名不通用)
    ///   - 不持有 tree-sitter Node 引用(Symbol 是纯数据,Node 是 native 资源会被释放)
    /// </summary>
    internal sealed record Symbol(
        string Kind,
        LanguageKind Language,
        string Name,
        string File,
        int LineStart,
        int LineEnd,
        string Signature,
        IReadOnlyList<Symbol> Children)
    {
        /// <summary>
        /// 空 Symbol 占位(Phase 2 起 FindSymbol 找不到时返回)。
        /// 字段全部默认值,Children 是空数组不是 null。
        /// </summary>
        public static Symbol Empty { get; } = new(
            Kind: string.Empty,
            Language: LanguageKind.CSharp,
            Name: string.Empty,
            File: string.Empty,
            LineStart: 0,
            LineEnd: 0,
            Signature: string.Empty,
            Children: Array.Empty<Symbol>());
    }
}
