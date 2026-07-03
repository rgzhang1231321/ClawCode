using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.ComponentModel;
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
        // 50KB:一次 LLM 上下文能吃下的大致上限(dotnet build 错误可能 100KB,截一半 LLM 也能修)
        // 2000 行:大项目 build 输出常见 5000+ 行,截到 2000 让 LLM 还能 grep 关键错误
        private const int MaxOutputBytes = 50_000;
        private const int MaxOutputLines = 2_000;

        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        private readonly ICommandPermissionPolicy _permissions;
        private readonly IProcessRunner _runner;

        public BashTool(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            IProcessRunner? runner = null)
        {
            // 跟其他工具的"实例 + 构造注入"模板一致
            // permission/runner 给 null 时用安全默认(AllowAllPolicy = 全 Ask;SystemProcessRunner = 真跑)
            //   Phase 6 起步用默认,Phase 9 引入 appsettings.json 后从配置读
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            _permissions = permissions ?? new AllowAllPolicy();
            _runner = runner ?? new SystemProcessRunner();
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
            // (1) 权限策略 —— 第一道关
            //    Deny 立即返回,根本不问用户(用户配 deny 就是 "永不跑,无论谁问")
            var decision = _permissions.Evaluate("Bash", command);
            if (decision.Verdict == CommandVerdict.Deny)
            {
                return FormatBlocked(command, decision.Reason);
            }
            // 拦截 `~` 路径 —— 在 Windows 上 bash 通常是 WSL/git-bash,
            //   `~` 在 WSL bash 里解析为 /home/<user>(Linux 家目录),跟 workspace 的 Windows 路径不互通,
            //   LLM 写文件会落进 WSL 文件系统,后续工具调不到
            // 反斜杠转义的 \~ 视为合法(shell 取消 ~ 的特殊含义)
            if (ContainsUnescapedTilde(command))
            {
                return $"[Blocked] bash: command contains '~' which on Windows resolves to WSL home ({System.Environment.GetEnvironmentVariable("HOME") ?? "/home/<user>"}), " +
                       "not the workspace. Use a workspace-relative path (e.g. ./scripts/x.py) or a Windows absolute path (e.g. C:\\Users\\<user>\\...).";
            }
            // (2) Ask → 必须问用户
            //    approval 没注册 → 拒绝(安全默认:宁愿不跑也别裸奔)
            //    跟 ClawAgent 一致:"anyone who wants 'always ask or die' must register an always-deny callback"
            if (decision.Verdict == CommandVerdict.Ask)
            {
                if (_approval is null)
                {
                    return FormatBlocked(command, "approval required but no callback registered");
                }
                // 把要跑的命令序列化给 approval(UI 弹窗显示给用户看,带 cwd 和 timeout)
                var argsJson = JsonSerializer.Serialize(new { command, cwd, timeoutMs });
                var approved = await _approval.RequestApprovalAsync("bash", argsJson, cancellationToken).ConfigureAwait(false);
                if (!approved)
                {
                    return FormatBlocked(command, "user denied approval");
                }
            }
            // (3) Allow:直通,不问

            // (4) 工作目录检查 —— 跟文件工具一模一样的模式
            //    用 "exec" 作为 operation(不是 "read"/"write"):UI/审计据此分类
            var access = _paths.ResolveDirectoryPath(cwd);
            if (access.IsOutsideWorkspace)
            {
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{cwd ?? "(workspace root)"}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                var dirDecision = await _approval.RequestOutsideWorkspaceAccessAsync("exec", access.Path, cancellationToken).ConfigureAwait(false);
                if (!dirDecision.Approved)
                {
                    return $"[Access Denied] {dirDecision.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            var workingDir = access.Path;

            // (5) Clamp timeout —— 防止 LLM 给 0(瞬间超时)或 int.MaxValue(永不超时)
            var timeout = Math.Clamp(timeoutMs ?? DefaultTimeoutMs, MinTimeoutMs, MaxTimeoutMs);

            // (6) 构造 ProcessSpec + Run
            //    bash -c "command":整条命令作为 bash 脚本执行(支持管道 / 重定向 / 通配)
            //    不用 RawArgs:那条路径要手写 shell quoting,容易注入
            var spec = new ProcessSpec(
                FileName: "bash",
                Arguments: new[] { "-c", command },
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
                return $"[Cancelled] bash: {command}";
            }
            catch (Exception ex)
            {
                // 启动失败(命令不存在 / 路径错 / 没权限)或其他未知异常
                // 包成 [Exec Error] 字符串,LLM 看到会调:换命令 / 检查环境 / 提示用户装 bash
                return $"[Exec Error] bash: {command}\n{ex.Message}\n(hint: is bash installed and on PATH? on Windows: install git-bash or WSL)";
            }

            // (7) 输出截断 + 格式化
            var (stdout, _) = TruncateStream(result.Stdout, "stdout");
            var (stderr, _) = TruncateStream(result.Stderr, "stderr");
            return FormatResult(command, workingDir, timeout, result, stdout, stderr);
        }

        // =====================================================================
        // 输出截断:byte-then-line 双维度
        //   1) 按字节截(UTF-8):硬上限,先保证不超过 maxBytes(防 context 撑爆)
        //   2) 按行数截:软上限,在字节截后的内容上再按行数截(防 build log 几千行)
        //   3) 任一维度被截 → 末尾加 footer,LLM 知道丢了数据
        // =====================================================================
        // 为什么先字节后行:
        //   字节是"硬上限"(防 context 撑爆)
        //   行数是"软上限"(让 LLM 看到关键错误)
        // 一个 10000 行的 build log 可能只有 200KB,字节不超但行数爆 → 截到 2000 行
        // 反过来 50MB 的 cat 单行文件,行数 1 但字节爆 → 截字节
        // BMP 字符的 UTF-8 字节数查表:char 0-65535 → 1/2/3 字节
        //   surrogate pair(0xD800-0xDFFF)单独处理成 4 字节(两个 surrogate 合一个 astral char)
        //   替代每字符 Encoding.UTF8.GetByteCount(ch.ToString()) 的 50K 次 string 分配
        //   静态 ctor 一次性算 64K 项,后续 O(1) 查表无分配
        private static readonly int[] Utf8ByteCount = BuildUtf8ByteCount();
        private static int[] BuildUtf8ByteCount()
        {
            var table = new int[65536];
            for (var i = 0; i < 65536; i++)
            {
                // 0-0x7F:1 字节 ASCII
                // 0x80-0x7FF:2 字节
                // 0x800-0xFFFF:3 字节(surrogate 也按 3 算,真 astral char 走下面的 pair 分支)
                table[i] = i < 0x80 ? 1 : i < 0x800 ? 2 : 3;
            }
            return table;
        }

        private static (string truncated, bool wasTruncated) TruncateStream(string content, string label)
        {
            if (string.IsNullOrEmpty(content))
            {
                return (content, false);
            }
            // 原始字节数 + 原始行数一次遍历算完,避免 Split + GetByteCount 两次 O(n) 分配
            //   顺便:行数 = 1 + 出现的 \n 个数(空串也是 1 行),不用 Split 分配 string[]
            var originalBytes = 0;
            var originalLines = 1;
            foreach (var ch in content)
            {
                originalBytes += Utf8ByteCount[ch];
                if (ch == '\n') originalLines++;
            }

            // (a) 字节截断 —— 累加到 maxBytes 停,记录截断位置的 char index
            //    截字节时不能切断 surrogate pair:遇 high surrogate 且下一字符会超 maxBytes → 提前停
            var truncated = content;
            if (originalBytes > MaxOutputBytes)
            {
                var currentBytes = 0;
                var cutCharIndex = content.Length;
                for (var i = 0; i < content.Length; i++)
                {
                    var ch = content[i];
                    var chBytes = Utf8ByteCount[ch];
                    // high surrogate (0xD800-0xDBFF) 配对 low surrogate (0xDC00-0xDFFF) 共 4 字节
                    //   查表算 3+3=6 是错的,真值是 4 → 单独算
                    if (char.IsHighSurrogate(ch) && i + 1 < content.Length && char.IsLowSurrogate(content[i + 1]))
                    {
                        chBytes = 4;
                        // 下一字符跟着跳过(low surrogate 算进 pair)
                    }
                    if (currentBytes + chBytes > MaxOutputBytes)
                    {
                        cutCharIndex = i;
                        break;
                    }
                    currentBytes += chBytes;
                    if (chBytes == 4) i++;  // 跳过 low surrogate
                }
                truncated = content[..cutCharIndex];
            }

            // (b) 行数截断 —— 找到第 MaxOutputLines 个 \n 的位置,Substring 一次
            //    不用 Split 分配 string[] + Join:直接定位行边界 Substring
            if (originalLines > MaxOutputLines)
            {
                var linesSeen = 1;  // 已遇到的 \n 数 + 1 = 当前行号
                for (var i = 0; i < truncated.Length; i++)
                {
                    if (truncated[i] == '\n')
                    {
                        linesSeen++;
                        if (linesSeen == MaxOutputLines + 1)
                        {
                            // 第 MaxOutputLines 行的末尾(\n 位置)就是要截断的点
                            //   保留 [0, i) 不含第 MaxOutputLines+1 行的内容
                            truncated = truncated[..i];
                            break;
                        }
                    }
                }
            }

            // (c) 算最终是否被截 —— 直接用长度比较,不重新算字节数/行数
            var wasTruncated = truncated.Length < content.Length;
            if (wasTruncated)
            {
                // 重新算 finalBytes/finalLines 只在要打印 footer 时做(已经截断的串通常较短)
                var finalBytes = 0;
                var finalLines = 1;
                foreach (var ch in truncated)
                {
                    finalBytes += Utf8ByteCount[ch];
                    if (ch == '\n') finalLines++;
                }
                truncated += $"\n[{label} truncated: showing {finalBytes} of {originalBytes} bytes, {finalLines}+ of {originalLines} lines]";
            }
            return (truncated, wasTruncated);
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
