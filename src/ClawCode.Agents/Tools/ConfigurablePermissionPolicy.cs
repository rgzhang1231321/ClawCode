using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 配置驱动的命令权限策略 —— 解析 "ToolName(glob pattern)" 形式的规则,
    /// 编译成正则,匹配命令字符串。
    /// </summary>
    /// <remarks>
    /// 规则格式(Claude Code 对齐):
    ///   "Bash(git status)"   精确匹配 "git status"
    ///   "Bash(git *)"        匹配 "git" 后面带任意参数(注意空格必须保留)
    ///   "Bash(dotnet test *)"  匹配 dotnet test 任意子命令
    ///   "Bash(rm -rf *)"     匹配 rm -rf 任意路径(危险命令,应该放 Deny)
    /// 
    /// 匹配语义 —— **全字符串正则**:
    ///   pattern 编译成 ^pattern$,所以:
    ///     "Bash(git)" 不会匹配 "git status"(后者是更长字符串)
    ///     "Bash(git *)" 才会匹配 "git status"
    ///   这跟"子串包含"不一样!LLM 写白名单必须包含完整意图
    /// 
    /// 优先级(在 Evaluate 里实现,这里只负责编译和匹配):
    ///   1) deny 规则匹配 → Deny
    ///   2) allow 规则匹配 → Allow
    ///   3) allow 列表非空但没匹配 → Deny(安全兜底)
    ///   4) allow 列表空 → Ask
    /// 
    /// Glob 语法简化:**只有 `*` 是特殊的**,其他字符走 Regex.Escape
    ///   不支持 ? [] {} —— LLM 写白名单用不到,加了反而复杂
    ///   复用了 Phase 5 GlobTool/GrepTool 的"glob→regex"思路(单 * 版本)
    /// </remarks>
    public sealed class ConfigurablePermissionPolicy : ICommandPermissionPolicy
    {
        //   CompiledRule:一条已编译的规则
        //   toolName:匹配的 shell 工具名("bash" / "powershell")
        //   pattern:原始 glob pattern(留作错误信息)
        //   regex:编译后的正则,IsMatch 一次直接出结果
        //   reason:命中时给 LLM 看的原因(可空,默认 "matches rule 'xxx'")
        private readonly record struct CompiledRule(
            string ToolName,
            string Pattern,
            Regex Regex,
            CommandVerdict Verdict,
            string? Reason);

        private readonly IReadOnlyList<CompiledRule> _rules;

        public ConfigurablePermissionPolicy(IEnumerable<string> allowRules, IEnumerable<string> denyRules)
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
            foreach (var rule in _rules)
            {
                // OrdinalIgnoreCase:bash / Bash / BASH / PowerShell / powershell 任意大小写都能命中
                //   MAF 从 BashAsync 派生出 "Bash"(大写 B),用户配置可能写 "bash" 或 "BASH"
                //   生产级 —— 规则大小写不敏感,降低用户心智负担
                //   注意:pattern 部分保持 Ordinal 严格匹配(命令内容,大小写敏感才对)
                if (!string.Equals(rule.ToolName,toolName,StringComparison.OrdinalIgnoreCase)) continue;
                if (!rule.Regex.IsMatch(command)) continue;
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
            //    - allow 列表非空 + 命中 → Allow
            //    - allow 列表非空 + 没命中 → Deny(白名单兜底,未知命令不放过)
            //    - allow 列表空(纯 deny 模式)→ Ask(让用户决定)
            if (foundAllow)
            {
                return CommandDecision.Allow(allowReason);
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
                return CommandDecision.Deny("no allow rule matches; allow-list is restrictive");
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
            // 3) Glob → regex(只有 * 是特殊的,其他走 Regex.Escape)
            //    不用 Phase 5 GlobTool 那个三步法(那个支持 **),这里只支持 * 一种通配
            //    ** 留给文件路径,**/** 是 ClawAgent 也用不上的语法
            var escaped = Regex.Escape(pattern).Replace("\\*", ".*");
            var regex = new Regex("^" + escaped + "$", RegexOptions.Compiled);
            return new CompiledRule(toolName, pattern, regex, verdict, defaultReason);
        }
    }
}
