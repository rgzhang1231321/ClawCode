using ClawCode.Agents.Tools.Ast;

namespace ClawCode.Tests.Tools.Ast
{
    /// <summary>
    /// Symbol record 的 Equals / GetHashCode 验证 —— Phase 2 新增。
    /// record 自动生成 Equals/GetHashCode,这里验证:
    ///   1) 同字段值的两个 Symbol 相等
    ///   2) 任一字段不同 → 不相等
    ///   3) GetHashCode 一致(相等的对象 hash 必须相同)
    ///   4) Children 引用相等性(列表内容相等,不是引用相等)
    /// </summary>
    public class SymbolTests
    {
        private static Symbol Make(
            string kind = "class",
            string name = "Foo",
            int lineStart = 1,
            int lineEnd = 10,
            string? file = null,
            string? signature = null,
            IReadOnlyList<Symbol>? children = null)
            => new(
                Kind: kind,
                Language: LanguageKind.CSharp,
                Name: name,
                File: file ?? "Test.cs",
                LineStart: lineStart,
                LineEnd: lineEnd,
                Signature: signature ?? name,
                Children: children ?? Array.Empty<Symbol>());

        [Fact]
        public void Equals_同字段_相等()
        {
            var a = Make();
            var b = Make();
            Assert.Equal(a, b);
            Assert.True(a.Equals(b));
        }

        [Fact]
        public void Equals_不同Kind_不相等()
        {
            var a = Make(kind: "class");
            var b = Make(kind: "interface");
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void Equals_不同Name_不相等()
        {
            var a = Make(name: "Foo");
            var b = Make(name: "Bar");
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void Equals_不同LineStart_不相等()
        {
            var a = Make(lineStart: 1);
            var b = Make(lineStart: 2);
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void Equals_不同File_不相等()
        {
            var a = Make(file: "Foo.cs");
            var b = Make(file: "Bar.cs");
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void Equals_不同Children内容_不相等()
        {
            var childA = new Symbol("method", LanguageKind.CSharp, "Hello", "Test.cs", 1, 5, "Hello", Array.Empty<Symbol>());
            var childB = new Symbol("method", LanguageKind.CSharp, "Goodbye", "Test.cs", 1, 5, "Goodbye", Array.Empty<Symbol>());
            var a = Make(children: new[] { childA });
            var b = Make(children: new[] { childB });
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void Equals_相同Children引用_相等()
        {
            // record 默认对 IReadOnlyList<Symbol> 字段做引用相等比较
            //   —— 同一个 Children 数组实例 → Symbol 相等
            var child = new Symbol("method", LanguageKind.CSharp, "Hello", "Test.cs", 1, 5, "Hello", Array.Empty<Symbol>());
            var children = new[] { child };
            var a = Make(children: children);
            var b = Make(children: children);  // 同一引用
            Assert.Equal(a, b);
        }

        [Fact]
        public void Equals_相同Children内容不同引用_不相等()
        {
            // 这是 record + IReadOnlyList 字段的已知限制:
            //   两个 Children 数组内容相同但实例不同 → Symbol 不等(因为 IReadOnlyList 用引用相等)
            //   如果 Phase 后续需要内容相等,可以 override Equals(目前 ExploreTool 不依赖 Symbol 相等性)
            var childA = new Symbol("method", LanguageKind.CSharp, "Hello", "Test.cs", 1, 5, "Hello", Array.Empty<Symbol>());
            var childB = new Symbol("method", LanguageKind.CSharp, "Hello", "Test.cs", 1, 5, "Hello", Array.Empty<Symbol>());
            var a = Make(children: new[] { childA });
            var b = Make(children: new[] { childB });
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void GetHashCode_同字段_相同()
        {
            var a = Make();
            var b = Make();
            Assert.Equal(a.GetHashCode(), b.GetHashCode());
        }

        [Fact]
        public void Empty_所有字段默认值()
        {
            var e = Symbol.Empty;
            Assert.Equal(string.Empty, e.Kind);
            Assert.Equal(LanguageKind.CSharp, e.Language);
            Assert.Equal(string.Empty, e.Name);
            Assert.Equal(string.Empty, e.File);
            Assert.Equal(0, e.LineStart);
            Assert.Equal(0, e.LineEnd);
            Assert.Equal(string.Empty, e.Signature);
            Assert.NotNull(e.Children);
            Assert.Empty(e.Children);
        }

        [Fact]
        public void Empty_不是null_Children()
        {
            var e = Symbol.Empty;
            Assert.NotNull(e.Children);
        }
    }
}
