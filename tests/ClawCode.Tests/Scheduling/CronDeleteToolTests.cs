using ClawCode.Agents.Scheduling;
using ClawCode.Agents.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 8:CronDeleteTool 单元测试 —— 验证删除路径 + Phase 4 决策 #1(CronDelete 是审批-required 集合的例外,
///   所以 factory 不接受 policy 参数 —— 删 job 不需要用户二次审批)。
/// </summary>
public class CronDeleteToolTests
{
    private static SchedulingRegistry NewRegistry()
    {
        return new SchedulingRegistry(
            new SchedulingConfig { PersistJobs = false });
    }

    [Fact]
    public async Task Invoke_ExistingId_RemovesJob()
    {
        var registry = NewRegistry();
        try
        {
            // 先加一条
            Assert.True(registry.TryAddCron("*/5 * * * *", "test", "p", "", false,
                out var id, out _, out _));
            Assert.NotNull(id);
            Assert.Equal(1, registry.CronCount);

            // 通过工具删
            var tool = CronDeleteTool.Create(registry);
            var args = new AIFunctionArguments { ["id"] = id! };
            var result = await tool.InvokeAsync(args);

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Deleted:", text);
            Assert.Equal(0, registry.CronCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_UnknownId_ReturnsErrorText()
    {
        var registry = NewRegistry();
        try
        {
            var tool = CronDeleteTool.Create(registry);
            var args = new AIFunctionArguments { ["id"] = "cron-nonexistent" };
            var result = await tool.InvokeAsync(args);

            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("Unknown", text);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_NoPolicyParameter_FactoryWorksWithoutPolicy()
    {
        // Phase 4 决策 #1:CronDelete 不接受 policy 参数 —— 删除 cron 任务不需要二次审批。
        // 此测试断言:CronDeleteTool.Create(registry) 单参数编译可用 + 能成功删除(证明 factory 形态正确)。
        var registry = NewRegistry();
        try
        {
            Assert.True(registry.TryAddCron("*/15 * * * *", "x", "p", "", false,
                out var id, out _, out _));

            // 单参工厂(无 policy)
            var tool = CronDeleteTool.Create(registry);
            Assert.NotNull(tool);

            var args = new AIFunctionArguments { ["id"] = id! };
            var result = await tool.InvokeAsync(args);

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Deleted:", text);
            Assert.Equal(0, registry.CronCount);
        }
        finally { await registry.DisposeAsync(); }
    }
}