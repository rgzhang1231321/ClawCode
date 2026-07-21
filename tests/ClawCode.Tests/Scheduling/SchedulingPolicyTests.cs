using ClawCode.Agents.Tools;
using ClawCode.Core.Security;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 7:调度子系统独立权限策略的单元测试。
///   验证 ConfigurablePermissionPolicy 用 Scheduling.Allow/Deny 构造时,
///   - 空策略 → Ask(默认让用户审批)
///   - Allow 命中 → Allow
///   - Deny 命中 → Deny
///   - 工具名隔离:Scheduling.Allow 里的 "Bash(*)" / "Write(*)" 不会误伤 CronCreate / Monitor
///     (规则是 tool-name-scoped,只对同名工具生效)
/// 证明 Scheduling 策略跟 Tools 策略是两份独立实例,互不影响。
/// </summary>
public class SchedulingPolicyTests
{
    [Fact]
    public void Empty_SchedulingPolicy_AsksAllSchedulingTools()
    {
        // Phase 7 契约:Scheduling.Allow/Deny 都空时 → 调度工具走 Ask(让用户审批)。
        //   这跟 ConfigurablePermissionPolicy 默认行为一致:allow 列表空 → Ask 兜底。
        var policy = new ConfigurablePermissionPolicy(
            allowRules: Array.Empty<string>(),
            denyRules: Array.Empty<string>());

        var decision = policy.Evaluate("CronCreate", "*/5 * * * *");

        Assert.Equal(CommandVerdict.Ask, decision.Verdict);
    }

    [Fact]
    public void Empty_SchedulingPolicy_AsksMonitor()
    {
        // Phase 7 契约:Monitor 同样适用 —— 空策略 → Ask(用户决定)。
        var policy = new ConfigurablePermissionPolicy(
            allowRules: Array.Empty<string>(),
            denyRules: Array.Empty<string>());

        var decision = policy.Evaluate("Monitor", "ls");

        Assert.Equal(CommandVerdict.Ask, decision.Verdict);
    }

    [Fact]
    public void Allow_CronCreate_AllowsMatch()
    {
        // Allow 规则 "CronCreate(0 12 * * *)" 命中 "0 12 * * *" → Allow。
        //   3 个 * 是 cron 字段(星号),glob 单段语义下恰好能匹配(无 / / 无特殊字符)。
        var policy = new ConfigurablePermissionPolicy(
            allowRules: new[] { "CronCreate(0 12 * * *)" },
            denyRules: Array.Empty<string>());

        var decision = policy.Evaluate("CronCreate", "0 12 * * *");

        Assert.Equal(CommandVerdict.Allow, decision.Verdict);
    }

    [Fact]
    public void Allow_CronCreate_DeniesNonMatch()
    {
        // Allow 规则 "CronCreate(0 12 * * *)" 没命中 "*/5 * * * *" → 走 Ask(allow 非空但没匹配)。
        var policy = new ConfigurablePermissionPolicy(
            allowRules: new[] { "CronCreate(0 12 * * *)" },
            denyRules: Array.Empty<string>());

        var decision = policy.Evaluate("CronCreate", "*/5 * * * *");

        Assert.Equal(CommandVerdict.Ask, decision.Verdict);
    }

    [Fact]
    public void Deny_Monitor_BlocksMatch()
    {
        // Deny 规则 "Monitor(rm -rf **)" 命中 "rm -rf /tmp/x" → Deny(最高优先级)。
        //   用 ** 而不是 * —— glob 单段语义下 * 不匹配 /,无法命中含路径的命令。
        var policy = new ConfigurablePermissionPolicy(
            allowRules: Array.Empty<string>(),
            denyRules: new[] { "Monitor(rm -rf **)" });

        var decision = policy.Evaluate("Monitor", "rm -rf /tmp/x");

        Assert.Equal(CommandVerdict.Deny, decision.Verdict);
    }

    [Fact]
    public void Deny_Monitor_AllowsUnrelatedCommand()
    {
        // Deny 规则 "Monitor(rm -rf *)" 没命中 "ls -la" → 走 Ask(deny 没匹配就问用户)。
        var policy = new ConfigurablePermissionPolicy(
            allowRules: Array.Empty<string>(),
            denyRules: new[] { "Monitor(rm -rf *)" });

        var decision = policy.Evaluate("Monitor", "ls -la");

        Assert.Equal(CommandVerdict.Ask, decision.Verdict);
    }

    [Fact]
    public void Isolation_SchedulingRule_DoesNotAffectBash()
    {
        // Phase 7 关键契约:Scheduling.Allow 里写 "Bash(*)" 不会让 CronCreate 自动 Allow。
        //   ConfigurablePermissionPolicy 是 tool-name-scoped —— 规则只对同名工具生效。
        //   这条规则应该走 Ask("not in allow-list"),因为 Scheduling.Allow 里的 Bash 规则
        //   不在 CronCreate 上触发(同名才命中)。
        var policy = new ConfigurablePermissionPolicy(
            allowRules: new[] { "Bash(*)" },
            denyRules: Array.Empty<string>());

        var decision = policy.Evaluate("CronCreate", "* * *");

        // allow 列表非空 + 没匹配 → Ask("not in allow-list")
        Assert.Equal(CommandVerdict.Ask, decision.Verdict);
    }

    [Fact]
    public void Isolation_SchedulingRule_DoesNotAffectWrite()
    {
        // Phase 7 关键契约:Scheduling.Allow 里写 "Write(*)" 不会让 Monitor 自动 Allow。
        //   Write 规则的 toolName 不匹配 Monitor → 不触发 → Ask 兜底。
        var policy = new ConfigurablePermissionPolicy(
            allowRules: new[] { "Write(*)" },
            denyRules: Array.Empty<string>());

        var decision = policy.Evaluate("Monitor", "ls");

        Assert.Equal(CommandVerdict.Ask, decision.Verdict);
    }
}