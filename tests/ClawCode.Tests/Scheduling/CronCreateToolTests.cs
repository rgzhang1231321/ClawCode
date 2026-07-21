using System.Text.Json;
using ClawCode.Agents.Scheduling;
using ClawCode.Agents.Tools;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 8:CronCreateTool 单元测试 —— 验证 AIFunction 创建 / 参数校验 / 权限策略 / 持久化 全链路。
///   工具核心逻辑:"权限检查 → registry.TryAddCron → 返回文本结果"。
/// </summary>
public class CronCreateToolTests
{
    // 简单测试用:不带持久化的 registry
    private static SchedulingRegistry NewRegistry(int maxJobs = 32, CronPersistenceStore? store = null)
    {
        return new SchedulingRegistry(
            new SchedulingConfig { MaxJobs = maxJobs, PersistJobs = false },
            injector: null, persistence: store);
    }

    private static AIFunctionArguments Args(
        string cron,
        string description = "test",
        string prompt = "say tick",
        string timezone = "",
        bool oneShot = false)
    {
        return new AIFunctionArguments
        {
            ["cron"] = cron,
            ["description"] = description,
            ["prompt"] = prompt,
            ["timezone"] = timezone,
            ["oneShot"] = oneShot,
        };
    }

    [Fact]
    public async Task Invoke_ValidCron_ReturnsSuccessWithId()
    {
        var registry = NewRegistry();
        try
        {
            var tool = CronCreateTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args(cron: "*/5 * * * *"));

            Assert.NotNull(result);
            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Created:", text);
            Assert.Contains("cron=", text);
            Assert.Contains("*/5 * * * *", text);
            // 返回文本含 cron- 形式 id
            Assert.Contains("cron-", text);
            Assert.Equal(1, registry.CronCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_InvalidCron_ReturnsErrorText()
    {
        var registry = NewRegistry();
        try
        {
            var tool = CronCreateTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args(cron: "not-a-cron"));

            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Equal(0, registry.CronCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_PolicyDenied_ReturnsBlockedText()
    {
        var registry = NewRegistry();
        try
        {
            // DenyPolicy:任何 tool / command 一律 Deny
            var tool = CronCreateTool.Create(registry, permissions: new DenyPolicy());
            var result = await tool.InvokeAsync(Args(cron: "*/5 * * * *"));

            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("denied", text);
            Assert.Equal(0, registry.CronCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_PolicyAllowed_BypassesPolicyCheck()
    {
        var registry = NewRegistry();
        try
        {
            // AllowPolicy:Evaluate 返回 Allow,工具应正常执行(无 policy 拦截)
            var tool = CronCreateTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args(cron: "*/5 * * * *"));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Created:", text);
            Assert.DoesNotContain("denied", text);
            Assert.Equal(1, registry.CronCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_OneShotTrue_StoredAsOneShot()
    {
        var registry = NewRegistry();
        try
        {
            var tool = CronCreateTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args(cron: "0 0 * * *", oneShot: true));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Created:", text);

            // 通过 ListCrons 验证 stored OneShot
            var crons = registry.ListCrons("all");
            Assert.Single(crons);
            Assert.True(crons[0].OneShot);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_WithTimezone_StoredTimezone()
    {
        var registry = NewRegistry();
        try
        {
            var tool = CronCreateTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args(cron: "0 9 * * *", timezone: "America/New_York"));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Created:", text);
            Assert.Contains("America/New_York", text);

            var crons = registry.ListCrons("all");
            Assert.Single(crons);
            Assert.Equal("America/New_York", crons[0].Timezone);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_PersistenceEnabled_AddsToStore()
    {
        // 用临时文件跑真实 CronPersistenceStore,验证 fire-and-forget SaveAsync 落盘
        using var tempFile = TempFile.Create();
        var store = new CronPersistenceStore(tempFile.Path);
        var registry = new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = true }, persistence: store);
        try
        {
            var tool = CronCreateTool.Create(registry, permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args(cron: "*/10 * * * *", description: "persist-test"));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Created:", text);

            // SaveAsync 是 fire-and-forget,等 ~300ms 让 IO 完成
            await Task.Delay(300);

            // 文件存在 + 包含新 job
            Assert.True(File.Exists(tempFile.Path), "持久化文件应存在");
            var json = await File.ReadAllTextAsync(tempFile.Path);
            using var doc = JsonDocument.Parse(json);
            var raw = doc.RootElement.GetRawText();
            Assert.Contains("persist-test", raw);
            Assert.Contains("*/10 * * * *", raw);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_ReachesMaxJobs_ReturnsErrorText()
    {
        var registry = NewRegistry(maxJobs: 2);
        try
        {
            var tool = CronCreateTool.Create(registry, permissions: new AllowPolicy());

            // 前两条 OK
            Assert.Contains("[Created:", (await tool.InvokeAsync(Args("*/5 * * * *"))).ToString());
            Assert.Contains("[Created:", (await tool.InvokeAsync(Args("*/10 * * * *"))).ToString());

            // 第三条超 MaxJobs → Error
            var result = await tool.InvokeAsync(Args("*/15 * * * *"));
            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("MaxJobs", text);
            Assert.Equal(2, registry.CronCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    /// <summary>
    /// 测试用 deny 策略 —— 不管 tool / command 一律拒绝。验证工具内权限分支被触发。
    /// </summary>
    private sealed class DenyPolicy : ICommandPermissionPolicy
    {
        public CommandDecision Evaluate(string toolName, string command)
            => CommandDecision.Deny("blocked by test deny rule");
    }

    // 临时文件帮助类(跟现有 SchedulingRegistrySmokeTests 一致,nested private 保自包含)
    private sealed class TempFile : IDisposable
    {
        public string Path { get; }
        private TempFile(string path) { Path = path; }
        public static TempFile Create()
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"claw-cron-tool-test-{Guid.NewGuid():N}.json");
            return new TempFile(p);
        }
        public void Dispose()
        {
            try { if (System.IO.File.Exists(Path)) System.IO.File.Delete(Path); } catch { }
        }
    }
}