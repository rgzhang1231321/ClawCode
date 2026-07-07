namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// 支持的语言枚举。Phase 1 只搭抽象,只有 CSharp 一个值实际有 parser,
    /// 其余值是占位(Phase 4-10 会逐步加 TypeScript / Python / Go 等)。
    /// </summary>
    internal enum LanguageKind
    {
        CSharp,
        TypeScript,
        Tsx,
        JavaScript,
        Python,
        Go,
        Java,
        Rust,
        C,
        Cpp,
    }
}
