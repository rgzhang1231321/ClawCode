using ClawCode.Agents.Tools.Ast;
using TreeSitter;

namespace ClawCode.Tests.Tools.Ast
{
    /// <summary>
    /// JavaSymbolExtractor 单元测试 —— Phase 7 新增。
    /// 镜像 <see cref="CSharpSymbolExtractorTests"/> 模式:内联样例 .java + 4 个 action 各一个 Fact + 负路径 + Language 标识。
    /// </summary>
    public class JavaSymbolExtractorTests : IDisposable
    {
        private readonly JavaAstParser _parser = new();
        private readonly JavaSymbolExtractor _extractor = new();
        private readonly string _tempDir;
        private readonly string _sampleJava;

        public JavaSymbolExtractorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_java_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _sampleJava = Path.Combine(_tempDir, "Sample.java");
            File.WriteAllText(_sampleJava, @"
package demo;

interface IShape {
    double area();
}

enum Color {
    RED, GREEN, BLUE;

    public String getName() {
        return name();
    }
}

abstract class Animal {
    public abstract void sound();

    public void breathe() {
        System.out.println(""breathing"");
    }
}

class Greeter extends Animal {
    private String prefix = ""Hello"";

    public String greet(String name) {
        return prefix + "", "" + name;
    }

    @Override
    public void sound() {
        System.out.println(""hello"");
    }
}

class Calculator {
    public static int add(int a, int b) {
        return a + b;
    }
}
");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private Tree ParseSample()
        {
            var source = File.ReadAllText(_sampleJava);
            return _parser.Parse(source);
        }

        [Fact]
        public void Language_是Java()
        {
            Assert.Equal(LanguageKind.Java, _extractor.Language);
        }

        [Fact]
        public void ExtractSymbols_列出5种容器类型()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "Sample.java");

            // 顶层应该有 interface + enum + 2 个 class + 1 个 abstract class
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "interface" && s.Name == "IShape"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "enum" && s.Name == "Color"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Animal"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Greeter"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Calculator"));
        }

        [Fact]
        public void ExtractSymbols_Greeter的Children包含方法()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "Sample.java");

            var greeter = symbols.First(s => s.Name == "Greeter");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "greet");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "sound");
        }

        [Fact]
        public void ExtractSymbols_Color的Children包含EnumConstants()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "Sample.java");

            var color = symbols.First(s => s.Name == "Color");
            // enum constants: RED, GREEN, BLUE
            Assert.Contains(color.Children, c => c.Kind == "enumconst" && c.Name == "RED");
            Assert.Contains(color.Children, c => c.Kind == "enumconst" && c.Name == "GREEN");
            Assert.Contains(color.Children, c => c.Kind == "enumconst" && c.Name == "BLUE");
            // 还有 method getName
            Assert.Contains(color.Children, c => c.Kind == "method" && c.Name == "getName");
        }

        [Fact]
        public void ExtractSymbols_设置Language和File字段()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "Sample.java");

            Assert.All(symbols, s =>
            {
                Assert.Equal(LanguageKind.Java, s.Language);
                Assert.Equal("Sample.java", s.File);
            });
        }

        [Fact]
        public void ExtractSymbols_LineStart是基于1的()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "Sample.java");

            var ishape = symbols.First(s => s.Name == "IShape");
            // 样本文件用 verbatim string,首字符是 \n,所以:
            //   L1=空, L2=package demo;, L3=空, L4=interface IShape {
            Assert.Equal(4, ishape.LineStart);
        }

        [Fact]
        public void FindSymbol_找ClassGreeter_带成员()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "Sample.java", "Greeter", "class");

            Assert.NotNull(symbol);
            Assert.Equal("class", symbol!.Kind);
            Assert.Equal("Greeter", symbol.Name);
            Assert.Equal(LanguageKind.Java, symbol.Language);
            Assert.Contains(symbol.Children, c => c.Name == "greet");
            Assert.Contains(symbol.Children, c => c.Name == "sound");
        }

        [Fact]
        public void FindSymbol_找不到的Class_返Null()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "Sample.java", "NonexistentClass", "class");
            Assert.Null(symbol);
        }

        [Fact]
        public void FindSymbol_找Interface_走Fallback路径()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "Sample.java", "IShape", "interface");

            Assert.NotNull(symbol);
            Assert.Equal("interface", symbol!.Kind);
            Assert.Equal("IShape", symbol.Name);
        }

        [Fact]
        public void GetSymbolBody_找MethodGreet_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "greet", "method");

            Assert.NotNull(body);
            Assert.Contains("--- L", body!);
            Assert.Contains("public String greet", body);
            Assert.Contains("return prefix", body);
        }

        [Fact]
        public void GetSymbolBody_找StaticMethod_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "add", "method");

            Assert.NotNull(body);
            Assert.Contains("public static int add", body!);
            Assert.Contains("return a + b", body);
        }

        [Fact]
        public void GetSymbolBody_找不到的Method_返Null()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "nonexistent", "method");
            Assert.Null(body);
        }

        [Fact]
        public void FindReferences_找Prefix_返回出现位置()
        {
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "prefix");

            // prefix 出现在 field 声明 + greet 内的引用
            Assert.NotEmpty(refs);
            Assert.All(refs, r =>
            {
                Assert.True(r.Line > 0);
                Assert.NotNull(r.Context);
            });
        }

        [Fact]
        public void FindReferences_找类名_返回引用()
        {
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "Greeter");

            // Greeter 出现在:class 声明
            Assert.NotEmpty(refs);
        }

        [Fact]
        public void FindReferences_找不到的Symbol_返空列表()
        {
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "definitelyNotInFile");
            Assert.Empty(refs);
        }

        [Fact]
        public void FindReferences_同行去重()
        {
            var dupFile = Path.Combine(_tempDir, "Dup.java");
            File.WriteAllText(dupFile, @"
class C {
    void m() {
        int foo = 1;
        int bar = foo + foo;
    }
}
");
            var source = File.ReadAllText(dupFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "foo");
            // 同一行去重 —— int bar = foo + foo; 应该只出现一次
            var distinctLines = refs.Select(r => r.Line).Distinct().ToList();
            Assert.Equal(distinctLines.Count, refs.Count);
        }

        [Fact]
        public void FindReferences_上限可配置()
        {
            var manyFile = Path.Combine(_tempDir, "Many.java");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("class C {");
            sb.AppendLine("    void m() {");
            for (var i = 0; i < 300; i++)
            {
                sb.AppendLine($"        int x{i} = foo;");
            }
            sb.AppendLine("    }");
            sb.AppendLine("}");
            File.WriteAllText(manyFile, sb.ToString());
            var source = File.ReadAllText(manyFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "foo", maxResults: 50);
            Assert.True(refs.Count <= 50);
        }
    }
}
