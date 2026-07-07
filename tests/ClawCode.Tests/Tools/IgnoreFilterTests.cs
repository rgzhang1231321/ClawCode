using ClawCode.Agents.Tools;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// IgnoreFilter 测试 —— 覆盖 .NET / Node / Python / Rust / Go / Java / Ruby /
    /// Elixir / C++ / 通用 VCS-IDE-OS 等各语言产物的 ignore 行为。
    /// 背景:ClawCode 是多语言 agent(不是 .NET-only),工具不能假设 workspace
    ///   是哪类项目 —— BuiltinPatterns 必须覆盖全语言生态。
    /// </summary>
    public class IgnoreFilterTests : IDisposable
    {
        private readonly string _tempDir;

        public IgnoreFilterTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "clawcode_ignore_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        // —— 1. 默认 filter 走 .gitignore-style:构造不传 root 时仍然给内置默认 ——
        [Fact]
        public void 默认filter_不传workspaceRoot_内置默认仍生效()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("bin/Debug/foo.dll"));
            Assert.True(f.ShouldIgnore("node_modules/x/index.js"));
            Assert.False(f.ShouldIgnore("src/Program.cs"));
        }

        // —— 2. .NET bin/obj + 编译产物 ——
        [Fact]
        public void Dotnet_bin_obj被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("src/ClawCode/bin/Debug/net10.0/foo.dll"));
            Assert.True(f.ShouldIgnore("src/ClawCode/obj/Debug/Bar.cs"));
            // 顶层 bin / obj 也算(我们的 BuiltinPatterns 是 **/bin/**,命中 src/ClawCode/bin/)
            Assert.True(f.ShouldIgnore("bin/foo.dll"));
            Assert.True(f.ShouldIgnore("obj/Bar.cs"));
        }

        [Fact]
        public void Dotnet_二进制产物被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("libs/foo.dll"));
            Assert.True(f.ShouldIgnore("libs/foo.pdb"));
            Assert.True(f.ShouldIgnore("libs/foo.exe"));
            Assert.True(f.ShouldIgnore("libs/ClawCode.Core.dll"));
        }

        // —— 3. Node / TS 产物 ——
        [Fact]
        public void Node_modules_next_nuxt被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("frontend/node_modules/react/index.js"));
            Assert.True(f.ShouldIgnore("web/.next/cache/webpack/client.js"));
            Assert.True(f.ShouldIgnore("web/.nuxt/dist/server.js"));
            Assert.True(f.ShouldIgnore("repo/.cache/babel.json"));
        }

        // —— 4. Python ——
        [Fact]
        public void Python_pycache_venv_被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("src/utils/__pycache__/foo.cpython-310.pyc"));
            Assert.True(f.ShouldIgnore("tests/.pytest_cache/v/cache/lastfailed"));
            Assert.True(f.ShouldIgnore("pkg/.mypy_cache/foo.data.json"));
            Assert.True(f.ShouldIgnore(".venv/lib/python3.10/site-packages/x.py"));
            Assert.True(f.ShouldIgnore("venv/bin/python"));
            Assert.True(f.ShouldIgnore("module/foo.egg-info/PKG-INFO"));
        }

        // —— 5. Rust target/ ——
        [Fact]
        public void Rust_target被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("target/debug/deps/foo.rlib"));
            Assert.True(f.ShouldIgnore("crates/parser/target/release/libparser.a"));
        }

        // —— 6. Go vendor/ ——
        [Fact]
        public void Go_vendor被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("vendor/github.com/foo/bar.go"));
        }

        // —— 7. Java / Kotlin build + gradle ——
        [Fact]
        public void Java_build_gradle被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("build/classes/java/main/Foo.class"));
            Assert.True(f.ShouldIgnore("out/production/app/Foo.class"));
            Assert.True(f.ShouldIgnore(".gradle/8.5/dependencies-accessors/foo"));
            Assert.True(f.ShouldIgnore("lib/foo.jar"));
            Assert.True(f.ShouldIgnore("lib/foo.war"));
        }

        // —— 8. Ruby vendor/bundle / .bundle / tmp / log ——
        [Fact]
        public void Ruby_vendor_bundle_log被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("vendor/bundle/ruby/3.2.0/gems/foo.gemspec"));
            Assert.True(f.ShouldIgnore(".bundle/config"));
            Assert.True(f.ShouldIgnore("tmp/cache/xxx"));
            Assert.True(f.ShouldIgnore("log/development.log"));
        }

        // —— 9. Elixir / Erlang ——
        [Fact]
        public void Elixir_build_deps_beam被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("_build/dev/lib/foo/ebin/foo.app"));
            Assert.True(f.ShouldIgnore("deps/phoenix/ebin/phoenix.app"));
            Assert.True(f.ShouldIgnore("rel/myapp/lib/foo-1.0.0/priv/foo.beam"));
        }

        // —— 10. C/C++ CMakeFiles / cmake-build-* ——
        [Fact]
        public void Cpp_cmake被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore("CMakeFiles/foo.dir/main.cpp.o"));
            Assert.True(f.ShouldIgnore("cmake-build-debug/CMakeFiles/abc"));
            Assert.True(f.ShouldIgnore("build/libfoo.so"));
            Assert.True(f.ShouldIgnore("dist/libfoo.dylib"));
        }

        // —— 11. 通用 VCS / IDE / OS 杂项 ——
        [Fact]
        public void 通用VCS_IDE_OS杂项被忽略()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore(".git/objects/abc/123456"));
            Assert.True(f.ShouldIgnore(".hg/store/data/foo"));
            Assert.True(f.ShouldIgnore(".vs/ClawCode/DesignTimeBuild.log"));
            Assert.True(f.ShouldIgnore(".idea/workspace.xml"));
            Assert.True(f.ShouldIgnore(".vscode/launch.json"));
            Assert.True(f.ShouldIgnore(".DS_Store"));
            Assert.True(f.ShouldIgnore("photos/Thumbs.db"));
        }

        // —— 12. 源码不该被误伤(negative 关键 sanity 测试)——
        [Fact]
        public void 源码文件_不命中ignore()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.False(f.ShouldIgnore("src/Program.cs"));
            Assert.False(f.ShouldIgnore("frontend/src/App.tsx"));
            Assert.False(f.ShouldIgnore("backend/main.go"));
            Assert.False(f.ShouldIgnore("crates/parser/src/lib.rs"));
            Assert.False(f.ShouldIgnore("src/utils.ts"));
            Assert.False(f.ShouldIgnore("app/Main.java"));
            Assert.False(f.ShouldIgnore("lib/foo.ex"));
            Assert.False(f.ShouldIgnore("src/bar.py"));
        }

        // —— 13. .gitignore 集成:workspace 内有 .gitignore,加载后生效 ——
        [Fact]
        public void 项目gitignore被加载_生效()
        {
            // 写一个 .gitignore 标 secret.local / logs/*.log 忽略
            File.WriteAllText(Path.Combine(_tempDir, ".gitignore"),
                "secret.local\nlogs/\n*.generated.cs\n");
            var f = IgnoreFilter.WithDefaults(_tempDir);

            Assert.True(f.ShouldIgnore("secret.local"));
            Assert.True(f.ShouldIgnore("logs/app.log"));
            Assert.True(f.ShouldIgnore("src/Generated/Foo.generated.cs"));
        }

        // —— 14. .clawcodeignore 加载 ——
        [Fact]
        public void clawcodeignore被加载_生效()
        {
            File.WriteAllText(Path.Combine(_tempDir, ".clawcodeignore"),
                "experimental/\n*.tmp\n");
            var f = IgnoreFilter.WithDefaults(_tempDir);

            Assert.True(f.ShouldIgnore("experimental/foo.cs"));
            Assert.True(f.ShouldIgnore("data/notes.tmp"));
        }

        // —— 15. 不存在的 .gitignore 不抛 ——
        [Fact]
        public void 无gitignore_不抛()
        {
            var f = IgnoreFilter.WithDefaults(_tempDir);
            Assert.False(f.ShouldIgnore("src/main.cs"));
        }

        // —— 16. 空 filter 不过滤 ——
        [Fact]
        public void 空filter_不过滤任何文件()
        {
            var f = new IgnoreFilter();
            Assert.False(f.ShouldIgnore("bin/foo.dll"));
            Assert.False(f.ShouldIgnore("node_modules/x.js"));
            Assert.False(f.ShouldIgnore(""));
        }

        // —— 17. 路径分隔符:Windows \ 和 Linux / 都该命中 ——
        [Fact]
        public void Windows反斜杠路径_走归一化_命中ignore()
        {
            var f = IgnoreFilter.WithDefaults("");
            Assert.True(f.ShouldIgnore(@"src\bin\Debug\foo.dll"));
            Assert.True(f.ShouldIgnore(@"node_modules\react\index.js"));
        }

        // —— 18. Add() 自定义 pattern 生效 ——
        [Fact]
        public void Add自定义pattern_生效()
        {
            var f = new IgnoreFilter();
            f.Add("**/scratch/**");
            Assert.True(f.ShouldIgnore("notes/scratch/ideas.md"));
            Assert.False(f.ShouldIgnore("notes/real.md"));
        }
    }
}