namespace ClawCode.Agents.Tools.Ast
{
    /// <summary>
    /// 已知符号类型常量(参考用,不强制 —— Symbol.Kind 是 string,允许语言自由扩展)。
    /// 不做枚举,因为不同语言的类型名不通用(Rust 的 trait / Go 的 struct / C# 的 record / Java 的 record)。
    /// 新语言如有原生类型(如 Solidity 的 contract),可以加新常量,也可以直接在 Symbol.Kind 里写字符串。
    /// </summary>
    internal static class SymbolKinds
    {
        public const string Class = "class";
        public const string Record = "record";
        public const string Struct = "struct";
        public const string Trait = "trait";
        public const string Interface = "interface";
        public const string Enum = "enum";
        public const string Function = "function";
        public const string Method = "method";
        public const string Property = "property";
        public const string Field = "field";
        public const string Import = "import";
        public const string Module = "module";
        public const string Macro = "macro";
        // Phase 5:TypeScript type alias(`type Foo = { x: number }`)—— TS only
        public const string TypeAlias = "typealias";
        // Phase 7:Java enum constant(`enum Color { RED, GREEN }` 里的 RED/GREEN)
        public const string EnumConstant = "enumconst";
    }
}
