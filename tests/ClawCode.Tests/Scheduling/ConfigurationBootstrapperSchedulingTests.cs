using ClawCode.Host.Configuration;
using Xunit;

namespace ClawCode.Tests.Scheduling;

public class ConfigurationBootstrapperSchedulingTests
{
    private const string UserConfigDir = @"C:\Users\Administator\.clawcode";

    /// <summary>
    /// 跑 Load 真实加载 ~/.clawcode/appsettings.json 验证:
    /// Phase 2 把 SchedulingConfig 类型从 ClawCode.Host.Configuration 迁到
    /// ClawCode.Agents.Scheduling 后,Bind 仍按字段名工作 -- 类型位置变了,
    /// 字段集/默认值未变,所以 section "Scheduling" 仍能反序列化。
    /// </summary>
    [Fact]
    public void Load_RealAppSettings_BindsSchedulingSection()
    {
        // 跳过环境里没有这个目录的情况(避免 CI 上 flake)
        if (!System.IO.Directory.Exists(UserConfigDir))
        {
            return; // act like Skip
        }

        var appConfig = ConfigurationBootstrapper.Load(UserConfigDir);

        // 类型层面:Phase 2 应该是 ClawCode.Agents.Scheduling.SchedulingConfig
        Assert.IsType<ClawCode.Agents.Scheduling.SchedulingConfig>(appConfig.Scheduling);

        // appsettings.json 里的显式值
        Assert.True(appConfig.Scheduling.Enabled);
        Assert.Equal(32, appConfig.Scheduling.MaxJobs);
        Assert.True(appConfig.Scheduling.PersistJobs);
        Assert.Equal("", appConfig.Scheduling.CronPersistFile);
        Assert.Equal(60_000, appConfig.Scheduling.DefaultMonitorTimeoutMs);
        Assert.Equal(3_600_000, appConfig.Scheduling.MaxMonitorDurationMs);
        Assert.False(appConfig.Scheduling.AllowShellInMonitor);
        Assert.Equal(7 * 24 * 3600 * 1000, appConfig.Scheduling.MaxWakeupLeadTimeMs);
    }

    /// <summary>
    /// Phase 9.0:验证新增的 DefaultTimezone 字段能从 appsettings.json 的 Scheduling section 绑定。
    /// 用临时目录写一份最小 config,避免依赖用户级目录(CI 上更稳)。
    /// </summary>
    [Fact]
    public void DefaultTimezone_BindsFromJson()
    {
        var tempDir = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"claw-cfg-tz-{System.Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            var json = """
            {
              "Scheduling": {
                "Enabled": true,
                "DefaultTimezone": "Asia/Shanghai"
              }
            }
            """;
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "appsettings.json"), json);

            var appConfig = ConfigurationBootstrapper.Load(tempDir);
            Assert.Equal("Asia/Shanghai", appConfig.Scheduling.DefaultTimezone);
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
