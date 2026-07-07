using ClawCode.Agents.Tools;
using ClawCode.Tests.TestHelpers;
using System.Text;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// ExploreTool 测试 —— Phase 19。
    /// 覆盖 4 个 action 路径:
    ///   - outline:列文件骨架
    ///   - class:列指定类成员
    ///   - function:拉指定方法体
    ///   - references:找 identifier 出现位置
    /// 加上错误路径(FileNotFound / InvalidAction / 5KB 截断)
    /// 不直接测 tree-sitter 内部行为(那是依赖自身的事),只测我们的包装
    /// </summary>
    public class ExploreToolTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _sampleCs;

        public ExploreToolTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_explore_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _sampleCs = Path.Combine(_tempDir, "Sample.cs");
            // 故意用 .cs 后缀,且包含类/方法/属性/字段,跑 outline/class/function/references 都有的元素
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

        [Fact]
        public async Task Explore_Outline_列出类接口方法属性()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("outline", _sampleCs);

            // 关键骨架:Greeter 类 + IShape 接口 + Greet/ShoutGreet 方法 + Prefix 属性
            //   不测行号(tree-sitter 版本不同可能微调),只测名字 + kind 标识
            Assert.Contains("Greeter", result);
            Assert.Contains("IShape", result);
            Assert.Contains("Greet", result);
            Assert.Contains("ShoutGreet", result);
            Assert.Contains("Prefix", result);
            Assert.Contains("class", result);
            Assert.Contains("interface", result);
            Assert.Contains("method", result);
        }

        [Fact]
        public async Task Explore_Class_Greeter_列出其所有方法属性()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("class", _sampleCs, "Greeter");

            // 应该列出 Greeter 的所有成员(method + property,field 故意不查 —— 见 CSharpQueryCatalog 注释)
            Assert.Contains("Greet", result);
            Assert.Contains("ShoutGreet", result);
            Assert.Contains("Prefix", result);
        }

        [Fact]
        public async Task Explore_Class_找不到的类_返错误()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("class", _sampleCs, "NonexistentClass");

            Assert.Contains("not found", result);
            Assert.Contains("NonexistentClass", result);
        }

        [Fact]
        public async Task Explore_Function_Greet_返回方法体范围()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("function", _sampleCs, "Greet");

            // 方法体范围标记 L{start}-{end}
            Assert.Matches(@"L\d+-\d+", result);
            // 方法体本身应被读出来(包含 return + 字符串拼接)
            Assert.Contains("return", result);
            Assert.Contains("_prefix", result);
        }

        [Fact]
        public async Task Explore_Function_找不到的方法_返错误()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("function", _sampleCs, "NonexistentMethod");

            Assert.Contains("not found", result);
        }

        [Fact]
        public async Task Explore_References_找Prefix出现位置()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("references", _sampleCs, "Prefix");

            // Prefix 出现位置:属性声明 + Greet 方法里的 _prefix 引用
            //   (Prefix 名字本身 ≥ 1 处)
            Assert.Contains("L", result);
            // 至少找到一个引用
            Assert.DoesNotContain("No references", result);
        }

        [Fact]
        public async Task Explore_References_找不到的symbol_返空消息()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("references", _sampleCs, "DefinitivelyNotInFile");

            Assert.Contains("No references", result);
            Assert.Contains("DefinitivelyNotInFile", result);
        }

        [Fact]
        public async Task Explore_FileNotFound_返错误()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var notExist = Path.Combine(_tempDir, "no-such-file.cs");

            var result = await tool.ExploreAsync("outline", notExist);

            Assert.Contains("[File Not Found]", result);
        }

        [Fact]
        public async Task Explore_InvalidAction_返错误()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("nonsense", _sampleCs);

            Assert.Contains("[Error]", result);
            Assert.Contains("unknown action", result);
        }

        [Fact]
        public async Task Explore_ClassAction_缺symbol_返错误()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("class", _sampleCs, null);

            Assert.Contains("[Error]", result);
            Assert.Contains("requires", result);
        }

        [Fact]
        public async Task Explore_非cs文件_返Unsupported()
        {
            // explore 强限定 .cs 扩展名(其他语言 Phase 19 暂不支持)
            var txtFile = Path.Combine(_tempDir, "readme.txt");
            File.WriteAllText(txtFile, "hello");
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("outline", txtFile);

            Assert.Contains("[Unsupported]", result);
        }

        [Fact]
        public async Task Explore_超过5KB_自动截断()
        {
            // 造一个大 class,outline 输出会爆 5KB
            var bigFile = Path.Combine(_tempDir, "Big.cs");
            var sb = new StringBuilder();
            sb.AppendLine("namespace Big { public class BigClass {");
            for (var i = 0; i < 500; i++)
            {
                sb.AppendLine($"        public void Method{i}() {{ Console.WriteLine({i}); }}");
                sb.AppendLine($"        public int Property{i} {{ get; set; }}");
            }
            sb.AppendLine("    } }");
            File.WriteAllText(bigFile, sb.ToString());

            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("outline", bigFile);

            // 5KB 截断 footer
            Assert.Contains("[Truncated:", result);
            // 字节数应在 5KB 左右(footer 也算)
            Assert.True(Encoding.UTF8.GetByteCount(result) <= 5_500, "5KB 截断后应该不超 5.5KB");
        }

        [Fact]
        public async Task Explore_空白action_返错误()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("", _sampleCs);

            Assert.Contains("[Error]", result);
        }

        [Fact]
        public async Task Explore_空path_返错误()
        {
            var tool = new ExploreTool(workspaceRoot: _tempDir);
            var result = await tool.ExploreAsync("outline", "");

            Assert.Contains("[Error]", result);
        }

        [Fact]
        public async Task Explore_bin目录_返Ignored()
        {
            // ignore filter 跟 ReadFile 同款:bin/ 编译产物跳过
            var binDir = Path.Combine(_tempDir, "bin");
            Directory.CreateDirectory(binDir);
            var binFile = Path.Combine(binDir, "Foo.cs");
            File.WriteAllText(binFile, "class Foo {}");
            var tool = new ExploreTool(workspaceRoot: _tempDir);

            var result = await tool.ExploreAsync("outline", binFile);

            Assert.Contains("[Ignored]", result);
        }
    }
}
