using ClawCode.Agents.Tools.Ast;
using TreeSitter;

namespace ClawCode.Tests.Tools.Ast
{
    /// <summary>
    /// PythonSymbolExtractor 单元测试 —— Phase 4 新增。
    /// 镜像 <see cref="CSharpSymbolExtractorTests"/> 模式:内联样例 .py + 4 个 action 各一个 Fact + 负路径 + Language 标识。
    ///
    /// 不直接测 tree-sitter 内部行为,只测 SymbolExtractor 的翻译逻辑。
    /// </summary>
    public class PythonSymbolExtractorTests : IDisposable
    {
        private readonly PythonAstParser _parser = new();
        private readonly PythonSymbolExtractor _extractor = new();
        private readonly string _tempDir;
        private readonly string _samplePy;

        public PythonSymbolExtractorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_python_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _samplePy = Path.Combine(_tempDir, "sample.py");
            File.WriteAllText(_samplePy, @"
class Greeter:
    _prefix = ""Hello""

    def __init__(self, prefix=""Hello""):
        self._prefix = prefix

    def greet(self, name):
        return self._prefix + "", "" + name

    async def shout_greet(self, name):
        return self.greet(name).upper()


def top_level_function(x):
    return x * 2
");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private Tree ParseSample()
        {
            var source = File.ReadAllText(_samplePy);
            return _parser.Parse(source);
        }

        [Fact]
        public void Language_是Python()
        {
            Assert.Equal(LanguageKind.Python, _extractor.Language);
        }

        [Fact]
        public void ExtractSymbols_列出Class和顶层Function()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.py");

            // 顶层应该有 class Greeter + 顶层 function top_level_function
            var greeter = symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Greeter");
            var topFunc = symbols.FirstOrDefault(s => s.Kind == "function" && s.Name == "top_level_function");
            Assert.NotNull(greeter);
            Assert.NotNull(topFunc);

            // Greeter 的 Children 应该包含 __init__ + greet + shout_greet
            Assert.Contains(greeter!.Children, c => c.Kind == "method" && c.Name == "__init__");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "greet");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "shout_greet");
        }

        [Fact]
        public void ExtractSymbols_设置Language和File字段()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.py");

            Assert.All(symbols, s =>
            {
                Assert.Equal(LanguageKind.Python, s.Language);
                Assert.Equal("sample.py", s.File);
            });
        }

        [Fact]
        public void ExtractSymbols_LineStart是基于1的()
        {
            using var tree = ParseSample();
            var symbols = _extractor.ExtractSymbols(tree, "sample.py");

            var greeter = symbols.First(s => s.Name == "Greeter");
            // Greeter 在第 2 行(class Greeter:)
            Assert.Equal(2, greeter.LineStart);
            // 结束行号 > 开始行号(class 内有方法)
            Assert.True(greeter.LineEnd > greeter.LineStart);
        }

        [Fact]
        public void FindSymbol_找ClassGreeter_带成员()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "sample.py", "Greeter", "class");

            Assert.NotNull(symbol);
            Assert.Equal("class", symbol!.Kind);
            Assert.Equal("Greeter", symbol.Name);
            Assert.Equal(LanguageKind.Python, symbol.Language);

            // Children 包含 __init__ / greet / shout_greet
            Assert.Contains(symbol.Children, c => c.Name == "__init__");
            Assert.Contains(symbol.Children, c => c.Name == "greet");
            Assert.Contains(symbol.Children, c => c.Name == "shout_greet");
        }

        [Fact]
        public void FindSymbol_找不到的Class_返Null()
        {
            using var tree = ParseSample();
            var symbol = _extractor.FindSymbol(tree, "sample.py", "NonexistentClass", "class");
            Assert.Null(symbol);
        }

        [Fact]
        public void GetSymbolBody_找MethodGreet_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "greet", "method");

            Assert.NotNull(body);
            // body 包含 --- L{start}-{end} --- 头 + 源码
            Assert.Contains("--- L", body!);
            Assert.Contains("def greet", body);
            Assert.Contains("return", body);
            Assert.Contains("_prefix", body);
        }

        [Fact]
        public void GetSymbolBody_找顶层Function_返回方法体()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "top_level_function", "function");

            Assert.NotNull(body);
            Assert.Contains("def top_level_function", body!);
            Assert.Contains("return x * 2", body);
        }

        [Fact]
        public void GetSymbolBody_找不到的Method_返Null()
        {
            using var tree = ParseSample();
            var body = _extractor.GetSymbolBody(tree, "nonexistent_method", "method");
            Assert.Null(body);
        }

        [Fact]
        public void FindReferences_找Prefix_返回出现位置()
        {
            using var tree = ParseSample();
            var refs = _extractor.FindReferences(tree, "_prefix");

            // _prefix 出现在类属性赋值 + __init__ 里 + greet 里
            // 至少有一处(声明那行)
            Assert.NotEmpty(refs);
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
            var refs = _extractor.FindReferences(tree, "definitively_not_in_file");
            Assert.Empty(refs);
        }

        [Fact]
        public void FindReferences_同行去重()
        {
            // 造一个文件:同一行有两个同名 identifier
            //   x = foo + foo
            var dupFile = Path.Combine(_tempDir, "dup.py");
            File.WriteAllText(dupFile, @"
def foo():
    return 1

x = foo() + foo()
");
            var source = File.ReadAllText(dupFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "foo");
            // 同一行去重 —— x = foo() + foo() 应该只出现一次
            var distinctLines = refs.Select(r => r.Line).Distinct().ToList();
            Assert.Equal(distinctLines.Count, refs.Count);
        }

        [Fact]
        public void FindReferences_上限可配置()
        {
            // 造一个文件,foo 出现 N 次(每行一次)
            var manyFile = Path.Combine(_tempDir, "many.py");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("def foo():");
            sb.AppendLine("    return 1");
            for (var i = 0; i < 300; i++)
            {
                sb.AppendLine($"x{i} = foo()");
            }
            File.WriteAllText(manyFile, sb.ToString());
            var source = File.ReadAllText(manyFile);
            using var tree = _parser.Parse(source);

            var refs = _extractor.FindReferences(tree, "foo", maxResults: 50);
            Assert.True(refs.Count <= 50);
        }
    }
}
