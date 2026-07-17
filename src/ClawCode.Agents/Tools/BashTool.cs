using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.Core.PlanMode;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// Bash 命令执行工具 —— Phase 6 集成层。
    /// 串起 ICommandPermissionPolicy + IProcessRunner + IFrameworkApprovalCallback + WorkspacePathResolver,
    /// 完成"权限检查 → 审批 → 路径检查 → 超时控制 → 执行 → 截断 → 格式化"全流程。
    /// </summary>
    /// <remarks>
    /// 执行流程(每条命令都走这 7 步):
    ///   (1) 权限策略:policy 拒绝 → 直接返回 [Blocked](不跑、不问)
    ///   (2) 审批:policy 问 → 调 approval.Ask 用户 → 拒绝也返回 [Blocked]
    ///   (3) 工作目录:越界 → 调 approval.RequestOutsideWorkspaceAccessAsync("exec", ...)
    ///   (4) 超时 clamp:[1000, 3000000]ms,防 LLM 给 0 或 int.MaxValue
    ///   (5) 构造 ProcessSpec(bash -c "command") + runner 执行
    ///   (6) 输出截断:byte-then-line,超 50KB/2000 行加 footer
    ///   (7) 格式化为 "exit_code / duration_ms / ... --- stdout --- --- stderr ---"
    /// 
    /// 跨平台:FileName="bash" 走 PATH 查找
    ///   - Windows:依赖 git-bash 或 WSL(常见 dev 环境都有)
    ///   - Linux:   /usr/bin/bash
    ///   - Mac:     /bin/bash
    ///   Phase 6 不做平台特定 fallback(那需要 PowerShellTool 跟 BashTool 配合),先 bash-only
    /// 
    /// 永远不抛:所有失败(权限拒绝/审批拒绝/cwd 越界/启动失败/超时)都返回带前缀的字符串
    ///   LLM 看前缀调策略:[Blocked] 换命令 / [Access Denied] 换路径 / [Exec Error] 检查环境
    /// </remarks>
    public sealed class BashTool
    {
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
        // Phase 4:policy 由 ToolApprovalAgent 拦;此字段保留仅为 AllowAllPolicy 安全默认(测试 / 直接调用场景)
        private readonly ICommandPermissionPolicy _permissions;
        private readonly IProcessRunner _runner;
        // 编译产物过滤:挡 bin/ obj/ node_modules/ .git/ 等(跟 Read/Write/Edit/Grep/Glob 同款)
        //   bash 命令经常含 `rm -rf node_modules`、`find . -name '*.dll' -delete` 这种
        //   命中 ignore 的工作区相对路径会先挡,避免破坏工具自身 / 误删编译产物
        //   越界路径不参与(用户已通过越界审批/严格模式,有自己的理由)
        private readonly IgnoreFilter _ignoreFilter;
        // Phase 17:截断器抽到 IOutputTruncator 后面用;null 时兜底 new OutputTruncator()
        //   默认 null 保兼容(老调用方不传也能跑)
        private readonly IOutputTruncator _truncator;
        // Plan mode 状态 -- 非 null 且 active 时拒所有 shell 执行(返字符串不抛,跟 strictMode/approval 同款)
        private readonly PlanModeState? _planMode;

        public BashTool(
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

        [Description("Execute a bash command and return stdout, stderr, and exit code. Subject to permission policy: 'deny' rules block immediately, 'ask' rules require explicit user approval, 'allow' rules pass through. Commands exceeding the timeout are killed (with process tree).")]
        public async Task<string> BashAsync(
            [Description("Bash command to execute. Can be simple ('ls -la') or complex pipelines ('find . -name \"*.cs\" | xargs grep \"TODO\"'). Will be passed to 'bash -c'.")]
            string command,
            [Description("Working directory. Defaults to workspace root. Must be inside workspace unless explicitly approved.")]
            string? cwd = null,
            [Description("Timeout in milliseconds. Defaults to 30000. Clamped to [1000, 300000]. On timeout, the process tree is killed.")]
            int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            // Phase 4:policy.Evaluate + Ask 分支已迁到 ToolApprovalAgent + AutoApprovalRules
            //   工具内部不再调 policy/approval;未经 ClawAgent 包装直接调用(测试 / 命令行 ad-hoc)
            //   时,工具会无审批直跑 —— 生产环境始终走 ClawAgent + ToolApprovalAgent
            // 拦截 `~` 路径 —— 在 Windows 上 bash 通常是 WSL/git-bash,
            //   `~` 在 WSL bash 里解析为 /home/<user>(Linux 家目录),跟 workspace 的 Windows 路径不互通,
            //   LLM 写文件会落进 WSL 文件系统,后续工具调不到
            // 反斜杠转义的 \~ 视为合法(shell 取消 ~ 的特殊含义)
            if (ContainsUnescapedTilde(command))
            {
                return $"[Blocked] bash: command contains '~' which on Windows resolves to WSL home ({System.Environment.GetEnvironmentVariable("HOME") ?? "/home/<user>"}), " +
                       "not the workspace. Use a workspace-relative path (e.g. ./scripts/x.py) or a Windows absolute path (e.g. C:\\Users\\<user>\\...).";
            }

            // Plan mode 门禁:active 时拒所有 shell 执行(返字符串不抛,跟 strictMode/approval 同款)
            //   放最前 -- 别先跑 ContainsUnescapedTilde 之类的检查再拒,浪费
            if (_planMode?.IsPlanModeActive() == true)
            {
                return "[Plan Mode] Plan mode is active. Call ExitPlanMode to get user approval before modifying files or running commands.";
            }
            // (3) Allow:直通,不问

            // (4) 工作目录检查 —— 跟文件工具一模一样的模式
            //    用 "exec" 作为 operation(不是 "read"/"write"):UI/审计据此分类
            //    越界审批 RequestOutsideWorkspaceAccessAsync 保留 —— 这是执行中判断的(目标 cwd),
            //    跟 ToolApprovalAgent 拦的"policy.Ask"是不同维度;policy 决定"这条命令能不能跑",
            //    越界审批决定"能不能离开 workspace"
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

            // (4.5) 编译产物过滤 —— 跟 Read/Write/Edit/Grep/Glob 同款
            //   bash 跑的是命令不是单文件,用 BashPathExtractor 抽出所有绝对路径
            //   逐个跟 IgnoreFilter 比,任意一个命中 → 整条命令拒绝(防 rm -rf node_modules 类操作)
            //   越界路径不参与(用户已通过越界审批/严格模式,有自己的理由;不能用 ignore 再挡一次)
            //   故意不解析相对路径(./bin/foo)—— BashPathExtractor 现状不抽,避免跟 LLM 自主的路径推断打架
            foreach (var absPath in BashPathExtractor.ExtractAbsolutePaths(command))
            {
                if (!IsPathInsideWorkspace(absPath)) continue;  // 越界路径不参与 ignore 检查
                var relPath = Path.GetRelativePath(_paths.WorkspaceRoot, absPath).Replace('\\', '/');
                if (_ignoreFilter.ShouldIgnore(relPath))
                {
                    return $"[Ignored] bash: {command}\nReason: path '{absPath}' matched ignore filter (compiled artifact or VCS metadata). " +
                           $"If you really need to operate on this path, ask the user to add a .clawcodeignore override.";
                }
            }

            // (5) Clamp timeout —— 防止 LLM 给 0(瞬间超时)或 int.MaxValue(永不超时)
            var timeout = Math.Clamp(timeoutMs ?? DefaultTimeoutMs, MinTimeoutMs, MaxTimeoutMs);

            // (6) 构造 ProcessSpec + Run
            //    Phase 16b:git-bash `/etc/profile` 启动时会覆盖父进程 PATH(直接赋值,不是 prepend)
            //    → dotnet 等父能解析的命令在 bash 里找不到
            //    修法:在 bash -c 里 prepend 父进程 PATH 到 bash 的 PATH:
            //      `export PATH="$PATH:<父PATH>"; <userCommand>`
            //    - 父进程 PATH 从 Environment.GetEnvironmentVariable("PATH") 拿
            //    - $PATH 留在前面(在 bash 自己 set 完之后再 prepend 父)→ git-bash 自带的路径不丢
            //    - 父 PATH 转义掉 " ` $ 三种会破坏引号边界的字符 → 防止注入
            //    - 父 PATH 为空(Linux 上罕见) → 不 wrap,行为同 Phase 6/6.1
            //    - 整条 wrap 走一个 -c arg(ProcessSpec.Arguments 的 List 形式,自己 escaping 一次到位)
            var escapedParentPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("`", "\\`")
                .Replace("$", "\\$");
            var bashArgs = string.IsNullOrEmpty(escapedParentPath)
                ? command
                : $"export PATH=\"$PATH:{escapedParentPath}\"; {command}";
            // Environment 强制 UTF-8 locale + Python IO 编码:glibc / macOS 10.15+ / git-bash / WSL 都有 C.UTF-8
            //   缺 C.UTF-8 的罕见环境(Alpine musl < 3.17)会失败 -- 比静默 GBK 乱码好
            var spec = new ProcessSpec(
                FileName: "bash",
                Arguments: new[] { "-c", bashArgs },
                WorkingDirectory: workingDir,
                Environment: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["LC_ALL"] = "C.UTF-8",
                    ["LANG"] = "C.UTF-8",
                    ["PYTHONIOENCODING"] = "utf-8",
                });
            ProcessResult result;
            try
            {
                result = await _runner.RunAsync(spec, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 调用方取消(不是超时 —— 超时由 runner 内部处理,返回 TimedOut=true 不抛)
                // 重抛还是返回字符串?返回字符串让 LLM 看到 "[Cancelled]",可以决定要不要重试
                return $"[Cancelled] bash: {command}";
            }
            catch (Exception ex)
            {
                // 启动失败(命令不存在 / 路径错 / 没权限)或其他未知异常
                // 包成 [Exec Error] 字符串,LLM 看到会调:换命令 / 检查环境 / 提示用户装 bash
                return $"[Exec Error] bash: {command}\n{ex.Message}\n(hint: is bash installed and on PATH? on Windows: install git-bash or WSL)";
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
            return $"[Blocked] bash: {command}\nReason: {reason ?? "policy denied"}";
        }

        // 检测命令里的未转义 `~`(用于在 Windows 上拦截 WSL 家目录解析)
        //   \\~ 算转义(shell 取消特殊含义)→ 跳过
        //   ~ 出现在双引号内也算(shell 会扩展,跟未转义一样)→ 视为危险
        //   简化判断:任何"前一个字符不是 \"的 ~"都拦截
        //   会有误报(如正则 /foo~bar/),但 LLM 在 Bash 里用 ~ 做正则锚点极少见,
        //   而且 grep -E '~pattern' 可以用 grep -- '~pattern' 替代,影响小
        private static bool ContainsUnescapedTilde(string command)
        {
            for (var i = 0; i < command.Length; i++)
            {
                if (command[i] != '~') continue;
                if (i > 0 && command[i - 1] == '\\') continue;
                return true;
            }
            return false;
        }

        // 判断 absPath 是否在 workspace 内(用 WorkspacePathResolver 的归一化 + 平台感知比较)
        //   - 平台感知:Windows/macOS 大小写不敏感,Linux 大小写敏感
        //     (不直接用 resolver.ResolveFilePath —— 它在 strict 模式下越界会抛,而我们这里只想"问"一下)
        //   - 末尾 separator 跟 _paths.WorkspaceRoot 形式一致(都补了 trailing separator)
        private bool IsPathInsideWorkspace(string absPath)
        {
            try
            {
                var normalized = Path.GetFullPath(absPath);
                // 跟 WorkspacePathResolver.ToResult 同样的归一化(目录补 trailing /)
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
                // 路径非法(空、含 \0 等)→ 视为"不在 workspace 内",跳过 ignore 检查(不影响主流程)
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
            sb.AppendLine($"shell: bash");
            sb.AppendLine($"binary: bash");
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
