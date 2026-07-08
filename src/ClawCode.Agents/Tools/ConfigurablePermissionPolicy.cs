using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 配置驱动的命令权限策略 —— 解析 "ToolName(glob pattern)" 形式的规则,
    /// 编译成正则,匹配命令字符串(或文件路径)。
    /// </summary>
    /// <remarks>
    /// 规则格式(Claude Code 对齐):
    ///   "Bash(git status)"      精确匹配 "git status"
    ///   "Bash(git *)"           匹配 "git" 后接单段参数(空格分隔的子命令)
    ///   "Bash(dotnet test **)"  匹配 dotnet test 后接任意参数(含 /,如路径)
    ///   "Bash(rm -rf **)"       匹配 rm -rf 任意目标(危险命令,应该放 Deny)
    ///   "Write(/etc/**)"        匹配 /etc 下任意路径(多层)
    ///   "Write(*.cs)"           匹配工作区根下的 .cs 文件(单段,不含 /)
    ///   "Write(src/**/*.cs)"    匹配 src 下任意层级的 .cs
    ///
    /// 匹配语义 —— **全字符串正则** + **glob 通配符**:
    ///   pattern 编译成 ^pattern$,所以:
    ///     "Bash(git)" 不会匹配 "git status"(后者是更长字符串)
    ///     "Bash(git *)" 才会匹配 "git status"
    ///   这跟"子串包含"不一样!LLM 写白名单必须包含完整意图
    ///
    /// glob 通配符(Phase X 起跟 GlobTool 共享语义):
    ///   *    单段 —— 匹配除 / 外的任意字符
    ///   **   多段 —— 匹配任意字符(含 /,用于路径或多段命令)
    ///   **/  路径前缀 —— 可选"任意层路径 + /"
    ///   ?    单字符
    ///   实现:GlobMatcher.Compile(pattern) 共享,语义跟 GlobTool 完全一致
    ///
    /// 优先级(在 Evaluate 里实现,这里只负责编译和匹配):
    ///   1) deny 规则匹配 → Deny
    ///   2) allow 规则匹配 → Allow
    ///   3) allow 列表非空但没匹配 -> Ask(让用户审批,只有 deny 才静默拒绝)
    ///   4) allow 列表空 → Ask
    ///
    /// 历史:**Phase 6 时单 * = `.*`(任意字符含 /)**,Phase X 改成 glob 标准语义
    ///   `*` = `[^/]*`(单段)。**这是 breaking change**:
    ///   - 老配置 `Bash(rm -rf *)` 不再匹配 `rm -rf /tmp/x`(因为 / 不属于 *)
    ///   - 改成 `Bash(rm -rf **)` 或更明确的 `Bash(rm -rf /**)` 来匹配路径
    ///   - 收益:语义跟 GlobTool 一致,Write/Edit 工具能写 `*.cs` 这种单段规则
    ///
    /// **Phase Y3 起:Bash/PowerShell 工具的"裸 *" 语法糖**
    ///   用户写 `Bash(*)` / `PowerShell(*)` 时,policy 编译规则时把它当成 `**`
    ///   (任意字符含 /),等同 `Bash(**)`。
    ///   解决"Bash(*) 配出来只放行无 / 命令"的反直觉问题。
    ///   只对"pattern 恰好是 *"生效(裸通配),`Bash(git *)` 这种带前后缀的
    ///   * 仍按单段编译(用户精确约束 git 后接一个无 / 的参数)。
    ///   不影响 Write/Edit/GlobTool 的 * 语义(那些仍是行业标准单段)。
    ///
    /// **Phase Y2 起:Bash/PowerShell 命令字符串里的外部绝对路径检测**
    ///   通配规则(Bash(*) / Bash(**) / PowerShell(*))命中时,policy 会再检查
    ///   命令字符串里有没有 workspace 外的绝对路径,有则跳过规则。
    ///   路径检测走 BashPathExtractor(正则找 /xxx / C:\xxx 形状,排除 URL)。
    ///   接受 false positive:echo "see /etc/x" 也会被当含外部路径 —— 安全优先。
    ///   例:
    ///     Bash(*)+`cat /etc/passwd`  →  /etc/passwd 在 workspace 外 → 规则跳过 → Ask/Deny 兜底
    ///     Bash(*)+`dotnet test`      →  没外部路径 → 规则命中 → Allow
    ///     Bash(*)+`ls src/foo.cs`    →  src/foo.cs 是相对路径(workspace 内) → Allow
    /// </remarks>
    public sealed class ConfigurablePermissionPolicy : ICommandPermissionPolicy
    {
        //   CompiledRule:一条已编译的规则
        //   toolName:匹配的工具名("Bash" / "PowerShell" / "Write" / "Edit" 等)
        //   pattern:原始 glob pattern(留作错误信息)
        //   regex:编译后的正则,IsMatch 一次直接出结果
        //   reason:命中时给 LLM 看的原因(可空,默认 "matches rule 'xxx'")
        //   needsWorkspaceConstraint:Phase Y1 字段 —— 是否需要"目标在 workspace 内"才放行
        //     = pattern 含 * 或 ?(通配) 且 pattern 不是绝对路径
        //     true 时 policy.Evaluate 在 Write/Edit 工具下会检查目标路径是否在 workspace 内
        //     通配约束命中 + 路径在工作目录外 → 跳过(等同规则不命中,继续找其他规则)
        //
        //   为什么区分"绝对路径 pattern"和"相对路径 pattern":
        //     Write(*) / Write(*.cs) / Write(src/**)        相对通配 → 需要 workspace 约束
        //       用户意图是"工作目录内任意",不能让它意外放行 /etc/passwd
        //     Write(/etc/**) / Write(C:\Windows\**)          绝对通配 → 不需要约束
        //       用户明确指定了目标位置(/etc、C:\Windows),workspace 约束会跟用户意图冲突
        //     Write(/etc/passwd) / Write(src/foo.cs)         字面精确 → 不需要约束
        //       用户写的就是具体路径,工具自己解析后会判断 workspace 内/外
        private readonly record struct CompiledRule(
            string ToolName,
            string Pattern,
            Regex Regex,
            CommandVerdict Verdict,
            string? Reason,
            bool NeedsWorkspaceConstraint);

        private readonly IReadOnlyList<CompiledRule> _rules;
        // Phase Y1:workspace 路径解析器(可空)
        //   传 null = 老行为,通配规则不附加 workspace 约束(向后兼容)
        //   传非空 = Write/Edit 工具的通配规则会要求"目标路径解析后在 workspace 内"
        //   私有不暴露:policy 内部用,外部 caller 拿不到(避免越界判断被旁路)
        private readonly WorkspacePathResolver? _paths;

        public ConfigurablePermissionPolicy(
            IEnumerable<string> allowRules,
            IEnumerable<string> denyRules,
            string? workspaceRoot = null,
            bool strictMode = false)
        {
            // 编译两条规则流到一个数组,运行时按添加顺序扫描
            // 数组(不是 List)—— 编译完就不改了,直接给 .NET 优化成连续内存
            var rules = new List<CompiledRule>();
            foreach (var rule in denyRules ?? Array.Empty<string>())
            {
                rules.Add(CompileRule(rule, CommandVerdict.Deny, "matches deny rule"));
            }
            foreach (var rule in allowRules ?? Array.Empty<string>())
            {
                rules.Add(CompileRule(rule, CommandVerdict.Allow, "matches allow rule"));
            }
            _rules = rules;
            // workspaceRoot 留空 → _paths 为 null → Evaluate 走"通配规则不带 workspace 约束"分支
            // 跟 Phase X 行为完全一致(向后兼容)
            _paths = string.IsNullOrWhiteSpace(workspaceRoot) ? null : new WorkspacePathResolver(workspaceRoot, strictMode);
        }

        public CommandDecision Evaluate(string toolName, string command)
        {
            // 1) 遍历已编译规则,按 Verdict 分类计数
            //    deny 命中 → 直接 Deny(优先级最高,不留情面)
            //    allow 命中 → 标记 foundAllow=true,继续扫完所有规则
            //    为什么不第一次 allow 命中就 return Allow:可能有后续 deny 规则优先级更高
            //    所以必须扫完所有 deny 规则
            var foundAllow = false;
            var allowReason = (string?)null;
            // Phase Y4:跟踪是否有"通配规则因 workspace 约束被跳过"
            //   跟"没匹配"区分 —— 用户配 Allow=[Bash(*)] 时,workspace外路径命令是"规则不适用此场景"
            //   不是"用户配错了",应该走 Ask 让用户审批,而不是 Deny 兜底
            var skippedByWorkspace = false;
            foreach (var rule in _rules)
            {
                // OrdinalIgnoreCase:Bash / bash / BASH / PowerShell / powershell 任意大小写都能命中
                //   MAF 从 BashAsync 派生出 "Bash"(大写 B),用户配置可能写 "bash" 或 "BASH"
                //   生产级 —— 规则大小写不敏感,降低用户心智负担
                //   注意:pattern 部分保持 Ordinal 严格匹配(命令内容/文件路径,大小写敏感才对)
                if (!string.Equals(rule.ToolName,toolName,StringComparison.OrdinalIgnoreCase)) continue;
                if (!rule.Regex.IsMatch(command)) continue;
                // Phase Y1:相对通配规则 + Write/Edit 工具 + 目标在工作目录外 → 跳过规则(等同不命中)
                //   用户写 "Write(*)" / "Write(src/**)" 的意图是"工作目录内任意写",
                //   不能让它意外放行 /etc/passwd
                //   绝对通配规则 "Write(/etc/**)" 不受约束(用户明确指定了目标位置)
                //   通配规则跳过 → 继续扫其他规则(可能还有更精确的命中)
                //   都没命中 → 落到"skippedByWorkspace → Ask"或"allow 非空 → Deny"的兜底
                if (rule.NeedsWorkspaceConstraint
                    && (toolName.Equals("Write", StringComparison.OrdinalIgnoreCase)
                        || toolName.Equals("Edit", StringComparison.OrdinalIgnoreCase))
                    && !IsTargetInWorkspace(command))
                {
                    skippedByWorkspace = true;
                    continue;
                }
                // Phase Y2:Bash/PowerShell 通配规则 + 命令里含 workspace 外的绝对路径 → 跳过规则
                //   用户写 "Bash(**)" / "Bash(*)" 配 workspaceRoot 后的语义是"工作目录内任意命令"
                //   命令里出现 /etc/passwd / C:\Windows\x 这类 workspace 外绝对路径 → 跳过规则
                //   接受 false positive:把 echo "hello /etc/x" 里的字符串路径也当真路径(安全默认:宁可误拦)
                //   URL(http:// / https://)被识别排除 —— 不会把 URL 误判为路径
                if (rule.NeedsWorkspaceConstraint
                    && (toolName.Equals("Bash", StringComparison.OrdinalIgnoreCase)
                        || toolName.Equals("PowerShell", StringComparison.OrdinalIgnoreCase))
                    && CommandHasExternalPath(command))
                {
                    skippedByWorkspace = true;
                    continue;
                }
                if (rule.Verdict == CommandVerdict.Deny)
                {
                    return CommandDecision.Deny($"blocked by rule: {rule.Pattern}");
                }
                if (rule.Verdict == CommandVerdict.Allow)
                {
                    foundAllow = true;
                    allowReason = rule.Reason;
                }
            }
            // 2) 优先级逻辑:
            //    - allow 命中 → Allow
            //    - 通配规则被 workspace 约束跳过 → Ask(让用户审批,工具走 RequestApprovalAsync)
            //      用户意图:Allow=[Bash(*)] 是"工作目录内任意",workspace 外的命令应该走审批而非硬拦
            //                Deny=[Bash(*)] 是"工作目录内全禁",workspace 外的命令也走审批(漏过去问用户)
            //    - allow 列表非空 + 没匹配 -> Ask(让用户审批,只有 deny 才静默拒绝)
            //    - allow 列表空(纯 deny 模式)→ Ask(让用户决定)
            if (foundAllow)
            {
                return CommandDecision.Allow(allowReason);
            }
            if (skippedByWorkspace)
            {
                return CommandDecision.Ask("workspace-external target; requires approval");
            }
            // 区分"allow 列表非空没命中"和"allow 列表为空"
            // 通过 _rules 里有没有 AllowVerdict 来判断
            var hasAllowRules = false;
            foreach (var rule in _rules)
            {
                if (rule.Verdict == CommandVerdict.Allow)
                {
                    hasAllowRules = true;
                    break;
                }
            }
            if (hasAllowRules)
            {
                return CommandDecision.Ask("not in allow-list; command requires approval");
            }
            return CommandDecision.Ask("no allow rules defined; command requires explicit approval");
        }

        // =====================================================================
        // 规则编译:"ToolName(pattern)" → CompiledRule
        // =====================================================================
        // 解析失败 → 抛 FormatException(失败-快速,启动时就暴露,不留到运行时)
        // 启动期 fail-fast 比运行期静默 deny 友好 —— 配置写错立刻发现
        private static CompiledRule CompileRule(string rule, CommandVerdict verdict, string defaultReason)
        {
            // 1) 找第一个 ( 和最后一个 ) —— 必须同时存在且成对
            var openIdx = rule.IndexOf('(');
            var closeIdx = rule.LastIndexOf(')');
            if (openIdx < 0 || closeIdx <= openIdx)
            {
                throw new FormatException($"Invalid rule format: '{rule}'. Expected 'ToolName(pattern)'.");
            }
            // 2) 切片:toolName = [0..openIdx), pattern = (openIdx+1..closeIdx)
            var toolName = rule.Substring(0, openIdx).Trim();
            var pattern = rule.Substring(openIdx + 1, closeIdx - openIdx - 1);
            if (string.IsNullOrWhiteSpace(toolName))
            {
                throw new FormatException($"Invalid rule: empty tool name in '{rule}'.");
            }
            // 3) glob → regex(走 GlobMatcher 共享,跟 GlobTool 同语义)
            //    支持 * / ** / **/ / ?,不再只支持单 *
            // 4) Phase Y1:判断规则是否需要"workspace 约束"
            //    通配(pattern 含 * 或 ?) + 相对路径(不以 / 或 C:\ 开头)→ 需要
            //    其他情况(字面精确 / 绝对路径通配)→ 不需要
            //   包含判断:看原始 pattern,不看编译后的 regex(避免误把 [..] 当通配元字符)
            var isWildcard = pattern.Contains('*') || pattern.Contains('?');
            var needsWorkspaceConstraint = isWildcard && !IsAbsolutePathPattern(pattern);

            // 5) Phase Y3:Bash/PowerShell 工具的"裸 *" 语法糖
            //    用户写 "Bash(*)" / "PowerShell(*)" 期望"任意命令"(同 Bash(**) / PowerShell(**))
            //    而不是 Phase X 的 "Bash(*)" = 任意单段字符串(实际只匹配无 / 的命令)
            //   解决:toolName 是 Bash/PowerShell + pattern 恰好是 "*" → 编译成 ^.*$(任意字符)
            //   范围:不影响 Write/Edit/GlobTool 的 * 语义(那些仍是 glob 标准的单段匹配)
            //   也只对"裸 *"生效,"Bash(git *)" 里的 * 仍按单段编译(用户精确约束 git)
            //   不破坏 GlobMatcher 共享 + Y2 绝对路径检查照常生效
            if (needsWorkspaceConstraint
                && pattern == "*"
                && (toolName.Equals("Bash", StringComparison.OrdinalIgnoreCase)
                    || toolName.Equals("PowerShell", StringComparison.OrdinalIgnoreCase)))
            {
                // 任意字符:^.*$ —— 直接 new Regex,不走 GlobMatcher(保持 GlobMatcher 共享不动)
                var bashAnyRegex = new Regex("^.*$", RegexOptions.Compiled);
                return new CompiledRule(toolName, pattern, bashAnyRegex, verdict, defaultReason, true);
            }

            var regex = GlobMatcher.Compile(pattern);
            return new CompiledRule(toolName, pattern, regex, verdict, defaultReason, needsWorkspaceConstraint);
        }

        // 判断 pattern 是否"绝对路径"(Phase Y1)
        //   Unix 风格:以 / 开头 → /etc/passwd、/tmp/x
        //   Windows 风格:盘符 + :\ 或 :/ → C:\Windows、D:/data
        //   其他 → 相对路径(*.cs、src/foo.cs、**/*.cs 都算"相对")
        //   char.IsLetter 覆盖 ASCII + Unicode 字母:用户写 "A:\" 算盘符,"A:" 单独不算(没分隔符)
        private static bool IsAbsolutePathPattern(string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return false;
            if (pattern[0] == '/') return true;
            if (pattern.Length >= 3
                && char.IsLetter(pattern[0])
                && pattern[1] == ':'
                && (pattern[2] == '\\' || pattern[2] == '/'))
            {
                return true;
            }
            return false;
        }

        // =====================================================================
        // Phase Y1:判断 Write/Edit 的目标 path 是否在 workspace 内
        //   调 WorkspacePathResolver 解析 + 判断,跟文件工具同款
        //   _paths 为 null(没传 workspaceRoot)= 老行为:返回 true(等价"无约束")
        //   解析失败(空字符串/路径非法)→ 视为"外"(保守兜底,落到 Ask 兜底)
        // =====================================================================
        private bool IsTargetInWorkspace(string path)
        {
            if (_paths is null) return true;   // 老行为:不附加 workspace 约束
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                // ResolveFilePath:空字符串抛 + 不存在的文件不抛(只 GetFullPath)
                //   Write/Edit 工具自己后续会处理"文件不存在"的逻辑,policy 只管"路径在不在 workspace 内"
                var access = _paths.ResolveFilePath(path);
                return !access.IsOutsideWorkspace;
            }
            catch
            {
                // 路径解析失败(空 / 非法字符)→ 视为外(更安全)
                return false;
            }
        }

        // =====================================================================
        // Phase Y2:判断 Bash/PowerShell 命令字符串里是否含"workspace 外的绝对路径"
        //   调 BashPathExtractor 找命令里所有 absolute-path-shape token
        //   任何一个不在 workspace 内 → 返回 true(规则被跳过)
        //   _paths 为 null(没传 workspaceRoot)→ 老行为:返回 false(不附加约束)
        //   设计:接受 false positive —— echo "see /etc/x" 也会被当含外部路径
        //     URL(http:// / https:// / file://)在 extractor 内部排除
        // =====================================================================
        private bool CommandHasExternalPath(string command)
        {
            if (_paths is null) return false;   // 老行为:不附加 workspace 约束
            if (string.IsNullOrWhiteSpace(command)) return false;
            foreach (var path in BashPathExtractor.ExtractAbsolutePaths(command))
            {
                if (!IsTargetInWorkspace(path))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
