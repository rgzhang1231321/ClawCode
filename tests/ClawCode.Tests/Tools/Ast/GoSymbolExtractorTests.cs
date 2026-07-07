using ClawCode.Agents.Tools.Ast;
using TreeSitter;

namespace ClawCode.Tests.Tools.Ast
{
    /// <summary>
    /// GoSymbolExtractor 单元测试 —— Phase 6 新增。
    /// 镜像 <see cref="CSharpSymbolExtractorTests"/> 模式,但 Go 的 outline 是 2-pass:
    ///   - Pass 1: 收集 type_spec + 散落 function + 所有 method(带 receiver type)
    ///   - Pass 2: 把 method 按 receiver type 分组到对应 struct/interface 的 Children
    /// </summary>
    public class GoSymbolExtractorTests : IDisposable
    {
        private readonly GoAstParser _parser = new();
        private readonly GoSymbolExtractor _extractor = new();
        private readonly string _tempDir;
        private readonly string _sampleGo;

        public GoSymbolExtractorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_go_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _sampleGo = Path.Combine(_tempDir, "sample.go");
            File.WriteAllText(_sampleGo, @"
package demo

type Shape interface {
    Area() float64
}

type Greeter struct {
    prefix string
}

func (g *Greeter) Greet(name string) string {
    return g.prefix + "", "" + name
}

func (g Greeter) ShoutGreet(name string) string {
    return g.Greet(name)
}

func TopLevelFunction(x int) int {
    return x * 2
}

type Point struct {
    X int
    Y int
}

func (p Point) Distance() float64 {
    return 0.0
}

type MyAlias = int
");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private Tree ParseSample()
        {
            var source = File.ReadAllText(_sampleGo);
            return _parser.Parse(source);
        }

        [Fact]
        public void Language_是Go()
        {
            Assert.Equal(LanguageKind.Go, _extractor.Language);
        }

        [Fact]
        public void ExtractSymbols_列出Types和顶层Function()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.go");

            // 顶层应该有:Shape(interface)+ Greeter(struct)+ Point(struct)+ MyAlias(typealias)+ TopLevelFunction(function)
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "interface" && s.Name == "Shape"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "struct" && s.Name == "Greeter"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "struct" && s.Name == "Point"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "typealias" && s.Name == "MyAlias"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "function" && s.Name == "TopLevelFunction"));
        }

        [Fact]
        public void ExtractSymbols_Greeter的Children包含Method()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.go");

            var greeter = symbols.First(s => s.Name == "Greeter");
            // Greeter 有两个 method:Greet(指针 receiver)+ ShoutGreet(值 receiver)
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "Greet");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "ShoutGreet");
        }

        [Fact]
        public void ExtractSymbols_Point的Children包含Distance()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.go");

            var point = symbols.First(s => s.Name == "Point");
            Assert.Contains(point.Children, c => c.Kind == "method" && c.Name == "Distance");
        }

        [Fact]
        public void ExtractSymbols_设置Language和File字段()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.go");

            Assert.All(symbols, s =>
            {
                Assert.Equal(LanguageKind.Go, s.Language);
                Assert.Equal("sample.go", s.File);
            });
        }

        [Fact]
        public void ExtractSymbols_LineStart是基于1的()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.go");

            var shape = symbols.First(s => s.Name == "Shape");
            // 样本首字符 \n,L1 空,L2 package,L3 空,L4 type Shape interface
            Assert.Equal(4, shape.LineStart);
        }

        [Fact]
        public void FindSymbol_找StructGreeter_带Method成员()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "sample.go", "Greeter", "struct");

            Assert.NotNull(symbol);
            Assert.Equal("struct", symbol!.Kind);
            Assert.Equal("Greeter", symbol.Name);
            Assert.Equal(LanguageKind.Go, symbol.Language);
            Assert.Contains(symbol.Children, c => c.Name == "Greet");
            Assert.Contains(symbol.Children, c => c.Name == "ShoutGreet");
        }

        [Fact]
        public void FindSymbol_找InterfaceShape()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "sample.go", "Shape", "interface");

            Assert.NotNull(symbol);
            Assert.Equal("interface", symbol!.Kind);
            Assert.Equal("Shape", symbol.Name);
        }

        [Fact]
        public void FindSymbol_找TypeAlias()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "sample.go", "MyAlias", "typealias");

            Assert.NotNull(symbol);
            Assert.Equal("typealias", symbol!.Kind);
            Assert.Equal("MyAlias", symbol.Name);
        }

        [Fact]
        public void FindSymbol_找不到的Type_返Null()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "sample.go", "NonexistentType", "struct");
            Assert.Null(symbol);
        }

        [Fact]
        public void GetSymbolBody_找MethodGreet_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "Greet", "method");

            Assert.NotNull(body);
            Assert.Contains("--- L", body!);
            Assert.Contains("func (g *Greeter) Greet", body);
            Assert.Contains("return g.prefix", body);
        }

        [Fact]
        public void GetSymbolBody_找顶层Function_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "TopLevelFunction", "function");

            Assert.NotNull(body);
            Assert.Contains("func TopLevelFunction", body!);
            Assert.Contains("return x * 2", body);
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

            // prefix 出现在:struct 字段声明 + Greet 内的引用
            Assert.NotEmpty(refs);
            Assert.All(refs, r =>
            {
                Assert.True(r.Line > 0);
                Assert.NotNull(r.Context);
            });
        }

        [Fact]
        public void FindReferences_找Struct名_匹配TypeIdentifier()
        {
            // Greeter 类型名出现在 receiver 类型位置时是 type_identifier 节点
            //   验证 references 同时查 identifier + type_identifier
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "Greeter");

            // Greeter 出现在:type 声明 + 两个 method 的 receiver
            Assert.NotEmpty(refs);
        }

        [Fact]
        public void FindReferences_找MethodName_匹配FieldIdentifier()
        {
            // Greet 是 method 名,在 ShoutGreet 里被调用 ——
            //   调用点的 Greet 是 field_identifier 节点(因为 g.Greet() 的 Greet 是字段访问)
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "Greet");

            // Greet 出现在:method 声明 + ShoutGreet 内的调用
            Assert.NotEmpty(refs);
        }

        [Fact]
        public void FindReferences_找不到的Symbol_返空列表()
        {
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "DefinitelyNotInFile");
            Assert.Empty(refs);
        }

        [Fact]
        public void FindReferences_同行去重()
        {
            var dupFile = Path.Combine(_tempDir, "dup.go");
            File.WriteAllText(dupFile, @"
package main

func foo() int { return 1 }

var x = foo() + foo()
");
            var source = File.ReadAllText(dupFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "foo");
            // 同一行去重 —— var x = foo() + foo() 应该只出现一次
            var distinctLines = refs.Select(r => r.Line).Distinct().ToList();
            Assert.Equal(distinctLines.Count, refs.Count);
        }

        [Fact]
        public void FindReferences_上限可配置()
        {
            var manyFile = Path.Combine(_tempDir, "many.go");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("package main");
            sb.AppendLine();
            sb.AppendLine("func foo() int { return 1 }");
            for (var i = 0; i < 300; i++)
            {
                sb.AppendLine($"var x{i} = foo()");
            }
            File.WriteAllText(manyFile, sb.ToString());
            var source = File.ReadAllText(manyFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "foo", maxResults: 50);
            Assert.True(refs.Count <= 50);
        }
    }
}
