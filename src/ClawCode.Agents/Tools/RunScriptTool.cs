using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 脚本执行工具 —— Phase 6 集成层,跟 BashTool 对称。
    /// 把"写代码"(WriteFile)和"执行代码"(RunScript)拆成两个独立工具。
    /// 解释器必须经过白名单检查,脚本路径走 workspace 越界审批,执行前弹审批面板。
    /// </summary>
    /// <remarks>
    /// 执行流程:
    ///   (1) 参数兜底:scriptPath / interpreter 缺失 → [Error]
    ///   (2) 解释器白名单检查:不在白名单 → [Blocked]
    ///   (3) WorkspacePathResolver 解析路径 → 越界走 RequestOutsideWorkspaceAccessAsync
    ///   (4) 文件存在性检查
    ///   (5) 读前 _previewLines 行用于审批展示
    ///   (6) 弹审批 RequestApprovalAsync("RunScript", ...)
    ///   (7) 超时 clamp:[1000, MaxTimeoutMs]
    ///   (8) 构造 ProcessSpec + runner 执行
    ///   (9) 输出截断 + 格式化
    ///
    /// 跟 BashTool 的关键区别:
    ///   - 不走 shell(bash -c),直接 exec interpreter scriptPath args
    ///   - 解释器必须是白名单里的精确命令名
    ///   - 始终弹审批(脚本是 LLM 生成的,每次执行都需确认)
    ///
    /// 参数传递:args 是 string[] 而非单个字符串 —— 每个元素是一个完整的 argv,
    ///   直接喂给 ProcessStartInfo.ArgumentList(框架负责 quoting,跨平台一致)。
    ///   这样 LLM 传 ["--input", "data with spaces.csv", "--verbose"] 不会因为空格炸掉。
    /// </remarks>
    public sealed class RunScriptTool
    {
        private const int MinTimeoutMs = 1_000;
        private const int MaxOutputBytes = 50_000;
        private const int MaxOutputLines = 2_000;

        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        private readonly IProcessRunner _runner;
        private readonly HashSet<string> _allowedInterpreters;
        private readonly int _defaultTimeoutMs;
        private readonly int _maxTimeoutMs;
        private readonly int _previewLines;

        public RunScriptTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            IReadOnlyCollection<string>? allowedInterpreters = null,
            int defaultTimeoutMs = 30_000,
            int maxTimeoutMs = 300_000,
            int previewLines = 50,
            IProcessRunner? runner = null)
        {
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            _runner = runner ?? new SystemProcessRunner();
            _allowedInterpreters = new HashSet<string>(
                allowedInterpreters ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            _defaultTimeoutMs = defaultTimeoutMs;
            _maxTimeoutMs = maxTimeoutMs;
            _previewLines = previewLines;
        }

        [Description("Execute a script file using a whitelisted interpreter. " +
            "The interpreter MUST be in the configured allow-list (see config Tools.RunScript.AllowedInterpreters). " +
            "The script path MUST be inside the workspace. " +
            "Prefer this tool over Bash/PowerShell heredocs for code execution: write the script via WriteFile first, then call RunScript.")]
        public async Task<string> RunScriptAsync(
            [Description("Absolute or relative path to the script file. Must be inside the workspace.")]
            string scriptPath,
            [Description("Interpreter command (e.g. 'python3', 'node', 'pwsh'). Must be in the configured allow-list.")]
            string interpreter,
            [Description("Optional arguments passed to the interpreter after the script path. " +
                "Each element is a separate argv value (no shell parsing, no quote stripping). " +
                "Example: [\"--input\", \"data with spaces.csv\", \"--verbose\"].")]
            string[]? args = null,
            [Description("Timeout in milliseconds. Defaults to Tools.RunScript.DefaultTimeoutMs (30000). Clamped to [1000, Tools.RunScript.MaxTimeoutMs].")]
            int? timeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            // (1) 参数兜底
            if (string.IsNullOrWhiteSpace(scriptPath))
            {
                return "[Error] RunScript requires a non-empty 'scriptPath' argument.";
            }
            if (string.IsNullOrWhiteSpace(interpreter))
            {
                return "[Error] RunScript requires a non-empty 'interpreter' argument.";
            }

            // 规范化 args:null / 全空 → null;否则过滤掉空字符串
            var sanitizedArgs = NormalizeArgs(args);

            // (2) 解释器白名单检查
            if (!_allowedInterpreters.Contains(interpreter))
            {
                var allowedList = _allowedInterpreters.Count > 0
                    ? string.Join(", ", _allowedInterpreters.OrderBy(x => x))
                    : "(none)";
                return $"[Blocked] runscript: interpreter '{interpreter}' not in allow-list (allowed: {allowedList})";
            }

            // (3) 路径解析 + 越界审批
            var access = _paths.ResolveFilePath(scriptPath);
            if (access.IsOutsideWorkspace)
            {
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{scriptPath}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                var dirDecision = await _approval.RequestOutsideWorkspaceAccessAsync("runscript", access.Path, cancellationToken).ConfigureAwait(false);
                if (!dirDecision.Approved)
                {
                    return $"[Access Denied] {dirDecision.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            var resolvedPath = access.Path;

            // (4) 文件存在性检查
            if (!File.Exists(resolvedPath))
            {
                return $"[File Not Found] {scriptPath}";
            }

            // (5) 读脚本前几行作为预览
            var preview = ReadPreview(resolvedPath);

            // (6) 弹审批 —— 始终要求用户确认(脚本是 LLM 生成的,每次执行都需要)
            if (_approval is null)
            {
                return $"[Blocked] runscript: {interpreter} \"{scriptPath}\" {FormatArgsForDisplay(sanitizedArgs)} — approval required but no callback registered";
            }
            var displayCommand = $"{interpreter} \"{resolvedPath}\" {FormatArgsForDisplay(sanitizedArgs)}";
            var displayStr = $"{displayCommand}\n--- preview (first {_previewLines} lines) ---\n{preview}";
            var approved = await _approval.RequestApprovalAsync("RunScript", displayStr, cancellationToken).ConfigureAwait(false);
            if (!approved)
            {
                return $"[Blocked] runscript: {displayCommand} — user denied approval";
            }

            // (7) 超时 clamp
            var timeout = Math.Clamp(timeoutMs ?? _defaultTimeoutMs, MinTimeoutMs, _maxTimeoutMs);

            // (8) 构造 ProcessSpec,直接执行 interpreter,不经过 shell
            //    argv 顺序:[scriptPath, ...args]
            //    ProcessSpec.Arguments 是 IReadOnlyList<string>,每个元素作为一个完整 argv,
            //    SystemProcessRunner 通过 ArgumentList.Add 添加,框架负责平台一致的 quoting
            var argList = new List<string>(sanitizedArgs.Count + 1) { resolvedPath };
            argList.AddRange(sanitizedArgs);
            // 工作目录走 resolver 而不是 TrimEnd(_paths.WorkspaceRoot):
            //   驱动盘根路径(如 D:\)TrimEnd('\\') 会得到 "D:",不是有效 cwd
            var workingDir = _paths.ResolveDirectoryPath(null).Path;
            var spec = new ProcessSpec(
                FileName: interpreter,
                Arguments: argList,
                WorkingDirectory: workingDir);

            ProcessResult result;
            try
            {
                result = await _runner.RunAsync(spec, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return $"[Cancelled] runscript: {displayCommand}";
            }
            catch (Exception ex)
            {
                return $"[Exec Error] runscript: {displayCommand}\n{ex.Message}\n(hint: is '{interpreter}' installed and on PATH?)";
            }

            // (9) 输出截断 + 格式化
            var (stdout, _) = TruncateOutput(result.Stdout, "stdout");
            var (stderr, _) = TruncateOutput(result.Stderr, "stderr");
            return FormatResult(interpreter, scriptPath, sanitizedArgs, workingDir, timeout, result, stdout, stderr);
        }

        // =====================================================================
        // 参数规范化:null / 全空字符串数组 → null,否则过滤掉 null/空白元素
        // 这样 [null, "--foo", "", "--bar"] 变成 ["--foo", "--bar"],统一后续处理路径
        // =====================================================================
        private static IReadOnlyList<string> NormalizeArgs(string[]? args)
        {
            if (args is null || args.Length == 0)
            {
                return Array.Empty<string>();
            }
            var filtered = args.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
            return filtered.Count == 0 ? Array.Empty<string>() : filtered;
        }

        // =====================================================================
        // 把 args 数组格式化成人类可看的命令行片段
        //   含空格/引号的元素自动加双引号转义,简单元素保持原样
        //   仅用于审批面板 + 结果展示 —— 不会回传给进程
        // =====================================================================
        private static string FormatArgsForDisplay(IReadOnlyList<string> args)
        {
            if (args.Count == 0)
            {
                return "";
            }
            var sb = new StringBuilder();
            for (var i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                var a = args[i];
                if (a.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0)
                {
                    sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
                }
                else
                {
                    sb.Append(a);
                }
            }
            return sb.ToString();
        }

        // =====================================================================
        // 脚本预览
        // =====================================================================
        private string ReadPreview(string filePath)
        {
            try
            {
                var lines = File.ReadLines(filePath).Take(_previewLines);
                return string.Join(Environment.NewLine, lines);
            }
            catch
            {
                return "(could not read script preview)";
            }
        }

        // =====================================================================
        // 输出截断(简化版,基准容量跟 BashTool 一致)
        // =====================================================================
        private static (string truncated, bool wasTruncated) TruncateOutput(string content, string label)
        {
            if (string.IsNullOrEmpty(content))
            {
                return (content, false);
            }

            var truncated = content;

            // 按字节截
            if (Encoding.UTF8.GetByteCount(content) > MaxOutputBytes)
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                truncated = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, MaxOutputBytes));
                // 避免截断在代理对中间
                while (truncated.Length > 0 && char.IsHighSurrogate(truncated[^1]))
                {
                    truncated = truncated[..^1];
                }
            }

            // 按行截
            var lines = truncated.Length > 0 ? truncated.Count(c => c == '\n') + 1 : 0;
            if (lines > MaxOutputLines)
            {
                var lineCount = 0;
                for (var i = 0; i < truncated.Length; i++)
                {
                    if (truncated[i] == '\n')
                    {
                        lineCount++;
                        if (lineCount == MaxOutputLines)
                        {
                            truncated = truncated[..i];
                            break;
                        }
                    }
                }
            }

            var wasTruncated = truncated.Length < content.Length;
            if (wasTruncated)
            {
                var finalBytes = Encoding.UTF8.GetByteCount(truncated);
                var finalLines = truncated.Length > 0 ? truncated.Count(c => c == '\n') + 1 : 0;
                var origLines = content.Length > 0 ? content.Count(c => c == '\n') + 1 : 0;
                truncated += $"\n[{label} truncated: showing {finalBytes} of {Encoding.UTF8.GetByteCount(content)} bytes, {finalLines}+ of {origLines} lines]";
            }
            return (truncated, wasTruncated);
        }

        // =====================================================================
        // 格式化输出
        // =====================================================================
        private static string FormatResult(
            string interpreter, string scriptPath, IReadOnlyList<string> args, string workingDir, int timeoutMs,
            ProcessResult result, string stdout, string stderr)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"exit_code: {result.ExitCode}");
            sb.AppendLine($"duration_ms: {result.DurationMs}");
            sb.AppendLine($"timed_out: {(result.TimedOut ? "true" : "false")}");
            sb.AppendLine($"interpreter: {interpreter}");
            sb.AppendLine($"script: {scriptPath}");
            sb.AppendLine($"args: {(args.Count == 0 ? "(none)" : FormatArgsForDisplay(args))}");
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
                sb.AppendLine("[Killed: script exceeded timeout; consider increasing timeout_ms or simplifying the script]");
            }
            return sb.ToString();
        }
    }
}