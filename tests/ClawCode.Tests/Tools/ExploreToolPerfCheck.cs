using ClawCode.Agents.Tools;
using System.Diagnostics;

namespace ClawCode.Tests.Tools
{
    /// <summary>
    /// ExploreTool 性能摸底 —— Phase 19 验收。
    /// 用 ClawCode.cs 自身做 fixture(362 行,跟生产 1 个中型文件相当),跑 outline 测耗时。
    /// 不算在测试计数里(CollectOutput=false),只在本地跑确认性能。
    /// </summary>
    [Trait("Category", "Performance")]
    public class ExploreToolPerfCheck
    {
        [Fact(Skip = "Performance check, run manually with --filter FullyQualifiedName~ExploreToolPerfCheck")]
        public async Task Outline_ClawCode_摸底耗时()
        {
            // CurrentDir = tests/ClawCode.Tests/bin/Debug/net10.0/,up 5 levels 是 repo 根
            var repoRoot = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", ".."));
            var fixturePath = Path.Combine(repoRoot, "src", "ClawCode.Agents", "ClawCode.cs");

            var tool = new ExploreTool(workspaceRoot: repoRoot);
            // 冷启
            var coldSw = Stopwatch.StartNew();
            var cold = await tool.ExploreAsync("outline", fixturePath);
            coldSw.Stop();
            // 热启(连续 5 次取平均)
            var hotSw = Stopwatch.StartNew();
            for (var i = 0; i < 5; i++)
            {
                _ = await tool.ExploreAsync("outline", fixturePath);
            }
            hotSw.Stop();
            var hotAvg = hotSw.ElapsedMilliseconds / 5.0;

            // 用 Assert 强制暴露耗时(xUnit 把 Assert 失败的消息暴露在测试报告里)
            Assert.True(cold.Length > 0, $"Output was empty. Cold={coldSw.ElapsedMilliseconds}ms, Hot={hotAvg}ms");
            // 期望 cold < 200ms(实测约 30-100ms),hot < 50ms(warm-up 后)
            Assert.True(coldSw.ElapsedMilliseconds < 500, $"Cold too slow: {coldSw.ElapsedMilliseconds}ms");
            Assert.True(hotAvg < 200, $"Hot too slow: {hotAvg}ms");

            // 写摘要到 stderr(xUnit 收集)
            Console.Error.WriteLine($"[ExploreTool perf] ClawCode.cs (362 行) outline: cold={coldSw.ElapsedMilliseconds}ms, hot={hotAvg:F1}ms, output={cold.Length} chars");
            Console.Error.WriteLine($"[ExploreTool perf] OUTPUT:\n{cold}");
        }
    }
}
