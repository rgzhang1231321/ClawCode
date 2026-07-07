using ClawCode.Core.Observability;
using ClawCode.Core.Security;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 文件读取工具 —— Phase 5 第一个真正干活的文件工具。
    /// 第一次示范"实例方法 + 构造注入 workspaceRoot / approval / strictMode"完整模式,
    /// 后面 Write/Edit/Glob/Grep 都按这个模板写。
    /// </summary>
    /// <remarks>
    /// 行为流程:
    /// (1) WorkspacePathResolver 解析路径(归一化 + 越界判断)
    /// (2) 越界处理:Y4 起直接放行读(读不修改文件系统);strictMode 仍可被 SensitivePathMatcher 利用
    /// (3) 二进制嗅探(前 4KB 检查 null byte 或 UTF-8 解码失败)→ [Binary File] 字符串
    /// (4) 读文件(File.ReadLines 物化)
    /// (5) 分页(offset/limit 范围裁剪,默认 limit=2000;大文件加 footer)
    /// (6) 格式化为 L1: content(LLM 解析友好,行号 = 文件实际行号)
    /// </remarks>
    public sealed class ReadFileTool
    {
        // 默认 limit 跟 Claude Code 对齐(LLM 不传 limit 时用)
        //   2000 行够 LLM 看一段函数 + 上下文,小文件不受影响(直接全读)
        //   大文件(>1MB)默认就截到 2000 行,加 footer 让 LLM 知道还有更多
        private const int DefaultLineLimit = 2000;
        private const long LargeFileThreshold = 1_000_000;  // 1 MB

        // 严格 UTF-8 decoder —— 含非法 byte 序列时抛 DecoderFallbackException
        //   throwOnInvalidBytes=true 是关键(默认 UTF8Encoding 用 fallback replacement 不抛)
        //   用于 SniffBinary 判断"这文件是不是 UTF-8 文本"
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);

        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        // 敏感路径探测:SSH key / .env / id_rsa 等,无论是否越界都拦(stricter than Y4 read-passes-outside)
        //   strictMode=true → 命中直接抛;false → 走 approval(RequestOutsideWorkspaceAccessAsync)
        //   null → 不做检查(默认行为,留给 caller 决定)
        private readonly SensitivePathMatcher? _sensitive;
        // 编译产物过滤:挡 bin/ obj/ node_modules/ __pycache__/ target/ 等
        //   跟 GlobTool / GrepTool 同款 —— 避免 LLM 读编译产物浪费 context
        //   workspaceRoot 为空时退到 Environment.CurrentDirectory(IgnoreFilter.WithDefaults 自己处理)
        private readonly IgnoreFilter _ignoreFilter;

        public ReadFileTool(string? workspaceRoot = null, IFrameworkApprovalCallback? approval = null, bool strictMode = false, SensitivePathMatcher? sensitivePaths = null)
        {
            // 每个 ReadFileTool 实例独立一个 WorkspacePathResolver
            // Phase 5 先这样;Phase 6+ 5 个工具可共享一个 resolver(共享 mtime 缓存等状态)
            // 但现在每个工具都 self-contained,简单清晰
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
            _sensitive = sensitivePaths;
            _ignoreFilter = IgnoreFilter.WithDefaults(workspaceRoot ?? Environment.CurrentDirectory);
        }
        [Description("Read the content of a file, with optional line-based pagination. " +
           "Use offset and limit to read a specific range of lines (1-based line numbers). " +
           "Returns the filename, total line count, and the requested lines prefixed with their line numbers. " +
           "Binary files (containing null bytes or invalid UTF-8) return [Binary File] instead of garbled content. " +
           "When limit is omitted, defaults to 2000 lines; large files (>1MB) get a footer noting the truncation.")]
        public async Task<string> ReadFileAsync(
            [Description("Absolute or relative file path. Relative paths are resolved against the current working directory.")]
            string path,
            [Description("Optional 1-based line number to start reading from. Defaults to the beginning of the file. Minimum 1.")]
            int? offset = null,
            [Description("Optional maximum number of lines to read. When omitted, defaults to 2000 lines (large files get a truncation footer). Minimum 1.")]
            int? limit = null,
            CancellationToken cancellationToken = default)
        {
            // 参数兜底:path 缺失 → 明确报错,避免空调用被上游当成无效请求导致 400
            if (string.IsNullOrWhiteSpace(path))
            {
                return "[Error] ReadFile requires a non-empty 'path' argument. " +
                       "If you don't know the file path, use Glob/Grep first to locate it, or ask the user.";
            }

            // 1. 解析路径
            var access = _paths.ResolveFilePath(path);
            // 2. 越界读 —— 直接放行,不审批(Phase Y4:用户明确"越界读不用审批")
            //   读不修改文件系统,安全风险低;审批反而打断 LLM 探索外部参考文件的流程
            //   写/执行仍然走审批(WriteFileTool/EditFileTool/BashTool 各自处理)
            var resolvedPath = access.Path;
            // 2.5. 敏感路径探测 —— 命中 SSH key / .env / id_rsa 等仍走审批(content-based 安全)
            //   严格模式:直接抛(跟原 Y4 越界严格模式一致);非严格:走 approval(go through grant cache,只问一次)
            if (_sensitive?.IsSensitive(resolvedPath) == true)
            {
                if (_paths.StrictMode)
                {
                    throw new UnauthorizedAccessException(
                        $"Refusing to access sensitive path '{path}' in strict mode.");
                }
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' matches a sensitive-path pattern and no approval callback is registered.";
                }
                var sensDecision = await _approval.RequestOutsideWorkspaceAccessAsync("read-sensitive", resolvedPath, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!sensDecision.Approved)
                {
                    return $"[Access Denied] {sensDecision.Reason ?? $"sensitive path '{path}' denied"}";
                }
            }
            // 提前失败(FileNotFoundException),不留给后续
            // LLM 看到 "File not found: xxx" 会自己换路径
            if (!File.Exists(resolvedPath))
            {
                return $"[File Not Found] {path}";
            }

            // 2.7. 编译产物过滤 —— 跟 GlobTool / GrepTool 同款
            //   bin/ obj/ node_modules/ __pycache__/ target/ 等一律不读
            //   路径必须用相对 workspace 根的形式(跟 IgnoreFilter.ShouldIgnore 约定一致)
            //   越界读不走这步(用户已通过越界审批/严格模式,有自己的理由;不能用 ignore 再挡一次)
            if (!access.IsOutsideWorkspace)
            {
                var relPath = Path.GetRelativePath(_paths.WorkspaceRoot, resolvedPath).Replace('\\', '/');
                if (_ignoreFilter.ShouldIgnore(relPath))
                {
                    return $"[Ignored] {path}: matched ignore filter (compiled artifact or VCS metadata). " +
                           $"If you really need to read this, ask the user to add a .clawcodeignore override.";
                }
            }

            // 3. 二进制嗅探 —— LLM 误读 .dll/.png 会拿到乱码,浪费 context
            //   只读前 4KB,检查 null byte 或严格 UTF-8 解码失败
            //   命中 → 返 [Binary File] 让 LLM 知道换工具(grep 不读 binary 也不会乱码)
            var sniff = SniffBinary(resolvedPath);
            if (sniff is { } bin && bin.isBinary)
            {
                return $"[Binary File] {path} ({bin.size:N0} bytes). " +
                       "Use grep or a dedicated binary tool to inspect.";
            }

            // 4. 分页参数(默认 limit=2000,大文件 LLM 不传 limit 也只读 2000 行 + footer)
            var startIndex = (offset ?? 1) - 1;              // 0-based 起始行
            if (startIndex < 0) startIndex = 0;              // 防 offset=0 或负数
            var readCount = limit ?? DefaultLineLimit;       // 默认 2000(原 int.MaxValue 改掉)
            var fi = new FileInfo(resolvedPath);
            var isLargeFile = fi.Length > LargeFileThreshold;

            // 单遍流式:边读边计数,只 buffer [startIndex, startIndex+readCount) 区间的行
            //   File.ReadLines 是惰性 IEnumerable,foreach 逐行拉,不全量进内存
            //   collected 只存我们要的那几行 → 10GB 文件 limit=10 也只占 10 行内存
            //
            //   重试包装:Windows 上文件经常被 VS / AV / OneDrive 临时锁住,
            //   首次读抛 IOException 是瞬时的,等 200ms 再试大概率好。3 次仍失败才当真错
            var collected = new List<string>();
            var totalLines = 0;
            try
            {
                await RetryHelper.ExecuteWithRetryAsync<bool>(_ =>
                {
                    collected.Clear();
                    totalLines = 0;
                    foreach (var line in File.ReadLines(resolvedPath))
                    {
                        // 落在 [startIndex, startIndex+readCount) 区间 → 收进来
                        if (totalLines >= startIndex && collected.Count < readCount)
                        {
                            collected.Add(line);
                        }
                        totalLines++;
                        // 已经收够 readCount 行,但还要继续数完 totalLines
                        // 若不需要准确 totalLines 可以在这里 break —— 但 LLM 要总行数判断能否翻页,所以数完
                    }
                    return Task.FromResult(true);
                }, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                return $"[Read Error] {path}: {ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"[Read Error] {path}: {ex.Message}";
            }
            // offset 超过总行数 → 提示(collected 为空)
            if(startIndex>=totalLines)
            {
                return $"Offset {offset} exceeds total lines ({totalLines}). No lines to read.";
            }
            // 格式化:行号从 startIndex+1 开始(1-based 真实行号)

            var formattedLines = new string[collected.Count];
            for (var i = 0; i < collected.Count; i++)
            {
                formattedLines[i] = $"L{startIndex + 1 + i}: {collected[i]}";
            }
            var content = string.Join(Environment.NewLine, formattedLines);
            // 大文件 + LLM 没传 limit → 加 footer 让 LLM 知道还有更多
            //   LLM 显式传了 limit(无论大小)不加 footer —— 是它自己选的范围
            if (limit == null && isLargeFile && collected.Count >= DefaultLineLimit)
            {
                return $"File: {path} (lines: {totalLines}){Environment.NewLine}{content}" +
                       $"{Environment.NewLine}{Environment.NewLine}" +
                       $"[Truncated] file is {fi.Length:N0} bytes; default limit {DefaultLineLimit} lines applied. " +
                       $"Pass limit=NNNN to read more, or use offset=NNNNN to skip ahead.";
            }
            return $"File: {path} (lines: {totalLines}){Environment.NewLine}{content}";
        }

        // =====================================================================
        // 二进制嗅探
        //   读前 4KB,查 null byte 或严格 UTF-8 解码失败
        //   null byte 是最可靠的二进制信号(几乎所有 binary 格式都含 0x00)
        //   UTF-8 严格模式 catch 0xC3 0x28 这种"看起来像 UTF-8 但其实是 binary"的情况
        //   返回 null 表示文件不存在(让调用方按 File Not Found 处理)
        // =====================================================================
        private static (bool isBinary, long size)? SniffBinary(string path)
        {
            FileInfo info;
            try { info = new FileInfo(path); }
            catch { return null; }
            if (!info.Exists) return null;

            var bytes = new byte[Math.Min(4096, info.Length)];
            int read;
            try
            {
                using var fs = File.OpenRead(path);
                read = fs.Read(bytes, 0, bytes.Length);
            }
            catch
            {
                // 读失败让后续 ReadLines 抛具体错误,这里不当 binary
                return (false, info.Length);
            }

            // null byte → 几乎肯定是二进制(UTF-8 文本不会含 0x00,ASCII 也不含)
            for (var i = 0; i < read; i++)
            {
                if (bytes[i] == 0) return (true, info.Length);
            }

            // 严格 UTF-8 解码:失败 → 不是合法 UTF-8 → 当二进制
            //   注意:UTF-8 BOM 也走 strict decoder,合法不抛
            //   用 Decoder.GetCharCount(flush: false) 而非 Encoding.GetCharCount:
            //   前者把末尾不完整多字节序列(如 4KB 边界切断中文 `E6 96 87` 中的前两字节)当成"等更多字节"而非错误
            //   后者会抛 DecoderFallbackException → 把合法 UTF-8 中文文件误判成 binary
            try
            {
                var decoder = StrictUtf8.GetDecoder();
                _ = decoder.GetCharCount(bytes, 0, read, flush: false);
            }
            catch (DecoderFallbackException)
            {
                return (true, info.Length);
            }
            return (false, info.Length);
        }
    }
}
