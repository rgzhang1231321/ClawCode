using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 进程执行抽象 —— Phase 6 第二块基石。
    /// Process.Start 的细节(超时、stdout/stderr 捕获、进程树 kill)集中在这一个接口后面。
    /// </summary>
    /// <remarks>
    /// 为什么需要抽象:Process.Start 是个"什么都干"的 API,但我们的需求很特定:
    ///   1) 异步执行(不阻塞主线程)
    ///   2) 超时(防止 dotnet build 卡 10 分钟)
    ///   3) 进程树 kill(bash 起子 shell 不会泄漏)
    ///   4) stdout/stderr 分别捕获(不合并 —— LLM 需要知道 stderr 的错误)
    ///   5) 超时 / 启动失败 / 取消 三种结束语义清晰区分
    /// 直接在 BashTool 里写这些 = 工具类承载太多关注点。抽到 ProcessRunner 后,
    /// BashTool 只关心"怎么把命令变成 ProcessSpec",执行细节全交给 runner。
    /// 
    /// Phase 6 唯一实现是 SystemProcessRunner(用 System.Diagnostics.Process)。
    /// Phase 6+ 可能加 MockProcessRunner(测试用)或 SandboxProcessRunner(走 Docker/WSL 隔离)。
    /// </remarks>
    public interface IProcessRunner
    {
        Task<ProcessResult> RunAsync(ProcessSpec spec, int timeoutMs, CancellationToken cancellationToken);
    }

    /// <summary>
    /// 进程启动规格 —— "我想跑什么"。BashTool 把 "git status" 翻译成这个对象,扔给 runner。
    /// </summary>
    /// <remarks>
    /// 为什么不直接传 string command:Process.Start 必须把命令拆成 FileName + Arguments,
    /// 字符串拼装(cmd.exe /c xxx vs 直接 exec xxx)有平台差异。
    /// 拆成 spec 后:
    ///   - 平台相关的事(用 bash 还是 pwsh 还是 sh)在 BashTool.BuildSpec 里集中处理
    ///   - runner 永远是 "FileName + Arguments + WorkingDirectory + Stdin",跟平台无关
    /// 这样写测试也容易 —— mock spec 跑 mock runner,不用 mock 整个 shell。
    /// </remarks>
    public sealed record ProcessSpec(
        string FileName,
        IReadOnlyList<string> Arguments,
        string? WorkingDirectory = null,
        string? Stdin = null,
        IReadOnlyDictionary<string, string>? Environment = null);

    /// <summary>
    /// 进程执行结果 —— "跑出来什么"。
    /// </summary>
    /// <remarks>
    /// ExitCode -1 是"被 kill"的约定(超时/外部取消统一用 -1,避免跟合法退出码冲突)
    /// TimedOut 单独字段:让 LLM 看到 "[Killed: timeout]" 而不是单纯一个 -1,
    /// LLM 才能知道"我下次给个更长 timeout 或换个命令"
    /// </remarks>
    public sealed record ProcessResult(
        int ExitCode,
        string Stdout,
        string Stderr,
        long DurationMs,
        bool TimedOut);
}
