using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 进程执行器(系统实现)—— 用 System.Diagnostics.Process 跑 ProcessSpec。
    /// Phase 6 唯一实现;Phase 6+ 可加 Mock/Sandbox。
    /// </summary>
    /// <remarks>
    /// 关键设计(都是 ClawAgent 趟过的坑):
    /// 
    /// 1) **进程树 kill**:Bash 起子 shell(`bash -c "sleep 100 &"`),如果只 Kill 主进程,
    ///   子进程变孤儿继续跑,泄漏 Process 句柄 + 占着 CPU/IO。
    ///   解决:Process.Kill(entireProcessTree: true)(.NET Core 3.0+)
    ///   限制:Windows 上 Kill(true) 对一些反病毒/系统进程无效;Linux 上对 zombie 进程无效
    /// 
    /// 2) **stdout/stderr 异步并发捕获**:两个事件(OutputDataReceived / ErrorDataReceived)
    ///   各开一个 TaskCompletionSource,等两边都关闭后才算"读完了"。
    ///   必须等:Process.Exited 触发时,内部 buffer 可能还有数据没写完,直接读会丢尾巴。
    /// 
    /// 3) **超时 vs 取消的区分**:
    ///   - 调用方取消(caller CT)→ 走 Process.Kill + 抛 OperationCanceledException
    ///   - 超时(内部 CTS.CancelAfter)→ 走 Process.Kill + 返回 ProcessResult.TimedOut=true
    ///   两者内部都是 OperationCanceledException,但区分对待:
    ///   调用方取消 = "我不想要这个结果了",超时 = "进程跑飞了,告诉 LLM 重试"
    /// 
    /// 4) **不用 ProcessStartInfo.Arguments 字符串,用 ArgumentList**:
    ///   字符串版本要做 shell quoting(空格、引号、$ 这些),容易引号注入
    ///   ArgumentList 是结构化参数,框架自己处理 quoting,跨平台一致
    /// 
    /// 5) **编码**:
    ///   StandardOutputEncoding/StandardErrorEncoding 显式设 Encoding.UTF8 →
    ///   .NET 把子进程 pipe 字节按 UTF-8 解码(不再用 OEM/ANSI codepage)
    ///   Windows 子进程(尤其是 PowerShell 5.1)默认发 OEM/UTF-16,不是 UTF-8 —— 所以光设 .NET 侧不够,
    ///   调用方还要在 -Command 前加 "[Console]::OutputEncoding=[Text.Encoding]::UTF8;" 让子进程自己也发 UTF-8
    ///   Bash 子进程通过 spec.Environment 设 LC_ALL=C.UTF-8 + LANG=C.UTF-8 + PYTHONIOENCODING=utf-8
    /// </remarks>
    public sealed class SystemProcessRunner : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(ProcessSpec spec, int timeoutMs, CancellationToken cancellationToken)
        {
            // 防御:FileName 不能为空
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(spec.FileName);
            // 1) 构造 ProcessStartInfo —— 所有"跑之前"的配置都先设好
            //    UseShellExecute=false:不走 shell(避免 cmd.exe /c 注入)
            //    CreateNoWindow=true:不弹黑窗(GUI 友好)
            //    RedirectStandardOutput/Error=true:必须开,否则事件订阅抛 InvalidOperationException
            //    RedirectStandardInput= spec.Stdin!=null:只在有 stdin 时开(否则关掉,避免空 stdin 阻塞)
            var psi = new ProcessStartInfo
            {
                FileName = spec.FileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = spec.Stdin != null,
                // 重定向 pipe 时 .NET 默认按子进程 OEM/ANSI codepage 解码 → 中文 Windows 变 GBK 乱码
                //   显式 UTF-8 让 .NET 按 UTF-8 解码(子进程是否发 UTF-8 取决于调用方 —— 见 PowerShell prefix / Bash env)
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            // 2) ArgumentList.Add(每条参数独立加)—— 框架自动做 quoting
            //    不用 psi.Arguments = "...",后者要手写引号转义,容易注入漏洞
            foreach (var arg in spec.Arguments)
            {
                psi.ArgumentList.Add(arg);
            }
            // 3) WorkingDirectory 不传 → 继承父进程(CWD)
            //    BashTool 通常会显式传 spec.WorkingDirectory = workspaceRoot,这里就跟着用
            if (!string.IsNullOrEmpty(spec.WorkingDirectory))
            {
                psi.WorkingDirectory = spec.WorkingDirectory;
            }
            // spec.Environment 不为 null 时,按 key 覆盖父进程环境变量
            //   psi.Environment 在 .NET 上是"父 env 拷贝 + 按 key 覆盖",PATH / HOME / USERPROFILE 等会自动继承
            if (spec.Environment is not null)
            {
                foreach (var (k, v) in spec.Environment)
                {
                    psi.Environment[k] = v;
                }
            }
            // 4) 启动进程 + 准备 stdout/stderr 异步捕获
            //    Stopwatch 记录总耗时,从启动前开始计
            var stopwatch = Stopwatch.StartNew();
            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            // 两个独立 StringBuilder —— stdout 和 stderr 必须分开存,LLM 看到才能区分
            // 不能用单个 + 标签合并,因为 LLM 期望 raw stream 顺序,合并后重排
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            // 两个 TaskCompletionSource —— 标记"这个流的读取已经结束"
            // 用 TCS 是因为 OutputDataReceived 事件没"流关闭"信号,要靠 OutputDataReceived 之后再无数据 + Exited 事件来推断
            var stdoutClosed = new TaskCompletionSource();
            var stderrClosed = new TaskCompletionSource();
            // 订阅事件:OutputDataReceived 每拿到一行就回调一次(空行也算,end-of-stream 触发 null)
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) stdoutClosed.TrySetResult();
                else stdout.AppendLine(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) stderrClosed.TrySetResult();
                else stderr.AppendLine(e.Data);
            };
            // 5) 启动 + 订阅事件(注意:必须 Start 之后才能 BeginOutputReadLine,顺序反了会抛)
            try
            {
                process.Start();
            }
            catch (Exception ex)
            {
                // 启动失败(命令不存在 / 没权限 / 路径错) —— 包成 ProcessResult 抛出
                // 为什么用 ProcessResult 而不是抛:调用方(BashTool)会"统一把所有失败转 [Exec Error] 字符串"
                // 抛出去再被 BashTool 抓住 = 多一层栈;直接给 -1 + stderr 描述更直接
                stopwatch.Stop();
                return new ProcessResult(-1, string.Empty,
                    $"Failed to start process '{spec.FileName}': {ex.Message}",
                    stopwatch.ElapsedMilliseconds, TimedOut: false);
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // 6) 超时控制 —— CreateLinkedTokenSource 把"调用方取消"和"超时"合并
            //    后续任何一个触发,linkedCt 都会取消
            //    WaitForExitAsync(CancellationToken) 在 .NET 5+ 是真异步,不等进程死透才返回
            using var timeoutCts = new CancellationTokenSource();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            timeoutCts.CancelAfter(timeoutMs);  // 超时触发 linkedCt
            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 区分"调用方取消"和"超时":
                //   cancellationToken.IsCancellationRequested=true → 调用方不想等了
                //   cancellationToken.IsCancellationRequested=false → 是超时(不是调用方取消)
                // 两种都走 Kill(entireProcessTree=true),但超时设 timedOut=true,让 LLM 区分
                timedOut = !cancellationToken.IsCancellationRequested;
                TryKillTree(process);
                // 重新抛 OperationCanceledException 给调用方(如果是调用方取消的话)
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            // 7) 等 stdout/stderr 读完(必须!否则末尾几行可能丢)
            //    Exited 事件触发时,内部 pipe 还没写完,BeginOutputReadLine 的回调还在路上
            //    等 TCS 是"等到 OutputDataReceived 收到 null(流关闭信号)"
            //    设个上限避免万一进程僵死:5 秒后强制返回
            var drainTimeout = Task.Delay(TimeSpan.FromSeconds(5));
            await Task.WhenAny(Task.WhenAll(stdoutClosed.Task, stderrClosed.Task), drainTimeout).ConfigureAwait(false);
            stopwatch.Stop();
            return new ProcessResult(
                ExitCode: timedOut ? -1 : process.ExitCode,  // 超时时 ExitCode=-1 约定
                Stdout: stdout.ToString(),
                Stderr: stderr.ToString(),
                DurationMs: stopwatch.ElapsedMilliseconds,
                TimedOut: timedOut);
        }

        // 进程树 kill —— 静默吞所有异常
        // 为什么不抛:进程可能已经死了(竞争),或权限不够杀不掉 —— 不应该让 runner 崩
        // 整个 runner 的契约是"尽量返回 ProcessResult",不是"保证进程被清理"
        private static void TryKillTree(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 静默:Kill 失败不影响 RunAsync 返回结果
            }
        }
    }
}
