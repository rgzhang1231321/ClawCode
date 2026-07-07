using ClawCode.Agents.Tools.Ast;
using System.Text;

namespace ClawCode.Tests.Tools.Ast
{
    /// <summary>
    /// SymbolTextSerializer 单元测试 —— Phase 2 新增。
    /// 验证 4 个序列化模式(outline/class/function/references)+ 5KB 截断。
    ///
    /// 不依赖 tree-sitter —— 直接构造 Symbol 列表喂给序列化器,
    ///   这样测试是纯字符串格式断言,跨平台稳定。
    /// </summary>
    public class SymbolTextSerializerTests
    {
        private static Symbol MakeMethod(string name, int line) => new(
            Kind: "method",
            Language: LanguageKind.CSharp,
            Name: name,
            File: "Test.cs",
            LineStart: line,
            LineEnd: line + 4,
            Signature: name,
            Children: Array.Empty<Symbol>());

        private static Symbol MakeClass(string name, int line, IReadOnlyList<Symbol>? children = null) => new(
            Kind: "class",
            Language: LanguageKind.CSharp,
            Name: name,
            File: "Test.cs",
            LineStart: line,
            LineEnd: line + 20,
            Signature: name,
            Children: children ?? Array.Empty<Symbol>());

        // ===================================================================
        // SerializeOutline
        // ===================================================================

        [Fact]
        public void SerializeOutline_空列表_提示无符号()
        {
            var result = SymbolTextSerializer.SerializeOutline("Test.cs", Array.Empty<Symbol>());
            Assert.Contains("Test.cs", result);
            Assert.Contains("no top-level types", result);
        }

        [Fact]
        public void SerializeOutline_null_列表_提示无符号()
        {
            var result = SymbolTextSerializer.SerializeOutline("Test.cs", null!);
            Assert.Contains("no top-level types", result);
        }

        [Fact]
        public void SerializeOutline_带符号_包含Language和File()
        {
            var symbols = new[]
            {
                MakeClass("Greeter", 10),
            };
            var result = SymbolTextSerializer.SerializeOutline("Test.cs", symbols);

            Assert.Contains("Greeter", result);
            Assert.Contains("class", result);
            Assert.Contains("(C#)", result);
            Assert.Contains("[Test.cs]", result);
            Assert.Contains("L10", result);
            Assert.Contains("1 entries", result);
        }

        [Fact]
        public void SerializeOutline_有Children_缩进显示()
        {
            var children = new[]
            {
                MakeMethod("Hello", 11),
                MakeMethod("Goodbye", 15),
            };
            var symbols = new[] { MakeClass("Greeter", 10, children) };
            var result = SymbolTextSerializer.SerializeOutline("Test.cs", symbols);

            // 顶层 Greeter 在 L10
            Assert.Contains("L10: class Greeter", result);
            // 子方法缩进 2 空格
            Assert.Contains("  L11: method Hello", result);
            Assert.Contains("  L15: method Goodbye", result);
        }

        [Fact]
        public void SerializeOutline_多语言LanguageLabel()
        {
            var py = new Symbol("function", LanguageKind.Python, "hello", "main.py", 1, 5, "hello", Array.Empty<Symbol>());
            var result = SymbolTextSerializer.SerializeOutline("main.py", new[] { py });
            Assert.Contains("(Python)", result);
        }

        // ===================================================================
        // SerializeClass
        // ===================================================================

        [Fact]
        public void SerializeClass_null_返回NotFound()
        {
            var result = SymbolTextSerializer.SerializeClass("Test.cs", "Nonexistent", null);
            Assert.Contains("not found", result);
            Assert.Contains("Nonexistent", result);
            Assert.Contains("Test.cs", result);
        }

        [Fact]
        public void SerializeClass_有Symbol_列出成员()
        {
            var children = new[]
            {
                MakeMethod("Greet", 11),
                MakeMethod("ShoutGreet", 16),
            };
            var classSymbol = MakeClass("Greeter", 6, children);

            var result = SymbolTextSerializer.SerializeClass("Test.cs", "Greeter", classSymbol);

            Assert.Contains("class Greeter", result);
            Assert.Contains("L6", result);
            Assert.Contains("L11: method Greet", result);
            Assert.Contains("L16: method ShoutGreet", result);
        }

        [Fact]
        public void SerializeClass_无成员_显示NoMembers()
        {
            var classSymbol = MakeClass("Empty", 6);
            var result = SymbolTextSerializer.SerializeClass("Test.cs", "Empty", classSymbol);

            Assert.Contains("(no members found)", result);
        }

        // ===================================================================
        // SerializeFunction
        // ===================================================================

        [Fact]
        public void SerializeFunction_null_返回NotFound()
        {
            var result = SymbolTextSerializer.SerializeFunction("Test.cs", "Nonexistent", null);
            Assert.Contains("not found", result);
            Assert.Contains("Nonexistent", result);
        }

        [Fact]
        public void SerializeFunction_空字符串_返回NotFound()
        {
            var result = SymbolTextSerializer.SerializeFunction("Test.cs", "Empty", "");
            Assert.Contains("not found", result);
        }

        [Fact]
        public void SerializeFunction_有Body_包含完整Body()
        {
            var body = "--- L11-14 ---\npublic string Greet(string name)\n{\n    return name;\n}\n";
            var result = SymbolTextSerializer.SerializeFunction("Test.cs", "Greet", body);

            Assert.Contains("Greet", result);
            Assert.Contains("--- L11-14 ---", result);
            Assert.Contains("public string Greet", result);
            Assert.Contains("return name", result);
        }

        // ===================================================================
        // SerializeReferences
        // ===================================================================

        [Fact]
        public void SerializeReferences_空列表_返回NotFound()
        {
            var result = SymbolTextSerializer.SerializeReferences("Test.cs", "Nonexistent", Array.Empty<(int, string)>());
            Assert.Contains("No references", result);
            Assert.Contains("Nonexistent", result);
        }

        [Fact]
        public void SerializeReferences_null_列表_返回NotFound()
        {
            var result = SymbolTextSerializer.SerializeReferences("Test.cs", "Nonexistent", null!);
            Assert.Contains("No references", result);
        }

        [Fact]
        public void SerializeReferences_有引用_列出行号和上下文()
        {
            var refs = new[]
            {
                (Line: 9, Context: "public string Prefix { get; set; }"),
                (Line: 13, Context: "var x = Prefix + 1;"),
            };
            var result = SymbolTextSerializer.SerializeReferences("Test.cs", "Prefix", refs);

            Assert.Contains("Prefix", result);
            Assert.Contains("2 line(s)", result);
            Assert.Contains("L9:", result);
            Assert.Contains("L13:", result);
            Assert.Contains("public string Prefix", result);
            Assert.Contains("var x = Prefix", result);
        }

        // ===================================================================
        // Truncate (5KB)
        // ===================================================================

        [Fact]
        public void Truncate_短内容_原样返回()
        {
            var content = "hello world";
            var result = SymbolTextSerializer.Truncate(content);
            Assert.Equal(content, result);
        }

        [Fact]
        public void Truncate_空内容_原样返回()
        {
            var result = SymbolTextSerializer.Truncate("");
            Assert.Equal("", result);
        }

        [Fact]
        public void Truncate_超过5KB_截断加Footer()
        {
            // 造一个 10KB 的内容(ASCII)
            var content = new string('x', 10_000);
            var result = SymbolTextSerializer.Truncate(content);

            Assert.Contains("[Truncated:", result);
            Assert.Contains("5KB", result);
            // 截后字节数应该 ≤ 5.5KB(footer 也算)
            Assert.True(Encoding.UTF8.GetByteCount(result) <= 5_500,
                $"expected ≤ 5.5KB, got {Encoding.UTF8.GetByteCount(result)}");
        }

        [Fact]
        public void Truncate_刚好5KB_不截断()
        {
            // 造一个正好 5000 字节的内容
            var content = new string('x', 5_000);
            var result = SymbolTextSerializer.Truncate(content);
            // 不应包含 footer
            Assert.DoesNotContain("[Truncated:", result);
        }

        [Fact]
        public void Truncate_自定义MaxBytes_生效()
        {
            var content = new string('x', 1_000);
            var result = SymbolTextSerializer.Truncate(content, maxBytes: 500);

            Assert.Contains("[Truncated:", result);
            Assert.True(Encoding.UTF8.GetByteCount(result) <= 700);
        }
    }
}
