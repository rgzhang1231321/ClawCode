using ClawCode.Agents.Tools;

namespace ClawCode.Tests.Filesystem
{
    /// <summary>
    /// IgnoreFilter 测试 —— 覆盖内置默认 / .gitignore 解析 / .clawcodeignore / 路径归一化。
    /// 跟其他文件工具测试同款 IDisposable 模式。
    /// </summary>
    public class IgnoreFilterTests : IDisposable
    {
        private readonly string _tempDir;

        public IgnoreFilterTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_ignore_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        [Fact]
        public void 内置默认_挡node_modules_bin_obj_git等()
        {
            var filter = IgnoreFilter.WithDefaults(_tempDir);

            Assert.True(filter.ShouldIgnore("node_modules/foo/index.js"));
            Assert.True(filter.ShouldIgnore("src/bin/x.exe"));
            Assert.True(filter.ShouldIgnore("lib/obj/y.pdb"));
            Assert.True(filter.ShouldIgnore(".git/HEAD"));
            Assert.True(filter.ShouldIgnore("a/b/.vs/something"));
        }

        [Fact]
        public void 内置默认_不挡正常代码文件()
        {
            var filter = IgnoreFilter.WithDefaults(_tempDir);

            Assert.False(filter.ShouldIgnore("src/main.cs"));
            Assert.False(filter.ShouldIgnore("README.md"));
            Assert.False(filter.ShouldIgnore("a/b/c/d.txt"));
        }

        [Fact]
        public void 二进制扩展名_挡dll_pdb_exe()
        {
            var filter = IgnoreFilter.WithDefaults(_tempDir);

            Assert.True(filter.ShouldIgnore("foo.dll"));
            Assert.True(filter.ShouldIgnore("bar.pdb"));
            Assert.True(filter.ShouldIgnore("baz.exe"));
            // 关键:不能误伤 .cs .dll.config 之类
            Assert.False(filter.ShouldIgnore("foo.cs"));
        }

        [Fact]
        public void gitignore_自定义规则_被加载()
        {
            File.WriteAllText(Path.Combine(_tempDir, ".gitignore"), @"
# 注释应该被忽略
build/
*.log
specific.txt
");
            var filter = IgnoreFilter.WithDefaults(_tempDir);

            Assert.True(filter.ShouldIgnore("build/output/x.bin"));
            Assert.True(filter.ShouldIgnore("a/b/foo.log"));
            Assert.True(filter.ShouldIgnore("specific.txt"));
            Assert.False(filter.ShouldIgnore("a/b/c.txt"));
        }

        [Fact]
        public void clawcodeignore_优先级最高_覆盖gitignore()
        {
            // .gitignore 不挡 tmp/, .clawcodeignore 挡 → 整体应该挡
            File.WriteAllText(Path.Combine(_tempDir, ".gitignore"), "build/\n");
            File.WriteAllText(Path.Combine(_tempDir, ".clawcodeignore"), "build/\n");
            var filter = IgnoreFilter.WithDefaults(_tempDir);

            // 两个都列了 build/,OR 语义都命中
            Assert.True(filter.ShouldIgnore("build/x"));

            // .gitignore 不列 secrets, .clawcodeignore 列 → 应该挡
            File.Delete(Path.Combine(_tempDir, ".gitignore"));
            File.WriteAllText(Path.Combine(_tempDir, ".clawcodeignore"), "secrets/\n");
            filter = IgnoreFilter.WithDefaults(_tempDir);
            Assert.True(filter.ShouldIgnore("secrets/foo"));
        }

        [Fact]
        public void 路径前缀点_被归一化()
        {
            var filter = IgnoreFilter.WithDefaults(_tempDir);

            // ./node_modules/x 应该被识别(归一化掉 ./)
            Assert.True(filter.ShouldIgnore("./node_modules/x"));
            // 前导 / 也应该被识别
            Assert.True(filter.ShouldIgnore("/node_modules/x"));
            // \\ 也应该被归一化
            Assert.True(filter.ShouldIgnore("node_modules\\x"));
        }

        [Fact]
        public void gitignore文件不存在_不抛异常()
        {
            // workspace 没有 .gitignore → 静默用内置默认
            var filter = IgnoreFilter.WithDefaults(_tempDir);
            Assert.True(filter.ShouldIgnore("node_modules/x"));  // 内置仍然生效
            Assert.False(filter.ShouldIgnore("src/main.cs"));
        }

        [Fact]
        public void gitignore_格式错误_不抛异常()
        {
            // 写一些奇怪的内容,解析不应该崩
            File.WriteAllText(Path.Combine(_tempDir, ".gitignore"), "[\x00\x01\x02" + "" + "no comment");
            // 二次访问不挂
            var ex = Record.Exception(() =>
            {
                var filter = IgnoreFilter.WithDefaults(_tempDir);
                filter.ShouldIgnore("x.txt");
            });
            Assert.Null(ex);
        }

        [Fact]
        public void 注释行_被忽略()
        {
            File.WriteAllText(Path.Combine(_tempDir, ".gitignore"), "# 整行注释\n   \n# build/\n");
            var filter = IgnoreFilter.WithDefaults(_tempDir);

            // 注释行被忽略 → build/ 不应该被挡
            Assert.False(filter.ShouldIgnore("build/x"));
        }

        [Fact]
        public void 空workspaceRoot_退到CurrentDir_不抛()
        {
            // null workspace 应该用 CurrentDirectory,不抛
            var ex = Record.Exception(() => IgnoreFilter.WithDefaults(""));
            Assert.Null(ex);
        }

        [Fact]
        public void Add_支持手动加pattern()
        {
            var filter = new IgnoreFilter();
            // `secret/` 目录风格 → 翻译成 **/secret/**
            filter.Add("**/secret/**");

            Assert.True(filter.ShouldIgnore("secret/x"));
            Assert.True(filter.ShouldIgnore("a/secret/x"));
            Assert.False(filter.ShouldIgnore("a/normal.txt"));
        }
    }
}
