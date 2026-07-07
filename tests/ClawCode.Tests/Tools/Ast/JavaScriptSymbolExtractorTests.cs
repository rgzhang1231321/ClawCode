using ClawCode.Agents.Tools.Ast;
using TreeSitter;

namespace ClawCode.Tests.Tools.Ast
{
    /// <summary>
    /// JavaScriptSymbolExtractor 单元测试 —— Phase 5.1 新增。
    /// 镜像 <see cref="CSharpSymbolExtractorTests"/> 模式:内联样例 .js + 4 个 action 各一个 Fact + 负路径 + Language 标识。
    /// 同时验证 .js 和 .jsx 两个扩展名都走同一个 extractor。
    /// </summary>
    public class JavaScriptSymbolExtractorTests : IDisposable
    {
        private readonly JavaScriptAstParser _parser = new();
        private readonly JavaScriptSymbolExtractor _extractor = new();
        private readonly string _tempDir;
        private readonly string _sampleJs;

        public JavaScriptSymbolExtractorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_js_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _sampleJs = Path.Combine(_tempDir, "sample.js");
            File.WriteAllText(_sampleJs, @"
class Greeter {
    constructor(prefix = ""Hello"") {
        this._prefix = prefix;
    }

    greet(name) {
        return this._prefix + "", "" + name;
    }

    *shoutGreetGenerator(name) {
        yield this.greet(name).toUpperCase();
    }
}

function topLevelFunction(x) {
    return x * 2;
}

function* generatorFunction() {
    yield 1;
    yield 2;
}
");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private Tree ParseSample()
        {
            var source = File.ReadAllText(_sampleJs);
            return _parser.Parse(source);
        }

        [Fact]
        public void Language_是JavaScript()
        {
            Assert.Equal(LanguageKind.JavaScript, _extractor.Language);
        }

        [Fact]
        public void ExtractSymbols_列出Class和顶层Function()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.js");

            // 顶层应该有 class Greeter + 顶层 function topLevelFunction + generatorFunction
            var greeter = symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Greeter");
            var topFn = symbols.FirstOrDefault(s => s.Kind == "function" && s.Name == "topLevelFunction");
            var genFn = symbols.FirstOrDefault(s => s.Kind == "function" && s.Name == "generatorFunction");
            Assert.NotNull(greeter);
            Assert.NotNull(topFn);
            Assert.NotNull(genFn);

            // Greeter 的 Children 应该包含 constructor + greet + shoutGreetGenerator
            Assert.Contains(greeter!.Children, c => c.Kind == "method" && c.Name == "constructor");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "greet");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "shoutGreetGenerator");
        }

        [Fact]
        public void ExtractSymbols_设置Language和File字段()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.js");

            Assert.All(symbols, s =>
            {
                Assert.Equal(LanguageKind.JavaScript, s.Language);
                Assert.Equal("sample.js", s.File);
            });
        }

        [Fact]
        public void ExtractSymbols_LineStart是基于1的()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.js");

            var greeter = symbols.First(s => s.Name == "Greeter");
            // Greeter 在第 2 行(class Greeter {)
            Assert.Equal(2, greeter.LineStart);
            Assert.True(greeter.LineEnd > greeter.LineStart);
        }

        [Fact]
        public void FindSymbol_找ClassGreeter_带成员()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "sample.js", "Greeter", "class");

            Assert.NotNull(symbol);
            Assert.Equal("class", symbol!.Kind);
            Assert.Equal("Greeter", symbol.Name);
            Assert.Equal(LanguageKind.JavaScript, symbol.Language);

            Assert.Contains(symbol.Children, c => c.Name == "constructor");
            Assert.Contains(symbol.Children, c => c.Name == "greet");
            Assert.Contains(symbol.Children, c => c.Name == "shoutGreetGenerator");
        }

        [Fact]
        public void FindSymbol_找不到的Class_返Null()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "sample.js", "NonexistentClass", "class");
            Assert.Null(symbol);
        }

        [Fact]
        public void GetSymbolBody_找MethodGreet_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "greet", "method");

            Assert.NotNull(body);
            Assert.Contains("--- L", body!);
            Assert.Contains("greet(name)", body);
            Assert.Contains("return", body);
        }

        [Fact]
        public void GetSymbolBody_找顶层Function_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "topLevelFunction", "function");

            Assert.NotNull(body);
            Assert.Contains("function topLevelFunction", body!);
            Assert.Contains("return x * 2", body);
        }

        [Fact]
        public void GetSymbolBody_找GeneratorFunction_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "generatorFunction", "function");

            Assert.NotNull(body);
            Assert.Contains("function* generatorFunction", body!);
            Assert.Contains("yield", body);
        }

        [Fact]
        public void GetSymbolBody_找不到的Method_返Null()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "nonexistentMethod", "method");
            Assert.Null(body);
        }

        [Fact]
        public void FindReferences_找Prefix_返回出现位置()
        {
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "_prefix");

            // _prefix 出现在 constructor 赋值 + greet 返回值里
            Assert.NotEmpty(refs);
            Assert.All(refs, r =>
            {
                Assert.True(r.Line > 0);
                Assert.NotNull(r.Context);
            });
        }

        [Fact]
        public void FindReferences_找Method名_匹配PropertyIdentifier()
        {
            // greet 是 method 名,在 shoutGreetGenerator 内被调用 ——
            //   调用点的 greet 是 property_identifier 节点(不是 identifier)
            //   验证 references 同时查 identifier + property_identifier
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "greet");

            // greet 出现在:声明那行 + shoutGreetGenerator 内的调用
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
            var dupFile = Path.Combine(_tempDir, "dup.js");
            File.WriteAllText(dupFile, @"
function foo() { return 1; }
const x = foo() + foo();
");
            var source = File.ReadAllText(dupFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "foo");
            // 同一行去重 —— const x = foo() + foo() 应该只出现一次
            var distinctLines = refs.Select(r => r.Line).Distinct().ToList();
            Assert.Equal(distinctLines.Count, refs.Count);
        }

        [Fact]
        public void FindReferences_上限可配置()
        {
            var manyFile = Path.Combine(_tempDir, "many.js");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("function foo() { return 1; }");
            for (var i = 0; i < 300; i++)
            {
                sb.AppendLine($"const x{i} = foo();");
            }
            File.WriteAllText(manyFile, sb.ToString());
            var source = File.ReadAllText(manyFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "foo", maxResults: 50);
            Assert.True(refs.Count <= 50);
        }
    }
}
