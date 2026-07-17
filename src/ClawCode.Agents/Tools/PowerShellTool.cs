using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ClawCode.Agents.Tools
{
    public sealed class PowerShellTool
    {
        // 工具注册名 = "PowerShell"(AIFunctionFactory.Create 默认用方法名 PowerShellAsync 去 Async = "PowerShell")
        //
        // 平台策略(跟 DefaultTools.CreateShellToolSet 配合):
        //   - 仅在 Windows 注册(OperatingSystem.IsWindows() 为 true 时才挂进 allTools)
        //   - 非 Windows 平台不注册 -- LLM 看不到 PowerShell 工具,跨平台 shell 走 Bash
        //   - 在 Windows 上 PowerShell 是主 shell:Windows 原生命令(如 Get-ChildItem / Remove-Item /
        //     $env:VAR)应优先用 PowerShell,Bash 仅作为 Unix 风格命令的 fallback
        //
        // 为什么不在非 Windows 注册:
        //   - powershell 二进制在 Linux/macOS 上通常不在 PATH(pwsh 跟 powershell 是两个东西)
        //   - 即使装了 pwsh,非 Windows 用户更习惯 bash/zsh,暴露 PowerShell 工具是噪音
        //   - BashTool 已经跨平台(.NET ProcessStartInfo 在 Windows 上调 cmd/bash 都行)
        // 默认 30s,clamp 范围 1s - 5min
        // 30s 是 dotnet build 小项目 / git status / ls / cat 等典型命令的合理上限
        // 5min 是 dotnet build 大项目 / dotnet test 全套 / npm install 的实际需求
        private const int DefaultTimeoutMs = 30_000;
        private const int MinTimeoutMs = 1_000;
        private const int MaxTimeoutMs = 300_000;

        // 输出截断限制:50KB / 2000 行
        //   透传给 IOutputTruncator;常量仍保留做 options 默认值组装
        //   50KB:一次 LLM 上下文能吃下的大致上限(dotnet build 错误可能 100KB,截一半 LLM 也能修)
        //   2000 行:大项目 build 输出常见 5000+ 行,截到 2000 让 LLM 还能 grep 关键错误
        private const int MaxOutputBytes = 50_000;
        private const int MaxOutputLines = 2_000;

        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        private readonly ICommandPermissionPolicy _permissions;
        private readonly IProcessRunner _runner;
        // 编译产物过滤:挡 bin/ obj/ node_modules/ .git/ 等(跟 BashTool 同款)
        //   PowerShell 跟 Bash 一样跑命令,需要从命令里抽绝对路径再跟 IgnoreFilter 比
        //   越界路径不参与(用户已通过越界审批/严格模式)
        private readonly IgnoreFilter _ignoreFilter;
        // Phase 17:截断器抽到 IOutputTruncator 后面用;null 时兜底 new OutputTruncator()
        //   默认 null 保兼容(老调用方不传也能跑)
        private readonly IOutputTruncator _truncator;
        // Plan mode 状态 -- 非 null 且 active 时拒所有 shell 执行(返字符串不抛,跟 strictMode/approval 同款)
        private readonly PlanModeState? _planMode;

        public PowerShellTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            IProcessRunner? runner = null,
            IOutputTruncator? truncator = null,
            PlanModeState? planMode = null)
        {
            // 跟其他工具的"实例 + 构造注入"模板一致
            // permission/runner/truncator 给 null 时用安全默认(AllowAllPolicy = 全 Ask;SystemProcessRunner = 真跑;OutputTruncator = surrogate-safe)
            //   Phase 6 起步用默认,Phase 9 引入 appsettings.json 后从配置读
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            _permissions = permissions ?? new AllowAllPolicy();
            _runner = runner ?? new SystemProcessRunner();
            _ignoreFilter = IgnoreFilter.WithDefaults(workspaceRoot ?? Environment.CurrentDirectory);
            _truncator = truncator ?? new OutputTruncator();
            _planMode = planMode;
        }

        [Description("Windows primary shell - only available on Windows (not registered on Linux/macOS; use Bash there). " +
            "On Windows, prefer PowerShell for Windows-native commands (Get-ChildItem, Remove-Item, $env:VAR, registry, WMI); " +
            "use Bash only for Unix-style commands. " +
            "Execute a PowerShell command and return stdout, stderr, and exit code. " +
            "Subject to permission policy: 'deny' rules block immediately, 'ask' rules require explicit user approval, 'allow' rules pass through. " +
            "Commands exceeding the timeout are killed (with process tree).")]
        public async Task<string> PowerShellAsync(
            [Description("PowerShell command to execute. Can be simple ('ls -la') or complex pipelines ('find . -name \"*.cs\" | xargs grep \"TODO\"'). Will be passed to 'powershell -Command'.")]
            string command,
            [Description("Working directory. Defaults to workspace root. Must be inside workspace unless explicitly approved.")]
            string? cwd = null,
            [Description("Timeout in milliseconds. Defaults to 30000. Clamped to [1000, 300000]. On timeout, the process tree is killed.")]
            int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            // Plan mode 门禁:active 时拒所有 shell 执行(返字符串不抛,跟 strictMode/approval 同款)
            if (_planMode?.IsPlanModeActive() == true)
            {
                return "[Plan Mode] Plan mode is active. Call ExitPlanMode to get user approval before modifying files or running commands.";
            }
            // Phase 4:policy.Evaluate + Ask 分支已迁到 ToolApprovalAgent + AutoApprovalRules
            //   工具内部不再调 policy/approval;越界 cwd 仍走 RequestOutsideWorkspaceAccessAsync
            // (4) 工作目录检查 —— 跟文件工具一模一样的模式
            //    用 "exec" 作为 operation(不是 "read"/"write"):UI/审计据此分类
            var access = _paths.ResolveDirectoryPath(cwd);
            if (access.IsOutsideWorkspace)
            {
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{cwd ?? "(workspace root)"}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                var dirDecision = await _approval.RequestOutsideWorkspaceAccessAsync("exec", access.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!dirDecision.Approved)
                {
                    return $"[Access Denied] {dirDecision.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            var workingDir = access.Path;

            // (4.5) 编译产物过滤 —— 跟 Read/Write/Edit/Grep/Glob/BashTool 同款
            //   用 BashPathExtractor 抽出所有绝对路径,逐个跟 IgnoreFilter 比
            //   任意一个命中 → 整条命令拒绝(防 Remove-Item -Recurse node_modules 类操作)
            //   越界路径不参与(用户已通过越界审批/严格模式,有自己的理由;不能用 ignore 再挡一次)
            foreach (var absPath in BashPathExtractor.ExtractAbsolutePaths(command))
            {
                if (!IsPathInsideWorkspace(absPath)) continue;  // 越界路径不参与 ignore 检查
                var relPath = Path.GetRelativePath(_paths.WorkspaceRoot, absPath).Replace('\\', '/');
                if (_ignoreFilter.ShouldIgnore(relPath))
                {
                    return $"[Ignored] PowerShell: {command}\nReason: path '{absPath}' matched ignore filter (compiled artifact or VCS metadata). " +
                           $"If you really need to operate on this path, ask the user to add a .clawcodeignore override.";
                }
            }

            // (5) Clamp timeout —— 防止 LLM 给 0(瞬间超时)或 int.MaxValue(永不超时)
            var timeout = Math.Clamp(timeoutMs ?? DefaultTimeoutMs, MinTimeoutMs, MaxTimeoutMs);

            // (6) 构造 ProcessSpec + Run
            //    powershell -Command "command":整条命令作为 PowerShell 命令执行(支持管道 / 重定向 / 通配)
            //    不用 RawArgs:那条路径要手写 shell quoting,容易注入
            //    PsUtf8Prefix:让 PowerShell 5.1 子进程把 stdout/stderr 改成 UTF-8 编码(默认是 OEM/ANSI -> 中文 Windows 是 GBK)
            //      只设 .NET 侧 StandardOutputEncoding=UTF8 不够 -- 子进程得自己发 UTF-8 字节才对
            //      幂等:用户命令也设这个就重复设,无害
            const string PsUtf8Prefix = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; ";
            var spec = new ProcessSpec(
                FileName: "powershell",
                Arguments: new[] { "-NoProfile", "-NonInteractive", "-Command", PsUtf8Prefix + command },
                WorkingDirectory: workingDir);
            ProcessResult result;
            try
            {
                result = await _runner.RunAsync(spec, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 调用方取消(不是超时 —— 超时由 runner 内部处理,返回 TimedOut=true 不抛)
                // 重抛还是返回字符串?返回字符串让 LLM 看到 "[Cancelled]",可以决定要不要重试
                return $"[Cancelled] PowerShell: {command}";
            }
            catch (Exception ex)
            {
                // 启动失败(命令不存在 / 路径错 / 没权限)或其他未知异常
                // 包成 [Exec Error] 字符串,LLM 看到会调:换命令 / 检查环境 / 提示用户装 PowerShell
                return $"[Exec Error] PowerShell: {command}\n{ex.Message}\n(hint: is PowerShell installed and on PATH? on Windows: install PowerShell or WSL)";
            }

            // (7) 输出截断 + 格式化
            //    Phase 17:删掉本地 TruncateStream,改用 IOutputTruncator(行为兼容 —— 默认 50KB/2000 行/label)
            var stdoutOpt = new OutputTruncatorOptions(MaxOutputBytes, MaxOutputLines, "stdout");
            var stderrOpt = new OutputTruncatorOptions(MaxOutputBytes, MaxOutputLines, "stderr");
            var (stdout, _) = _truncator.Truncate(result.Stdout, stdoutOpt);
            var (stderr, _) = _truncator.Truncate(result.Stderr, stderrOpt);
            return FormatResult(command, workingDir, timeout, result, stdout, stderr);
        }

        // 格式化"被拦"输出 —— 跟前缀风格对齐
        private static string FormatBlocked(string command, string? reason)
        {
            return $"[Blocked] PowerShell: {command}\nReason: {reason ?? "policy denied"}";
        }

        // 判断 absPath 是否在 workspace 内(平台感知 + trailing-separator 归一化)
        //   跟 BashTool.IsPathInsideWorkspace 同款 —— 不复用是因为静态/实例字段在两个工具间搬运麻烦
        //   代码短,重写一份保证两个工具独立演进(改一个不影响另一个)
        private bool IsPathInsideWorkspace(string absPath)
        {
            try
            {
                var normalized = Path.GetFullPath(absPath);
                if (Directory.Exists(normalized))
                {
                    if (!normalized.EndsWith(Path.DirectorySeparatorChar))
                    {
                        normalized += Path.DirectorySeparatorChar;
                    }
                }
                var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return normalized.StartsWith(_paths.WorkspaceRoot, comparison);
            }
            catch
            {
                return true;
            }
        }

        // 格式化"跑完"输出
        //   头部:exit_code / duration_ms / timed_out / shell / binary / cwd / timeout_ms
        //   中段:--- stdout --- / --- stderr ---
        //   尾部:超时 → [Killed: ...]
        // 这格式跟 ripgrep / curl -v 类似,LLM 一眼能看
        private static string FormatResult(
            string command, string workingDir, int timeoutMs,
            ProcessResult result,
            string stdout, string stderr)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"exit_code: {result.ExitCode}");
            sb.AppendLine($"duration_ms: {result.DurationMs}");
            sb.AppendLine($"timed_out: {(result.TimedOut ? "true" : "false")}");
            sb.AppendLine($"shell: PowerShell");
            sb.AppendLine($"binary: PowerShell");
            sb.AppendLine($"cwd: {workingDir}");
            sb.AppendLine($"timeout_ms: {timeoutMs}");
            sb.AppendLine("--- stdout ---");
            sb.Append(stdout);
            if (stdout.Length > 0 && !stdout.EndsWith('\n')) sb.AppendLine();
            sb.AppendLine("--- stderr ---");
            sb.Append(stderr);
            if (stderr.Length > 0 && !stderr.EndsWith('\n')) sb.AppendLine();
            if (result.TimedOut)
            {
                sb.AppendLine("[Killed: command exceeded timeout; consider increasing timeout_ms or breaking the command into smaller steps]");
            }
            return sb.ToString();
        }
    }
}
