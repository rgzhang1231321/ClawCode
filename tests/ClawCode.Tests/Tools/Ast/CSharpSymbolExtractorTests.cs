using ClawCode.Agents.Tools.Ast;
using TreeSitter;

namespace ClawCode.Tests.Tools.Ast
{
    /// <summary>
    /// CSharpSymbolExtractor 单元测试 —— Phase 2 新增。
    /// 4 个 action 各一个 Fact(outline/class/function/references),
    /// 加上找不到符号的负路径 + Language 标识。
    ///
    /// 不直接测 tree-sitter 内部行为(那是依赖自身的事),只测 SymbolExtractor 的翻译逻辑。
    /// 样例 .cs 内联(跟 ExploreToolTests 风格一致)。
    /// </summary>
    public class CSharpSymbolExtractorTests : IDisposable
    {
        private readonly CSharpAstParser _parser = new();
        private readonly CSharpSymbolExtractor _extractor = new();
        private readonly string _tempDir;
        private readonly string _sampleCs;

        public CSharpSymbolExtractorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_extractor_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _sampleCs = Path.Combine(_tempDir, "Sample.cs");
            File.WriteAllText(_sampleCs, @"
using System;

namespace Demo
{
    public class Greeter
    {
        private string _prefix = ""Hello"";
        public string Prefix { get; set; }

        public string Greet(string name)
        {
            return _prefix + "", "" + name;
        }

        public string ShoutGreet(string name)
        {
            return Greet(name).ToUpper();
        }
    }

    public interface IShape
    {
        double Area();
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
            var source = File.ReadAllText(_sampleCs);
            return _parser.Parse(source);
        }

        [Fact]
        public void Language_是CSharp()
        {
            Assert.Equal(LanguageKind.CSharp, _extractor.Language);
        }

        [Fact]
        public void ExtractSymbols_列出ClassInterface及其成员()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "Sample.cs");

            // 顶层应该有 class Greeter + interface IShape
            var greeter = symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Greeter");
            var ishape = symbols.FirstOrDefault(s => s.Kind == "interface" && s.Name == "IShape");
            Assert.NotNull(greeter);
            Assert.NotNull(ishape);

            // Greeter 的 Children 应该包含 Greet + ShoutGreet + Prefix(field 不查,见 CSharpQueryCatalog)
            Assert.Contains(greeter!.Children, c => c.Kind == "method" && c.Name == "Greet");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "ShoutGreet");
            Assert.Contains(greeter.Children, c => c.Kind == "property" && c.Name == "Prefix");

            // IShape 的 Children 应该包含 Area
            Assert.Contains(ishape!.Children, c => c.Kind == "method" && c.Name == "Area");
        }

        [Fact]
        public void ExtractSymbols_设置Language和File字段()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "Sample.cs");

            Assert.All(symbols, s =>
            {
                Assert.Equal(LanguageKind.CSharp, s.Language);
                Assert.Equal("Sample.cs", s.File);
            });
        }

        [Fact]
        public void ExtractSymbols_LineStart是基于1的()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "Sample.cs");

            var greeter = symbols.First(s => s.Name == "Greeter");
            // Greeter 在第 6 行(public class Greeter)
            Assert.Equal(6, greeter.LineStart);
            // Greeter 结束在第 20 行(class 闭合大括号在那)
            Assert.Equal(20, greeter.LineEnd);
        }

        [Fact]
        public void FindSymbol_找ClassGreeter_带成员()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "Sample.cs", "Greeter", "class");

            Assert.NotNull(symbol);
            Assert.Equal("class", symbol!.Kind);
            Assert.Equal("Greeter", symbol.Name);
            Assert.Equal(LanguageKind.CSharp, symbol.Language);

            // Children 包含 Greet / ShoutGreet / Prefix
            Assert.Contains(symbol.Children, c => c.Name == "Greet");
            Assert.Contains(symbol.Children, c => c.Name == "ShoutGreet");
            Assert.Contains(symbol.Children, c => c.Name == "Prefix");
        }

        [Fact]
        public void FindSymbol_找不到的Class_返Null()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "Sample.cs", "NonexistentClass", "class");
            Assert.Null(symbol);
        }

        [Fact]
        public void GetSymbolBody_找MethodGreet_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "Greet", "method");

            Assert.NotNull(body);
            // body 包含 --- L{start}-{end} --- 头 + 源码
            Assert.Contains("--- L", body!);
            Assert.Contains("public string Greet", body);
            Assert.Contains("return", body);
            Assert.Contains("_prefix", body);
        }

        [Fact]
        public void GetSymbolBody_找不到的Method_返Null()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "NonexistentMethod", "method");
            Assert.Null(body);
        }

        [Fact]
        public void FindReferences_找Prefix_返回出现位置()
        {
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "Prefix");

            // Prefix 出现在 property 声明 + set; get; (set/get 的 identifier 是 Prefix 的引用)
            //   至少有一处(声明那行)
            Assert.NotEmpty(refs);
            // 每个引用都有 (Line, Context)
            Assert.All(refs, r =>
            {
                Assert.True(r.Line > 0);
                Assert.NotNull(r.Context);
            });
        }

        [Fact]
        public void FindReferences_找不到的Symbol_返空列表()
        {
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "DefinitivelyNotInFile");
            Assert.Empty(refs);
        }

        [Fact]
        public void FindReferences_同行去重()
        {
            // 造一个文件:同一行有两个同名 identifier(如 var x = Prefix + Prefix;)
            var dupFile = Path.Combine(_tempDir, "Dup.cs");
            File.WriteAllText(dupFile, @"
class C { public int Prefix { get; set; } void M() { var x = Prefix + Prefix; } }");
            var source = File.ReadAllText(dupFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "Prefix");
            // 同一行去重 —— var x = Prefix + Prefix; 应该只出现一次
            var distinctLines = refs.Select(r => r.Line).Distinct().ToList();
            Assert.Equal(distinctLines.Count, refs.Count);
        }

        [Fact]
        public void FindReferences_上限可配置()
        {
            // 造一个文件,Prefix 出现 N 次(每行一次)
            var manyFile = Path.Combine(_tempDir, "Many.cs");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("class C {");
            sb.AppendLine("    public int Prefix { get; set; }");
            for (var i = 0; i < 300; i++)
            {
                sb.AppendLine($"    void M{i}() {{ var x = Prefix; }}");
            }
            sb.AppendLine("}");
            File.WriteAllText(manyFile, sb.ToString());
            var source = File.ReadAllText(manyFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "Prefix", maxResults: 50);
            Assert.True(refs.Count <= 50);
        }
    }
}
