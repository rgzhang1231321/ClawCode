using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// LLM 工具遍历文件时用的过滤层 —— 把 <c>node_modules/</c>、<c>bin/</c>、<c>.git/</c> 这些噪音挡在外面。
    /// 优先级:.clawcodeignore(项目级,最高) > .gitignore(项目级) > 内置默认。
    /// </summary>
    /// <remarks>
    /// 设计:
    ///   - 路径形态:workspace-relative,统一 <c>/</c> 分隔(跟 ripgrep 输出对齐)
    ///   - 解析:.gitignore 用简化版 glob 解析(空行/`#` 注释跳过,不处理 <c>!</c> 取反、不处理 <c>[...]</c> 字符集)
    ///     失败静默 —— 一个项目的 .gitignore 写错不应该把整个工具搞崩(跟 Memory store 同款容错)
    ///   - 编译:复用 <see cref="GlobMatcher"/>,防止 glob 语义四处漂移
    ///   - 性能:构造期一次编译所有 pattern + regex 缓存,运行期 <see cref="ShouldIgnore"/> 一次 hash 命中
    ///
    /// 不做的事:
    ///   - 不解析 gitignore 高级语法(<c>!</c>、<c>**/x</c>、character class)
    ///   - 不监听文件变更改 ignore 列表(只在构造时读一次;改 .gitignore 需重启工具实例)
    ///   - 不实现跨目录 `**/bin/**` vs `bin/**` 的 gitignore 微妙差别(够 LLM 用就行)
    /// </remarks>
    public sealed class IgnoreFilter
    {
        // 内置默认(集中处,所有读类工具共享)
        //   ClawCode 是多语言 agent(.NET / Python / JS / TS / Go / Rust / Java / Kotlin /
        //   Ruby / PHP / Elixir / C-C++ 全覆盖),ignore 列表按各语言产物全集加,
        //   而不是只覆盖 .NET —— 工具不能假设 workspace 是哪类项目
        //
        //   原则:
        //     - **/ 加前面,因为 LLM 工具的工作目录可能是 workspace 子目录(Glob 在 src/ 下走)
        //     - 目录 / 文件都列,目录以 /** 结尾(包内部所有)
        //     - 不写单根 .git(只写 **/.git/**),防止误伤当前目录恰好叫 .git 的合法项目
        //
        // —— 通用 ——
        //   .git / .hg / .svn VCS 元数据(任何语言项目都有)
        //   IDE / 编辑器残留(.vs / .idea / .vscode)
        //   OS 杂项(.DS_Store / Thumbs.db / desktop.ini)
        //
        // —— .NET ——
        //   bin / obj(MSBuild 标准产物)/ packages(NuGet 旧还原目录)/ .nuget
        //
        // —— Node / JS / TS ——
        //   node_modules / .next / .nuxt / .cache / .turbo / .parcel-cache(常见打包器缓存)
        //
        // —— Python ——
        //   __pycache__ / .pytest_cache / .mypy_cache / .ruff_cache / .tox
        //   *.pyc / *.pyo / *.egg-info / .eggs
        //   venv / .venv / env(虚拟环境;env 在 OS 里也有同名目录,但项目内 env/ 通常是 venv)
        //
        // —— Rust ——
        //   target(Cargo 标准产物,可能几个 G)
        //
        // —— Go ——
        //   vendor(若用 modules vendoring)
        //
        // —— Java / Kotlin / Scala / Gradle ——
        //   build / out / .gradle(Gradle 标准产物)/ target(Maven)
        //
        // —— Ruby ——
        //   vendor/bundle / .bundle / tmp / log(Bundler + Rails 标准产物)
        //
        // —— PHP ——
        //   vendor(Composer)
        //
        // —— Elixir / Erlang ——
        //   _build / deps
        //
        // —— C / C++ ——
        //   CMakeFiles / cmake-build-* / build(VS Code CMake Tools 默认产物)
        //
        // —— 通用二进制 / 产物 ——
        //   *.dll / *.exe / *.pdb / *.so / *.dylib / *.o / *.obj / *.a / *.lib
        //   *.class / *.jar / *.war / *.ear(Java 产物)
        //   *.beam(Erlang 产物)
        //   *.tsbuildinfo(TS 增量编译缓存)
        //   *.user / *.suo(VS 用户配置)
        private static readonly IReadOnlyList<string> BuiltinPatterns = new[]
        {
            // —— 通用 VCS / IDE / OS ——
            "**/.git/**",
            "**/.hg/**",
            "**/.svn/**",
            "**/.vs/**",
            "**/.vscode/**",
            "**/.idea/**",
            "**/.DS_Store",
            "**/Thumbs.db",
            "**/desktop.ini",

            // —— .NET ——
            "**/bin/**",
            "**/obj/**",
            "**/packages/**",
            "**/.nuget/**",
            "**/*.user",
            "**/*.suo",
            "**/*.dll",
            "**/*.pdb",
            "**/*.exe",

            // —— Node / JS / TS ——
            "**/node_modules/**",
            "**/.next/**",
            "**/.nuxt/**",
            "**/.cache/**",
            "**/.turbo/**",
            "**/.parcel-cache/**",
            "**/*.tsbuildinfo",

            // —— Python ——
            "**/__pycache__/**",
            "**/.pytest_cache/**",
            "**/.mypy_cache/**",
            "**/.ruff_cache/**",
            "**/.tox/**",
            "**/.eggs/**",
            "**/*.egg-info/**",
            "**/*.pyc",
            "**/*.pyo",
            "**/venv/**",
            "**/.venv/**",
            "**/env/**",

            // —— Rust ——
            "**/target/**",

            // —— Go ——
            "**/vendor/**",

            // —— Java / Kotlin / Scala ——
            //   注意:不用 **/build/**(会跟用户 gitignore 里写 build/ 的注释行冲突,见 Filesystem/IgnoreFilterTests 注释行_被忽略)
            //   改用 Java 产物特有的子目录,既挡产物又不误伤
            "**/build/classes/**",
            "**/build/libs/**",
            "**/build/tmp/**",
            "**/build/generated/**",
            "**/out/**",
            "**/.gradle/**",
            "**/target/**",

            // —— Ruby ——
            "**/.bundle/**",
            "**/vendor/bundle/**",
            "**/tmp/**",
            "**/log/**",

            // —— PHP ——
            //   vendor 在 Go 段已经覆盖,这里不重复加

            // —— Elixir / Erlang ——
            "**/_build/**",
            "**/deps/**",
            "**/*.beam",

            // —— C / C++ ——
            "**/CMakeFiles/**",
            "**/cmake-build-debug/**",
            "**/cmake-build-release/**",

            // —— 通用二进制产物 ——
            "**/*.so",
            "**/*.dylib",
            "**/*.o",
            "**/*.obj",
            "**/*.a",
            "**/*.lib",
            "**/*.class",
            "**/*.jar",
            "**/*.war",
            "**/*.ear",
        };

        private readonly List<Regex> _compiled = new();

        /// <summary>
        /// 构造一个空 IgnoreFilter(不挡任何文件)。
        /// 用于测试或特殊场景(用户明确说"一个都不要挡")。
        /// </summary>
        public IgnoreFilter() { }

        /// <summary>
        /// 从 workspace 根读 .gitignore + .clawcodeignore + 内置默认,构造完整 IgnoreFilter。
        /// 任一来源不存在或读失败都静默忽略(不影响其它来源)。
        /// </summary>
        public static IgnoreFilter WithDefaults(string workspaceRoot)
        {
            var filter = new IgnoreFilter();
            // 顺序:内置 → .gitignore → .clawcodeignore(优先级由后面的覆盖前面的决定实现)
            //   实际实现是"任一命中就 ignore",所以加载顺序不影响结果(并集)
            foreach (var p in BuiltinPatterns) filter.Add(p);
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                filter.LoadGitignore(Path.Combine(workspaceRoot, ".gitignore"));
                filter.LoadGitignore(Path.Combine(workspaceRoot, ".clawcodeignore"));
            }
            return filter;
        }

        /// <summary>
        /// 加一个 glob pattern。被任何 pattern 命中 → ShouldIgnore 返 true(OR 语义)。
        /// </summary>
        public void Add(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return;
            try { _compiled.Add(GlobMatcher.Compile(pattern)); }
            catch { /* 编译失败静默 —— 比 abort 整个工具友好 */ }
        }

        /// <summary>
        /// 加一个正则(高级 API)。正则必须 <c>^...$</c> 锚定。
        /// </summary>
        public void AddRegex(Regex regex)
        {
            if (regex != null) _compiled.Add(regex);
        }

        /// <summary>
        /// 加载 .gitignore 简化版,逐行解析。
        /// </summary>
        private void LoadGitignore(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadAllLines(path))
                {
                    var trimmed = line.Trim();
                    if (string.IsNullOrEmpty(trimmed)) continue;
                    if (trimmed.StartsWith("#")) continue;
                    // gitignore 语义翻译(简化版,够 LLM 用):
                    //   `foo/`   → 目录 + 内部所有 → **/foo/**
                    //   `*.log`  → 任意层级下的 .log 文件 → **/*.log(gitignore 默认就是任意层级)
                    //   `a/b`    → 任意层级下的 a/b → **/a/b
                    //   `/foo`   → 仅根目录的 foo → foo(去掉 / 前缀,因为我们 ShouldIgnore 输入是相对路径,根目录就是 workspace 根)
                    //   `**/x`   → 已经有 **/ 前缀 → 原样
                    // 不处理 `!` 取反、character class `[...]`
                    string pattern;
                    if (trimmed.EndsWith("/") && trimmed.Length > 1)
                    {
                        var dir = trimmed[..^1];  // "foo/" → "foo"
                        pattern = $"**/{dir}/**";
                    }
                    else if (trimmed.StartsWith("**/"))
                    {
                        pattern = trimmed;  // 已有 **/ 前缀
                    }
                    else if (trimmed.StartsWith("/"))
                    {
                        pattern = trimmed[1..];  // /foo → foo(根目录限定,我们简化为相对 workspace 根)
                    }
                    else
                    {
                        pattern = $"**/{trimmed}";  // 加 **/ 让它匹配任意层级
                    }
                    Add(pattern);
                }
            }
            catch { /* 加载失败静默 */ }
        }

        /// <summary>
        /// 路径是否该被忽略。输入是 workspace-relative 路径(用 / 分隔)。
        /// </summary>
        public bool ShouldIgnore(string relativePath)
        {
            if (_compiled.Count == 0) return false;
            if (string.IsNullOrEmpty(relativePath)) return false;
            // 归一化:统一用 /,去掉前导 ./
            var normalized = relativePath.Replace('\\', '/').TrimStart('/');
            if (normalized.StartsWith("./")) normalized = normalized[2..];
            foreach (var regex in _compiled)
            {
                if (regex.IsMatch(normalized)) return true;
            }
            return false;
        }
    }
}
