using ClawCode.Agents.Scheduling;
using ClawCode.Agents.Tools;
using ClawCode.Tests.TestHelpers;
using Microsoft.Extensions.AI;
using Xunit;

namespace ClawCode.Tests.Scheduling;

/// <summary>
/// Phase 8:MonitorTool 单元测试 —— 验证 block / background / polling / pattern / shell / timeout 全链路。
///   这是 5 个工具里最复杂的(550+ 行),所有测试用 Windows 兼容的 cmd.exe / 短 durationMs 控制测试时长。
/// </summary>
public class MonitorToolTests
{
    // 跨平台 shell —— Windows 走 cmd.exe /c echo,Linux 走 /bin/sh -c echo。
    // 这里统一用 cmd.exe(/c echo &lt;text&gt;),所有 Windows 测试机器都自带 cmd.exe。
    private static readonly string s_echoCmd = OperatingSystem.IsWindows()
        ? "cmd.exe /c echo hello"
        : "/bin/sh -c \"echo hello\"";

    private static readonly string s_echoWorldCmd = OperatingSystem.IsWindows()
        ? "cmd.exe /c echo world"
        : "/bin/sh -c \"echo world\"";

    private static readonly string s_echoAabbccCmd = OperatingSystem.IsWindows()
        ? "cmd.exe /c echo aabbcc"
        : "/bin/sh -c \"echo aabbcc\"";

    // "sleep 10" 的跨平台版本 —— Windows 没有 sleep,改用 timeout(短时长)
    // 实际上 cmd.exe 的 timeout 命令有 1s 精度且有 pause 提示;改用 ping localhost 模拟等待:
    //   ping -n 10 127.0.0.1  -> 约 9 秒
    //   但我们 durationMs=500,所以只要 500ms 后还活着就算超时。
    // 用 ping localhost -n 30(~29s),足够慢,被 timeout 截断。
    private static readonly string s_slowCmd = OperatingSystem.IsWindows()
        ? "ping -n 30 127.0.0.1"
        : "sleep 10";

    private static SchedulingRegistry NewRegistry(SchedulingConfig? cfg = null)
    {
        return new SchedulingRegistry(
            cfg ?? new SchedulingConfig
            {
                PersistJobs = false,
                DefaultMonitorTimeoutMs = 5000,
                MaxMonitorDurationMs = 60_000,
            });
    }

    private static SchedulingConfig DefaultConfig() => new()
    {
        PersistJobs = false,
        DefaultMonitorTimeoutMs = 5000,
        MaxMonitorDurationMs = 60_000,
    };

    private static AIFunctionArguments Args(
        string command,
        string pattern = "",
        int durationMs = 0,
        string mode = "block",
        string workingDirectory = "")
    {
        return new AIFunctionArguments
        {
            ["command"] = command,
            ["pattern"] = pattern,
            ["durationMs"] = durationMs,
            ["mode"] = mode,
            ["workingDirectory"] = workingDirectory,
        };
    }

    [Fact]
    public async Task Invoke_BlockMode_EchoHello_ReturnsHello()
    {
        var registry = NewRegistry();
        try
        {
            var tool = MonitorTool.Create(registry, DefaultConfig(), permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args(command: s_echoCmd, durationMs: 2000));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Monitor:", text);
            Assert.Contains("hello", text);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_BackgroundMode_ReturnsMonitorId()
    {
        var registry = NewRegistry();
        try
        {
            var tool = MonitorTool.Create(registry, DefaultConfig(), permissions: new AllowPolicy());
            var result = await tool.InvokeAsync(Args(
                command: s_echoWorldCmd,
                durationMs: 2000,
                mode: "background"));

            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Monitor:", text);
            Assert.Contains("mon-", text);
            Assert.Equal(1, registry.MonitorCount);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_PollingExistingMonitor_ReturnsSnapshot()
    {
        var registry = NewRegistry();
        try
        {
            var tool = MonitorTool.Create(registry, DefaultConfig(), permissions: new AllowPolicy());

            // 1) 启动 background monitor
            var bgResult = await tool.InvokeAsync(Args(
                command: s_echoCmd,
                durationMs: 2000,
                mode: "background"));
            var bgText = bgResult.ToString() ?? string.Empty;
            Assert.Contains("mon-", bgText);

            // 解析出 monitor id(格式:mon-xxxxxx,10 chars)
            var id = ExtractMonitorId(bgText);
            Assert.NotNull(id);

            // 2) 等命令自然结束(几百 ms)
            await Task.Delay(500);

            // 3) 用 id poll
            var pollResult = await tool.InvokeAsync(Args(command: id!, durationMs: 0));
            var pollText = pollResult.ToString() ?? string.Empty;
            Assert.Contains("[Monitor:", pollText);
            Assert.Contains($"id={id}", pollText);
            // hello 应在输出里
            Assert.Contains("hello", pollText);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_UnknownMonitorId_ReturnsErrorText()
    {
        var registry = NewRegistry();
        try
        {
            var tool = MonitorTool.Create(registry, DefaultConfig(), permissions: new AllowPolicy());
            // 严格 mon-id 形态(10 chars,mon- + 6 base36 chars)但不在 registry 中
            // 真实随机:mon-abc123 形式
            var fakeId = "mon-abcd12";  // 长度 10 + 全 base36
            var result = await tool.InvokeAsync(Args(command: fakeId));
            var text = result.ToString() ?? string.Empty;
            Assert.StartsWith("[Error]", text);
            Assert.Contains("Unknown monitor id", text);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_InvalidCommand_ReturnsErrorText()
    {
        var registry = NewRegistry();
        try
        {
            var tool = MonitorTool.Create(registry, DefaultConfig(), permissions: new AllowPolicy());
            // 故意使用一个肯定不存在的可执行路径
            var bogusCmd = OperatingSystem.IsWindows()
                ? @"C:\nonexistent-binary-path-xyz\foo.exe"
                : "/nonexistent-binary-path-xyz/foo";
            var result = await tool.InvokeAsync(Args(command: bogusCmd, durationMs: 1000));
            var text = result.ToString() ?? string.Empty;
            // 启动失败应被捕获,结果包含 [Error] 标记
            Assert.Contains("[Monitor:", text);
            // status 应是 Failed 或包含 error 字样
            Assert.True(
                text.Contains("Failed", StringComparison.OrdinalIgnoreCase)
                || text.Contains("[Error]"),
                $"unexpected result text: {text}");
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_AllowShellFalse_RejectsShellMetachar()
    {
        // AllowShellInMonitor=false → 第一个 token 当 exe,后续 token 当 args。
        // 用 cmd 走 shell 管道 "|":AllowShellInMonitor=false 时 "| head" 被当 args,不会管道解释。
        // 验证:仍然能拿到 [Monitor:] 头(工具成功注册),但进程启动可能失败(FileName "echo|head" 不存在),
        //       status 应为 Failed 或输出包含 "failed to start" 字样。
        var registry = NewRegistry();
        try
        {
            var cfg = new SchedulingConfig
            {
                PersistJobs = false,
                DefaultMonitorTimeoutMs = 5000,
                MaxMonitorDurationMs = 60_000,
                AllowShellInMonitor = false,  // 关键:不允许 shell
            };
            var tool = MonitorTool.Create(registry, cfg, permissions: new AllowPolicy());

            // 用 cmd 自带 shell:cmd.exe /c "echo hello|findstr hello"
            //   AllowShellInMonitor=false → FileName=cmd.exe,args=[/c, "echo hello|findstr hello"]
            //   这条会真正跑 shell,因为 cmd.exe 是合法 exe,/c 后是它的参数。
            // 真正测 shell=false 的影响:用一个 fake shell 路径 + 管道 —— 但 FileName 必须是合法 exe。
            // 简化:用 echo|grep(直接 FileName=echo,|grep 是 args),FileName=echo 不存在 → 启动失败。
            var cmd = OperatingSystem.IsWindows() ? "echo|findstr hello" : "echo|grep hello";
            var result = await tool.InvokeAsync(Args(command: cmd, durationMs: 1000));
            var text = result.ToString() ?? string.Empty;
            // 工具注册成功 + 进入执行,要么自然成功(不期望),要么启动失败
            Assert.Contains("[Monitor:", text);
            // AllowShellInMonitor=false 时 "echo" 不是合法 Windows exe(FileName=echo,args=[|findstr, hello])
            // → 启动失败 → status=Failed
            // (Linux 上 echo 存在,所以可能不会失败 —— 加 OS 条件)
            if (OperatingSystem.IsWindows())
            {
                Assert.True(
                    text.Contains("failed to start", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Failed", StringComparison.OrdinalIgnoreCase),
                    $"expected shell=false to fail for non-exe 'echo' on Windows, got: {text}");
            }
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_BlockModeTimeout_ReturnsTimeoutError()
    {
        var registry = NewRegistry();
        try
        {
            var tool = MonitorTool.Create(registry, DefaultConfig(), permissions: new AllowPolicy());
            // slowCmd(ping -n 30)需要 30s,500ms durationMs 必超时
            var result = await tool.InvokeAsync(Args(command: s_slowCmd, durationMs: 500));
            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Monitor:", text);
            // status=timeout(小写,见 MonitorJobStatus 常量)
            Assert.Contains("status=timeout", text);
        }
        finally { await registry.DisposeAsync(); }
    }

    [Fact]
    public async Task Invoke_PatternMatched_EarlyExit()
    {
        var registry = NewRegistry();
        try
        {
            var tool = MonitorTool.Create(registry, DefaultConfig(), permissions: new AllowPolicy());
            // "echo aabbcc" → pattern "bb" 应在输出里找到 → Matched 早退出
            var result = await tool.InvokeAsync(Args(
                command: s_echoAabbccCmd,
                pattern: "bb",
                durationMs: 5000));
            var text = result.ToString() ?? string.Empty;
            Assert.Contains("[Monitor:", text);
            // matched=true + status=matched(MonitorJobStatus.Matched 是小写字符串)
            Assert.Contains("matched=True", text);
            Assert.Contains("status=matched", text);
            // 输出含 aabbcc
            Assert.Contains("aabbcc", text);
        }
        finally { await registry.DisposeAsync(); }
    }

    /// <summary>
    /// 从 "[Monitor: id=mon-abc123, ...]" 文本中提取 mon-XXXXXX 形式 id。
    /// </summary>
    private static string? ExtractMonitorId(string text)
    {
        var idx = text.IndexOf("id=mon-", StringComparison.Ordinal);
        if (idx < 0) return null;
        // id 长度固定 10
        if (text.Length < idx + 4 + 10) return null;
        return text.Substring(idx + 3, 10);
    }
}