using ClawCode.Agents.Tools;
using System;
using System.Collections.Generic;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// ConfigurablePermissionPolicy 测试 —— 覆盖 9 个核心场景:
    /// 1) 精确匹配  2) 单 * 单段(不含 /)  3) ** 多段(含 /)
    /// 4) **/ 路径前缀  5) ? 单字符  6) toolName 大小写不敏感
    /// 7) deny 优先于 allow  8) allow 非空但未命中 → Deny  9) allow 空(纯 deny)未命中 → Ask
    ///
    /// 还包括 breaking change 验证:`Bash(rm -rf *)` 不再匹配 `rm -rf /tmp/x`
    /// </summary>
    public class ConfigurablePermissionPolicyTests
    {
        // =====================================================================
        // 基础匹配语义
        // =====================================================================

        [Fact]
        public void 精确匹配_整串相同才命中()
        {
            // Bash(git status) 编译成 ^git status$ —— "git status -s" 不匹配(更长)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git status)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git status").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "git status -s").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "gitstatus").Verdict);
        }

        [Fact]
        public void 单星_匹配不含斜杠的任意字符()
        {
            // Bash(git *) → ^git [^/]*$ —— "git push origin main" 命中(无 /)
            //   但 "git foo/bar" 不命中(因为 [^/]* 不能跨 /)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git *)" },
                denyRules: Array.Empty<string>());

            // "git" 不匹配 "git "(pattern 有空格,内容没空格)→ Deny(白名单兜底)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "git").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git status").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git push origin main").Verdict);
            // 含 / 的命令不命中([(^/.*)] 不能跨 /)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "git foo/bar").Verdict);
        }

        [Fact]
        public void 双星_匹配含斜杠的任意字符()
        {
            // Bash(rm -rf **) → ^rm -rf .*$ —— 多段路径命中(关键差异)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(rm -rf **)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -rf /tmp/x").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -rf ./build/bin").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -rf foo bar baz").Verdict);
        }

        [Fact]
        public void 双星斜杠_路径前缀匹配多层目录()
        {
            // Write(**/test.cs) → ^(.*/)?test.cs$ —— 匹配根 test.cs、src/test.cs、src/sub/test.cs
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(**/test.cs)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "test.cs").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/test.cs").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/sub/test.cs").Verdict);
            // test2.cs 不命中(文件名必须正好 test.cs)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "src/test2.cs").Verdict);
        }

        [Fact]
        public void 单星_路径单段不含斜杠()
        {
            // Write(*.cs) → ^[^/]*\.cs$ —— 只匹配根目录下的 .cs 文件
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(*.cs)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "Program.cs").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "src/Program.cs").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "Program.txt").Verdict);
        }

        [Fact]
        public void 双星路径_匹配多层通配()
        {
            // Write(src/**/*.cs) → ^src/(.*/)?[^/]*\.cs$
            //   匹配 src/Program.cs、src/sub/Program.cs、src/a/b/c.cs
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(src/**/*.cs)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/Program.cs").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/sub/Program.cs").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/a/b/c.cs").Verdict);
            // 根目录下的 .cs 不命中(必须在 src/ 下)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "Program.cs").Verdict);
        }

        [Fact]
        public void 问号_匹配单个字符()
        {
            // Bash(git checkout ab?def) → ^git checkout ab.def$
            //   "git checkout abcdef" 命中, "git checkout abcXYZdef" 不命中
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git checkout ab?def)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git checkout abcdef").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "git checkout abcXYZdef").Verdict);
        }

        // =====================================================================
        // 工具名匹配
        // =====================================================================

        [Fact]
        public void 工具名大小写不敏感()
        {
            // 用户可能写 "bash(...)" 或 "BASH(...)",也要命中 toolName="Bash"
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "bash(git status)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git status").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("BASH", "git status").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("bash", "git status").Verdict);
        }

        [Fact]
        public void 工具名不匹配_视为未命中allow列表_Deny()
        {
            // 规则只配 Bash,但调 PowerShell → 未命中 → Deny(allow 列表非空兜底)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git status)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("PowerShell", "git status").Verdict);
        }

        // =====================================================================
        // 优先级 + 兜底逻辑
        // =====================================================================

        [Fact]
        public void deny规则优先于allow规则()
        {
            // allow "Bash(git *)" 但 deny "Bash(git push *)" —— "git push origin" 应该 Deny
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git *)" },
                denyRules: new[] { "Bash(git push *)" });

            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "git push origin").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git status").Verdict);
        }

        [Fact]
        public void allow非空但无命中_Deny_白名单兜底()
        {
            // allow "Bash(git *)" 但调 "rm -rf x" → 没命中 → Deny(不放未知命令)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git *)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "rm -rf x").Verdict);
        }

        [Fact]
        public void allow为空_无命中_Ask_交给用户决定()
        {
            // 纯 deny 模式:没 allow 列表,没命中 deny → Ask(让用户决定)
            //   这跟 allow 列表非空未命中的 Deny 是关键差异
            var policy = new ConfigurablePermissionPolicy(
                allowRules: Array.Empty<string>(),
                denyRules: new[] { "Bash(rm -rf **)" });

            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "rm -rf /tmp").Verdict);
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Bash", "git status").Verdict);
        }

        // =====================================================================
        // Breaking change 验证(Phase X1 引入)
        // =====================================================================

        [Fact]
        public void 老配置_Bash_rm_rf_单星_不再匹配含斜杠路径()
        {
            // Phase 6 时 * = .*(任意字符),Phase X 改成 * = [^/]*(单段)
            //   老配置 Bash(rm -rf *) 在 Phase X 下不再匹配 rm -rf /tmp/x
            //   用户必须改成 Bash(rm -rf **) 或 Bash(rm -rf /**) 才能匹配路径
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(rm -rf *)" },
                denyRules: Array.Empty<string>());

            // 单段(无 /)依然匹配 —— 行为未变
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -rf foo").Verdict);
            // 含 / 的路径 —— Phase X 起不再匹配(breaking change)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "rm -rf /tmp/x").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "rm -rf ./build").Verdict);
        }

        [Fact]
        public void 新配置_Bash_rm_rf_双星_匹配含斜杠路径()
        {
            // 升级路径:把 Bash(rm -rf *) 改成 Bash(rm -rf **) 即可恢复路径匹配
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(rm -rf **)" },
                denyRules: Array.Empty<string>());

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -rf /tmp/x").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -rf ./build/bin").Verdict);
        }

        // =====================================================================
        // Write / Edit 工具的路径规则
        // =====================================================================

        [Fact]
        public void Write_etc_任意路径_被deny()
        {
            // 危险路径保护:Write(/etc/**) 应当 Deny
            var policy = new ConfigurablePermissionPolicy(
                allowRules: Array.Empty<string>(),
                denyRules: new[] { "Write(/etc/**)" });

            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "/etc/passwd").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "/etc/nginx/sites-enabled/default").Verdict);
            // /var 不在 deny 规则里 → 没命中 deny 也没命中 allow → Ask
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Write", "/var/log/x").Verdict);
        }

        [Fact]
        public void Edit_规则跟Write_独立匹配()
        {
            // Edit 和 Write 是两个独立工具名 —— Write 规则不会影响 Edit
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(*.cs)" },
                denyRules: Array.Empty<string>());

            // Write 工具命中 allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "Program.cs").Verdict);
            // Edit 工具没命中任何 allow 规则 → Deny(白名单兜底)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Edit", "Program.cs").Verdict);
        }

        // =====================================================================
        // Reason 字段(给 LLM/用户看)
        // =====================================================================

        [Fact]
        public void Deny决策包含规则pattern_便于调试()
        {
            var policy = new ConfigurablePermissionPolicy(
                allowRules: Array.Empty<string>(),
                denyRules: new[] { "Bash(rm -rf **)" });

            var decision = policy.Evaluate("Bash", "rm -rf /tmp");

            Assert.Equal(CommandVerdict.Deny, decision.Verdict);
            Assert.Contains("rm -rf **", decision.Reason ?? "");
        }

        [Fact]
        public void Ask决策_原因说明_无allow规则()
        {
            var policy = new ConfigurablePermissionPolicy(
                allowRules: Array.Empty<string>(),
                denyRules: new[] { "Bash(rm -rf **)" });

            var decision = policy.Evaluate("Bash", "git status");

            Assert.Equal(CommandVerdict.Ask, decision.Verdict);
            Assert.Contains("no allow rules", decision.Reason ?? "");
        }

        [Fact]
        public void 白名单未命中_Deny_原因说明()
        {
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git *)" },
                denyRules: Array.Empty<string>());

            var decision = policy.Evaluate("Bash", "rm -rf x");

            Assert.Equal(CommandVerdict.Deny, decision.Verdict);
            Assert.Contains("no allow rule matches", decision.Reason ?? "");
        }

        // =====================================================================
        // 格式错误(启动期 fail-fast)
        // =====================================================================

        [Fact]
        public void 规则缺括号_抛FormatException()
        {
            // 启动期暴露比运行期静默 Deny 友好 —— 用户立刻知道配置写错了
            Assert.Throws<FormatException>(() =>
                new ConfigurablePermissionPolicy(
                    allowRules: new[] { "Bash git status" },   // 缺括号
                    denyRules: Array.Empty<string>()));
        }

        [Fact]
        public void 规则括号不配对_抛FormatException()
        {
            Assert.Throws<FormatException>(() =>
                new ConfigurablePermissionPolicy(
                    allowRules: new[] { "Bash(git status" },   // 缺右括号
                    denyRules: Array.Empty<string>()));
        }

        [Fact]
        public void 规则工具名为空_抛FormatException()
        {
            Assert.Throws<FormatException>(() =>
                new ConfigurablePermissionPolicy(
                    allowRules: new[] { "(git status)" },   // 工具名为空
                    denyRules: Array.Empty<string>()));
        }

        // =====================================================================
        // Phase Y1:Write/Edit workspace-aware 通配语义
        //   通配 + 相对路径 pattern(Write(*) / Write(*.cs) / Write(src/**))
        //     → workspace 内 Allow / workspace 外 Deny(白名单兜底)
        //   通配 + 绝对路径 pattern(Write(/etc/**))
        //     → 不带 workspace 约束(用户明确指定了目标位置)
        //   字面规则(Write(/etc/passwd) / Write(src/foo.cs))
        //     → 不带 workspace 约束(用户写的就是具体路径)
        //   不传 workspaceRoot → 老行为(无约束,向后兼容)
        // =====================================================================

        [Fact]
        public void Y1_通配相对路径_workspace内路径_Allow()
        {
            // Write(**) 是相对通配 → workspace 约束生效
            //   ** 匹配任意字符(含 /),所以 src/foo.cs、D:\project\x 都能匹配
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // 相对路径(workspace 内)→ Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/foo.cs").Verdict);
            // 绝对路径在 workspace 内 → Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", @"D:\project\src\foo.cs").Verdict);
        }

        [Fact]
        public void Y1_通配相对路径_workspace外路径_Ask审批()
        {
            // Write(**) + workspace 外路径 → 通配规则被跳过 → 没命中 → Ask(让工具走审批)
            //   Phase Y4 起:被 workspace 约束跳过的规则,fallback 是 Ask 而不是 Deny
            //   意图:Allow=[Write(**)] 是"工作目录内任意写",workspace 外的写应该让用户审批,不是硬拦
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Write", @"/etc/passwd").Verdict);
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Write", @"C:\Windows\System32\x").Verdict);
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Write", @"D:\other\x").Verdict);
        }

        [Fact]
        public void Y1_通配相对路径_父目录跳出workspace_Ask()
        {
            // ../ 跳出 workspace → ResolveFilePath 判定越界 → 跳过规则 → Ask
            //   防止 LLM 用相对路径绕过约束,但仍允许用户审批
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // workspace = D:\project, ../secret.txt 解析为 D:\secret.txt → 越界
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Write", "../secret.txt").Verdict);
        }

        [Fact]
        public void Y1_通配相对路径_Edit工具_同Write语义()
        {
            // Edit(**) 跟 Write(**) 同款语义 —— workspace 内 Allow,外 Ask
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Edit(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Edit", "foo.cs").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Edit", @"D:\project\foo.cs").Verdict);
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Edit", @"/etc/passwd").Verdict);
        }

        [Fact]
        public void Y1_通配带后缀模式_如星cs_匹配Allow不匹配Deny()
        {
            // Write(*.cs) 是单段通配(Phase X 起的 * 语义),不匹配带 / 的路径
            //   workspace 内 .cs → Allow
            //   workspace 内 .txt → Deny(规则不匹配,allow 非空兜底)
            //   workspace 外 .cs(带 /)→ Deny 兜底(规则本身就不匹配,不是 workspace skip)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(*.cs)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "Program.cs").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "Program.txt").Verdict);
            // 单段 * 不匹配带 / 路径 → Deny 兜底(不是 workspace skip)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", @"/etc/x.cs").Verdict);
        }

        [Fact]
        public void Y1_通配多层相对路径_workspace内_Allow外_Ask()
        {
            // Write(**) + workspace 外路径 → workspace skip → Ask
            //   注:Write(src/**/*.cs) 是路径前缀匹配,要绝对路径走 src 开头才能匹配;
            //       测 workspace外 用 ** 更直接
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // workspace 内 src 子树 → Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/a.cs").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/sub/b.cs").Verdict);
            // workspace 外 → Ask(被 workspace skip)
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Write", @"E:\other\src\a.cs").Verdict);
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Write", @"/etc/passwd").Verdict);
        }

        [Fact]
        public void Y1_通配绝对路径pattern_不带workspace约束()
        {
            // Write(/etc/**) 是绝对路径通配 → 不附加 workspace 约束
            //   用户明确写 /etc/** 就是想放 /etc 下任意文件,不能被 workspace 拦
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(/etc/**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // workspace 外(/etc 下)的文件也命中 Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "/etc/nginx.conf").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "/etc/sub/x").Verdict);
        }

        [Fact]
        public void Y1_通配Windows绝对路径_不带workspace约束()
        {
            // Write(C:\Windows\**) → Windows 绝对路径通配,不附加 workspace 约束
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { @"Write(C:\Windows\**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", @"C:\Windows\System32\x").Verdict);
        }

        [Fact]
        public void Y1_字面精确路径_不带workspace约束_绝对路径()
        {
            // Write(/etc/passwd) 字面精确 → 用户明确指定 /etc/passwd,不附加约束
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(/etc/passwd)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "/etc/passwd").Verdict);
        }

        [Fact]
        public void Y1_字面精确路径_不带workspace约束_相对路径()
        {
            // Write(src/foo.cs) 字面精确(相对路径)→ 不附加约束
            //   工具自己解析后会发现 workspace 内(无约束 + workspace 内 = allow)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(src/foo.cs)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "src/foo.cs").Verdict);
        }

        [Fact]
        public void Y1_不传workspaceRoot_老行为_通配无约束()
        {
            // 向后兼容:不传 workspaceRoot → _paths 为 null → 通配规则不带 workspace 约束
            //   跟 Phase X 行为完全一致
            //   用 Write(**) 验证"通配规则无约束 = 任意路径放行"
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(**)" },
                denyRules: Array.Empty<string>());

            // 没传 workspaceRoot,** 规则无约束,所有路径都 Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "foo.cs").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "/etc/passwd").Verdict);
        }

        [Fact]
        public void Y1_Bash通配规则_不受workspace约束影响()
        {
            // Bash(*) / Bash(git *) 在 Phase Y1 不接 workspace 约束
            //   Bash 命令里的目标路径解析留给 Phase Y2,Y1 期间 Bash 仍按 Phase X 语义
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git *)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // Bash 命令命中 allow,不论命令里路径在不在 workspace
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git status").Verdict);
        }

        [Fact]
        public void Y1_多规则组合_通配跳过后精确规则可命中()
        {
            // Write(*) [相对通配] + Write(/tmp/x) [字面精确]
            //   LLM 写 /tmp/x:
            //     - Write(*) 通配,workspace 外 → 跳过
            //     - Write(/tmp/x) 字面精确 → 命中 Allow
            //   LLM 写 /etc/passwd:
            //     - Write(*) 跳过
            //     - Write(/tmp/x) 不匹配 → 没命中 → Deny(白名单兜底)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(*)", "Write(/tmp/x)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "/tmp/x").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "/etc/passwd").Verdict);
        }

        [Fact]
        public void Y1_deny通配规则_workspace外也Ask()
        {
            // deny Write(**) 是相对通配 → 也带 workspace 约束
            //   跟 allow 同款语义:用户写 ** 是想"工作目录内任意",workspace 外不挡
            //
            // Phase Y4 起:workspace 外的写无论是 allow 还是 deny 都被 Y1 skip
            //   → 落 Ask 让用户审批(不是 Deny 兜底)
            //   用户想"全局 deny 所有 write"应该写:deny Write(/ **) 或 deny Write(**) 不传 workspaceRoot
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(*)" },
                denyRules: new[] { "Write(**)" },
                workspaceRoot: @"D:\project");

            // workspace 内文件:deny 命中 → 直接 Deny
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "foo.cs").Verdict);
            // workspace 外文件:deny 跳过 + allow 跳过 → Ask(让用户审批)
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Write", "/etc/passwd").Verdict);
        }

        [Fact]
        public void Y1_deny绝对路径规则_不带workspace约束()
        {
            // deny Write(/etc/**) 是绝对路径通配 → 不带 workspace 约束
            //   /etc 下的文件不论 workspace 内外都挡
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(*)" },
                denyRules: new[] { "Write(/etc/**)" },
                workspaceRoot: @"D:\project");

            // /etc 下的写 → deny 命中 → Deny
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "/etc/passwd").Verdict);
            // workspace 内的写 → deny 不匹配 + allow 命中 → Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "foo.cs").Verdict);
        }

        // =====================================================================
        // Phase Y3:Bash/PowerShell 工具的"裸 *" 语法糖
        //   Bash(*) / PowerShell(*) 自动等同 Bash(**) / PowerShell(**)
        //   编译成 ^.*$,带 workspace 约束(Y2 绝对路径检查照常生效)
        //   只对 pattern 恰好是 * 的通配生效,带前后缀的 * 仍按单段编译
        // =====================================================================

        [Fact]
        public void Y3_Bash裸星_等同双星_workspace内Allow()
        {
            // Bash(*) 配 workspaceRoot 后,workspace 内的任意命令 → Allow
            //   跟 Bash(**) 行为完全一致
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(*)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // 无路径命令
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "ls").Verdict);
            // 带相对路径(workspace 内)
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -f ./build/x").Verdict);
            // 带 workspace 内绝对路径
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", @"rm -f D:\project\build\x").Verdict);
        }

        [Fact]
        public void Y3_Bash裸星_workspace外绝对路径_Ask审批()
        {
            // Bash(*) 配 workspaceRoot 后,workspace 外的绝对路径 → 通配规则被跳过
            //   Phase Y4 起:落 Ask(让 BashTool 走 RequestApprovalAsync 弹窗)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(*)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // 命令含 /etc/passwd 绝对路径(workspace 外)→ 跳过规则 → Ask
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Bash", "rm -f /etc/passwd").Verdict);
            // 命令含 C:\Windows 绝对路径 → Ask
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Bash", @"rm -f C:\Windows\System32\x").Verdict);
        }

        [Fact]
        public void Y3_PowerShell裸星_等同Bash双星_workspace约束生效()
        {
            // PowerShell(*) 跟 Bash(*) 同款语义
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "PowerShell(*)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("PowerShell", "Get-ChildItem").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("PowerShell", @"Remove-Item D:\project\build\x").Verdict);
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("PowerShell", @"Remove-Item C:\Windows\System32\x").Verdict);
        }

        [Fact]
        public void Y3_Bash带后缀的星_仍按单段编译()
        {
            // Bash(git *) 里的 * 是"git 空格后接单段",不是裸 * → 按单段编译
            //   跟 Phase X 行为一致:* = [^/]*,只匹配无 / 的参数
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git *)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // 单段参数:git status、git push origin main
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git status").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git push origin main").Verdict);
            // 含 / 的命令(单段 * 不匹配)→ Deny
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "git checkout src/feature").Verdict);
        }

        [Fact]
        public void Y3_Bash裸星_不影响Write的星语义()
        {
            // 关键回归测试:Y3 只对 Bash/PowerShell 的裸 * 生效
            //   Write(*) 仍按 Phase X 语义(单段,不匹配带 / 路径)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Write(*)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // Write(*) 只匹配单段路径
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Write", "foo.cs").Verdict);
            // Write(*) 不匹配 src/foo.cs(带 /)→ Deny
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Write", "src/foo.cs").Verdict);
        }

        // =====================================================================
        // Phase Y2:Bash/PowerShell 工具的命令字符串含 workspace 外绝对路径 → 跳过通配规则
        //   配合 Phase Y3 的 Bash(*) 语法糖,实现用户目标"工作目录下执行任意命令"
        //   路径检测走 BashPathExtractor(regex 找 absolute-path-shape,排除 URL)
        //   接受 false positive:echo "see /etc/x" 也会被当含外部路径(安全优先)
        // =====================================================================

        [Fact]
        public void Y2_BashExtractor_匹配Unix绝对路径()
        {
            // 基础匹配:/etc/passwd、/tmp/x 这种典型 Unix 绝对路径
            var paths = BashPathExtractor.ExtractAbsolutePaths("cat /etc/passwd").ToList();
            Assert.Single(paths);
            Assert.Equal("/etc/passwd", paths[0]);

            paths = BashPathExtractor.ExtractAbsolutePaths("rm -rf /tmp/build/x").ToList();
            Assert.Single(paths);
            Assert.Equal("/tmp/build/x", paths[0]);
        }

        [Fact]
        public void Y2_BashExtractor_匹配Windows盘符绝对路径()
        {
            // Windows 盘符路径:C:\Windows\System32\foo
            var paths = BashPathExtractor.ExtractAbsolutePaths(@"rm -f C:\Windows\System32\x").ToList();
            Assert.Single(paths);
            Assert.Equal(@"C:\Windows\System32\x", paths[0]);

            // Windows 风格 + 正斜杠分隔符:C:/Windows/foo
            paths = BashPathExtractor.ExtractAbsolutePaths(@"ls C:/Windows").ToList();
            Assert.Single(paths);
            Assert.Equal(@"C:/Windows", paths[0]);
        }

        [Fact]
        public void Y2_BashExtractor_不匹配相对路径()
        {
            // 相对路径(src/foo.cs、foo.cs、./build/x)→ 不应该被当绝对路径
            //   ./build/x 容易误识别(regex 匹配 /build/x 部分)—— 用负向后瞻过滤
            var empty = BashPathExtractor.ExtractAbsolutePaths("rm -f ./build/x").ToList();
            Assert.Empty(empty);

            empty = BashPathExtractor.ExtractAbsolutePaths("cat src/foo.cs").ToList();
            Assert.Empty(empty);

            empty = BashPathExtractor.ExtractAbsolutePaths("ls").ToList();
            Assert.Empty(empty);
        }

        [Fact]
        public void Y2_BashExtractor_排除URL()
        {
            // http:// / https:// / file:// 不应该被当路径
            //   这些是 URL scheme,不是文件系统路径
            var empty = BashPathExtractor.ExtractAbsolutePaths(@"echo ""see http://example.com""").ToList();
            Assert.Empty(empty);

            empty = BashPathExtractor.ExtractAbsolutePaths("curl https://api.example.com/foo").ToList();
            Assert.Empty(empty);

            // URL 跟真路径混在一起 → 只把真路径当路径
            var paths = BashPathExtractor.ExtractAbsolutePaths(@"echo http://x.com && cat /etc/x").ToList();
            Assert.Single(paths);
            Assert.Equal("/etc/x", paths[0]);
        }

        [Fact]
        public void Y2_Bash双星规则_workspace外绝对路径_Ask审批()
        {
            // Bash(**) + workspaceRoot + 命令含外部绝对路径 → 规则被跳过
            //   跟 Y3 的 Bash(*) 行为完全一致(都是 NeedsWorkspaceConstraint = true)
            //   Phase Y4 起:workspace 外 Ask,不是 Deny 兜底
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // 外部绝对路径 → Ask(让 BashTool 走 RequestApprovalAsync)
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Bash", "cat /etc/passwd").Verdict);
            // 内部绝对路径 → Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", @"rm -f D:\project\build\x").Verdict);
        }

        [Fact]
        public void Y2_PowerShell双星规则_workspace外绝对路径_Ask审批()
        {
            // PowerShell(**) 同款:Y2 绝对路径检查对 PowerShell 也生效
            //   Phase Y4 起:workspace 外 Ask,跟 Bash 同款
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "PowerShell(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // PowerShell 命令 + 外部绝对路径 → Ask
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("PowerShell", @"Get-Content C:\Windows\System32\config\SAM").Verdict);
            // 内部相对路径
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("PowerShell", "Get-ChildItem src/foo.cs").Verdict);
        }

        [Fact]
        public void Y2_Bash双星_相对路径workspace内_Allow()
        {
            // 回归测试:相对路径(./xxx)不能被 Y2 误判为外部路径
            //   ./build/x 是 workspace 内相对路径 → Allow(规则命中,不被跳过)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -f ./build/x").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "cd ../project && ls").Verdict);
        }

        [Fact]
        public void Y2_Bash双星_精确规则不受Y2影响()
        {
            // 关键回归:精确规则 Bash(rm -rf /etc/passwd) 不受 Y2 影响
            //   精确规则 NeedsWorkspaceConstraint = false(无通配)
            //   哪怕命令含外部路径,精确规则也直接命中 Allow
            //   —— Y2 只对通配规则生效,这是 user-intent 区分(用户没写通配就是想精确匹配)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(rm -rf /etc/passwd)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // 精确命令 → Allow(精确匹配,不走 Y2 检查)
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "rm -rf /etc/passwd").Verdict);
        }

        [Fact]
        public void Y2_Bash双星_未配置workspaceRoot_不附加约束()
        {
            // 老行为回归:不传 workspaceRoot → _paths = null
            //   NeedsWorkspaceConstraint 仍可能 = true(通配 + 非绝对路径)
            //   但 CommandHasExternalPath 内部早 return false
            //   → 通配规则照常匹配(不附加 workspace 约束)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(**)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: null);

            // 哪怕命令含 /etc/passwd,老行为下通配规则照常 Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "cat /etc/passwd").Verdict);
        }

        [Fact]
        public void Y2_Bash双星_deny规则先于allow_Y2配合生效()
        {
            // 优先级测试:literal deny 规则先于通配 allow 规则
            //   literal deny (Bash(rm -rf /etc/passwd)) 不受 Y2 影响
            //     NeedsWorkspaceConstraint = false(无通配)→ Y2 检查被跳过
            //     直接用精确正则匹配 → 命中 → Deny
            //   即使这条 deny 命令含外部绝对路径,policy 也会放行 Deny
            //     —— user-intent 是"明确禁止 rm -rf /etc/passwd",不该被 Y2 拦掉
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(**)" },
                denyRules: new[] { "Bash(rm -rf /etc/passwd)" },
                workspaceRoot: @"D:\project");

            // literal deny 命中 → Deny
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "rm -rf /etc/passwd").Verdict);
            // 其他命令 → Allow(通配 allow 命中,无外部路径)
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "ls").Verdict);
        }

        // =====================================================================
        // Phase Y4:workspace 约束跳过的规则 → fallback 改 Ask(不再 Deny 兜底)
        //   用户意图:Allow=[Bash(*)] = "工作目录内任意命令",workspace 外应该让用户审批
        //             Deny=[Bash(*)]  = "工作目录内全禁",workspace 外的也漏过去审批
        //   区分"被 workspace skip"(→ Ask) 和 "规则不匹配"(→ allow 非空 Deny 兜底)
        // =====================================================================

        [Fact]
        public void Y4_Deny通配_workspace内_Deny()
        {
            // Deny=[Bash(*)] + workspace 内命令 → 通配规则命中 → Deny
            //   (Y2 skip 不触发,因命令没有 workspace 外绝对路径)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: Array.Empty<string>(),
                denyRules: new[] { "Bash(*)" },
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "ls").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "dotnet test").Verdict);
        }

        [Fact]
        public void Y4_Deny通配_workspace外_Ask()
        {
            // Deny=[Bash(*)] + workspace 外绝对路径 → Y2 skip 规则 → Ask
            //   关键澄清:用户说"workspace 外漏过"= 不让 deny rule 拦下来,走审批
            //   不是字面的"workspace 外漏过没保护"—— skip 走 Ask 让用户决定
            var policy = new ConfigurablePermissionPolicy(
                allowRules: Array.Empty<string>(),
                denyRules: new[] { "Bash(*)" },
                workspaceRoot: @"D:\project");

            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Bash", "rm -f /etc/passwd").Verdict);
        }

        [Fact]
        public void Y4_纯deny模式_workspace内_Deny_workspace外_Ask()
        {
            // 完整覆盖 Deny=[Bash(*)] 的两种行为
            var policy = new ConfigurablePermissionPolicy(
                allowRules: Array.Empty<string>(),
                denyRules: new[] { "Bash(*)" },
                workspaceRoot: @"D:\project");

            // workspace 内 → Deny(全禁生效)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "ls").Verdict);
            // workspace 外 → Ask(漏过去审批,不是 Deny)
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Bash", "cat /etc/x").Verdict);
        }

        [Fact]
        public void Y4_规则不匹配_不是skip_走allow兜底Deny()
        {
            // 关键回归:Y4 改的只是"被 workspace skip"的 fallback
            //   真正的"规则不匹配"(没有 skip 触发)→ 仍走 allow 非空 Deny 兜底
            // 例:Allow=[Bash(git status)] + 命令 "ls" → 规则不匹配,无 skip → Deny
            //   跟 Allow=[Bash(*)] + "cat /etc/x" 是不同情况(后者是 skip → Ask)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git status)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // workspace 内但不匹配规则 → Deny 兜底
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "ls").Verdict);
            // workspace 内精确匹配 → Allow
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git status").Verdict);
        }

        [Fact]
        public void Y4_空策略_任何命令_Ask()
        {
            // 纯兜底场景:无任何规则 → Ask(纯 deny 模式,跟"纯 deny 模式 fallback"行为一致)
            var policy = new ConfigurablePermissionPolicy(
                allowRules: Array.Empty<string>(),
                denyRules: Array.Empty<string>(),
                workspaceRoot: null);

            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Bash", "ls").Verdict);
            Assert.Equal(CommandVerdict.Ask, policy.Evaluate("Bash", "cat /etc/passwd").Verdict);
        }

        [Fact]
        public void Y4_Allow精准_workspace外_不skip_走Deny兜底()
        {
            // 关键边界:精准 allow 规则(Bash(git status))的 NeedsWorkspaceConstraint=false
            //   → Y2 不 skip → 规则不匹配 → 走 allow 非空 Deny 兜底
            //   跟通配规则(Bash(**))的"被 skip → Ask" 是两种不同行为
            var policy = new ConfigurablePermissionPolicy(
                allowRules: new[] { "Bash(git status)" },
                denyRules: Array.Empty<string>(),
                workspaceRoot: @"D:\project");

            // 任何非 "git status" 的命令都 Deny 兜底(不被 skip)
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "ls").Verdict);
            Assert.Equal(CommandVerdict.Deny, policy.Evaluate("Bash", "cat /etc/passwd").Verdict);
            Assert.Equal(CommandVerdict.Allow, policy.Evaluate("Bash", "git status").Verdict);
        }
    }
}
