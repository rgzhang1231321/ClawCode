using ClawCode.Agents.Tools.Ast;
using TreeSitter;

namespace ClawCode.Tests.Tools.Ast
{
    /// <summary>
    /// TypeScript + TSX SymbolExtractor 单元测试 —— Phase 5 新增。
    /// 镜像 <see cref="CSharpSymbolExtractorTests"/> 模式。
    /// 同时验证 .ts 和 .tsx 两个扩展名(走同一个 extractor 类,不同实例)。
    /// </summary>
    public class TypeScriptSymbolExtractorTests : IDisposable
    {
        private readonly TypeScriptAstParser _tsParser = new();
        private readonly TsxAstParser _tsxParser = new();
        private readonly TypeScriptSymbolExtractor _tsExtractor;
        private readonly TypeScriptSymbolExtractor _tsxExtractor;
        private readonly string _tempDir;
        private readonly string _sampleTs;
        private readonly string _sampleTsx;

        public TypeScriptSymbolExtractorTests()
        {
            _tsExtractor = new TypeScriptSymbolExtractor(_tsParser, LanguageKind.TypeScript);
            _tsxExtractor = new TypeScriptSymbolExtractor(_tsxParser, LanguageKind.Tsx);
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_ts_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            _sampleTs = Path.Combine(_tempDir, "sample.ts");
            File.WriteAllText(_sampleTs, @"
interface IShape {
    area(): number;
}

type Point = { x: number; y: number };

enum Color {
    Red,
    Green,
    Blue
}

abstract class Animal {
    abstract sound(): void;

    breathe(): void {
        console.log(""breathing"");
    }
}

class Greeter extends Animal {
    private prefix: string = ""Hello"";

    constructor(prefix: string = ""Hello"") {
        super();
        this.prefix = prefix;
    }

    greet(name: string): string {
        return this.prefix + "", "" + name;
    }

    sound(): void {
        console.log(""hello"");
    }
}

function topLevelFunction(x: number): number {
    return x * 2;
}

function* generatorFunction() {
    yield 1;
    yield 2;
}
");

            _sampleTsx = Path.Combine(_tempDir, "sample.tsx");
            File.WriteAllText(_sampleTsx, @"
interface ButtonProps {
    label: string;
    onClick: () => void;
}

class Button extends React.Component<ButtonProps> {
    render() {
        return <button onClick={this.props.onClick}>{this.props.label}</button>;
    }

    handleClick() {
        this.props.onClick();
    }
}

function App() {
    return <Button label=""Click"" onClick={() => {}} />;
}
");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private Tree ParseTsSample()
        {
            var source = File.ReadAllText(_sampleTs);
            return _tsParser.Parse(source);
        }

        private Tree ParseTsxSample()
        {
            var source = File.ReadAllText(_sampleTsx);
            return _tsxParser.Parse(source);
        }

        // =============================================================
        // TS 测试
        // =============================================================

        [Fact]
        public void Language_是TypeScript()
        {
            Assert.Equal(LanguageKind.TypeScript, _tsExtractor.Language);
        }

        [Fact]
        public void ExtractSymbols_TS_列出所有容器类型()
        {
            using var tree = ParseTsSample();
            var symbols = _tsExtractor.ExtractSymbols(tree, "sample.ts");

            // 顶层应该有 interface + type alias + enum + class + function
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "interface" && s.Name == "IShape"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "typealias" && s.Name == "Point"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "enum" && s.Name == "Color"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Animal"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Greeter"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "function" && s.Name == "topLevelFunction"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "function" && s.Name == "generatorFunction"));
        }

        [Fact]
        public void ExtractSymbols_TS_Greeter的Children包含方法()
        {
            using var tree = ParseTsSample();
            var symbols = _tsExtractor.ExtractSymbols(tree, "sample.ts");

            var greeter = symbols.First(s => s.Name == "Greeter");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "constructor");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "greet");
            Assert.Contains(greeter.Children, c => c.Kind == "method" && c.Name == "sound");
        }

        [Fact]
        public void ExtractSymbols_TS_设置Language字段为TypeScript()
        {
            using var tree = ParseTsSample();
            var symbols = _tsExtractor.ExtractSymbols(tree, "sample.ts");

            Assert.All(symbols, s => Assert.Equal(LanguageKind.TypeScript, s.Language));
        }

        [Fact]
        public void ExtractSymbols_TS_LineStart基于1()
        {
            using var tree = ParseTsSample();
            var symbols = _tsExtractor.ExtractSymbols(tree, "sample.ts");

            var ishape = symbols.First(s => s.Name == "IShape");
            // IShape 在第 2 行(interface IShape {)
            Assert.Equal(2, ishape.LineStart);
        }

        [Fact]
        public void FindSymbol_TS_找ClassGreeter_带成员()
        {
            using var tree = ParseTsSample();
            var symbol = _tsExtractor.FindSymbol(tree, "sample.ts", "Greeter", "class");

            Assert.NotNull(symbol);
            Assert.Equal("class", symbol!.Kind);
            Assert.Equal("Greeter", symbol.Name);
            Assert.Contains(symbol.Children, c => c.Name == "greet");
            Assert.Contains(symbol.Children, c => c.Name == "constructor");
        }

        [Fact]
        public void FindSymbol_TS_找不到的Class_返Null()
        {
            using var tree = ParseTsSample();
            var symbol = _tsExtractor.FindSymbol(tree, "sample.ts", "NonexistentClass", "class");
            Assert.Null(symbol);
        }

        [Fact]
        public void FindSymbol_TS_找Interface_走Fallback路径()
        {
            using var tree = ParseTsSample();
            var symbol = _tsExtractor.FindSymbol(tree, "sample.ts", "IShape", "interface");

            Assert.NotNull(symbol);
            Assert.Equal("interface", symbol!.Kind);
            Assert.Equal("IShape", symbol.Name);
        }

        [Fact]
        public void GetSymbolBody_TS_找MethodGreet_返回方法体()
        {
            using var tree = ParseTsSample();
            var body = _tsExtractor.GetSymbolBody(tree, "greet", "method");

            Assert.NotNull(body);
            Assert.Contains("--- L", body!);
            Assert.Contains("greet(name", body);
            Assert.Contains("return this.prefix", body);
        }

        [Fact]
        public void GetSymbolBody_TS_找顶层Function_返回方法体()
        {
            using var tree = ParseTsSample();
            var body = _tsExtractor.GetSymbolBody(tree, "topLevelFunction", "function");

            Assert.NotNull(body);
            Assert.Contains("function topLevelFunction", body!);
        }

        [Fact]
        public void GetSymbolBody_TS_找GeneratorFunction_返回方法体()
        {
            using var tree = ParseTsSample();
            var body = _tsExtractor.GetSymbolBody(tree, "generatorFunction", "function");

            Assert.NotNull(body);
            Assert.Contains("function* generatorFunction", body!);
        }

        [Fact]
        public void GetSymbolBody_TS_找不到的Method_返Null()
        {
            using var tree = ParseTsSample();
            var body = _tsExtractor.GetSymbolBody(tree, "nonexistent", "method");
            Assert.Null(body);
        }

        [Fact]
        public void FindReferences_TS_找类名_匹配TypeIdentifier()
        {
            // Greeter 类型名出现在类型位置时是 type_identifier 节点
            //   验证 references 同时查 identifier + type_identifier
            using var tree = ParseTsSample();
            var refs = _tsExtractor.FindReferences(tree, "Greeter");

            // Greeter 出现在:class 声明 + (可能)其他位置
            Assert.NotEmpty(refs);
        }

        [Fact]
        public void FindReferences_TS_找不到的Symbol_返空()
        {
            using var tree = ParseTsSample();
            var refs = _tsExtractor.FindReferences(tree, "definitelyNotInFile");
            Assert.Empty(refs);
        }

        // =============================================================
        // TSX 测试(验证 extractor 跟 TSX parser 配合工作)
        // =============================================================

        [Fact]
        public void Language_TSX_是Tsx()
        {
            Assert.Equal(LanguageKind.Tsx, _tsxExtractor.Language);
        }

        [Fact]
        public void ExtractSymbols_TSX_列出Interface和Class()
        {
            using var tree = ParseTsxSample();
            var symbols = _tsxExtractor.ExtractSymbols(tree, "sample.tsx");

            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "interface" && s.Name == "ButtonProps"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "class" && s.Name == "Button"));
            Assert.NotNull(symbols.FirstOrDefault(s => s.Kind == "function" && s.Name == "App"));
        }

        [Fact]
        public void ExtractSymbols_TSX_设置Language字段为Tsx()
        {
            using var tree = ParseTsxSample();
            var symbols = _tsxExtractor.ExtractSymbols(tree, "sample.tsx");

            Assert.All(symbols, s => Assert.Equal(LanguageKind.Tsx, s.Language));
        }

        [Fact]
        public void ExtractSymbols_TSX_Button的Children()
        {
            using var tree = ParseTsxSample();
            var symbols = _tsxExtractor.ExtractSymbols(tree, "sample.tsx");

            var button = symbols.First(s => s.Name == "Button");
            Assert.Contains(button.Children, c => c.Kind == "method" && c.Name == "render");
            Assert.Contains(button.Children, c => c.Kind == "method" && c.Name == "handleClick");
        }

        [Fact]
        public void FindSymbol_TSX_找ClassButton()
        {
            using var tree = ParseTsxSample();
            var symbol = _tsxExtractor.FindSymbol(tree, "sample.tsx", "Button", "class");

            Assert.NotNull(symbol);
            Assert.Equal("Button", symbol!.Name);
            Assert.Contains(symbol.Children, c => c.Name == "render");
        }

        [Fact]
        public void GetSymbolBody_TSX_找MethodRender()
        {
            using var tree = ParseTsxSample();
            var body = _tsxExtractor.GetSymbolBody(tree, "render", "method");

            Assert.NotNull(body);
            Assert.Contains("render()", body!);
        }

        [Fact]
        public void FindReferences_TSX_找Button()
        {
            using var tree = ParseTsxSample();
            var refs = _tsxExtractor.FindReferences(tree, "Button");

            // Button 出现在:class 声明 + App 内的 JSX 标签
            Assert.NotEmpty(refs);
        }
    }
}
