using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 文件读取工具 —— Phase 5 第一个真正干活的文件工具。
    /// 第一次示范"实例方法 + 构造注入 workspaceRoot / approval / strictMode"完整模式,
    /// 后面 Write/Edit/Glob/Grep 都按这个模板写。
    /// Y
    /// </summary>
    /// <remarks>
    /// 行为流程:
    /// (1) WorkspacePathResolver 解析路径(归一化 + 越界判断)
    /// (2) 越界处理:strictMode=true 抛 UnauthorizedAccessException;false 调 approval 问用户
    /// (3) 读文件(File.ReadLines 物化)
    /// (4) 分页(offset/limit 范围裁剪,只返回请求的行)
    /// (5) 格式化为 L1: content(LLM 解析友好,行号 = 文件实际行号)
    /// </remarks>
    public sealed class ReadFileTool
    {
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;
        public ReadFileTool(string? workspaceRoot = null, IFrameworkApprovalCallback? approval = null, bool strictMode = false)
        {
            // 每个 ReadFileTool 实例独立一个 WorkspacePathResolver
            // Phase 5 先这样;Phase 6+ 5 个工具可共享一个 resolver(共享 mtime 缓存等状态)
            // 但现在每个工具都 self-contained,简单清晰
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
        }
        [Description("Read the content of a file, with optional line-based pagination. " +
           "Use offset and limit to read a specific range of lines (1-based line numbers). " +
           "Returns the filename, total line count, and the requested lines prefixed with their line numbers.")]
        public async Task<string> ReadFileAsync(
            [Description("Absolute or relative file path. Relative paths are resolved against the current working directory.")]
            string path,
            [Description("Optional 1-based line number to start reading from. Defaults to the beginning of the file. Minimum 1.")]
            int? offset = null,
            [Description("Optional maximum number of lines to read. When omitted, all lines from the offset (or from the start) are read. Minimum 1.")]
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
            // 2. 越界处理
            if (access.IsOutsideWorkspace)
            {
                // 2a) 没注册 approval callback → 无法问用户,直接拒绝
                // 这种场景:agent 跑在 Gateway(没有 UI),用户没法回答 → 拒绝是安全默认
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                // 2b) 调 approval callback("read" = 这次操作的类型,UI 据此弹窗)
                // ConfigureAwait(false):库代码,不需要回原 SynchronizationContext
                var decision = await _approval.RequestOutsideWorkspaceAccessAsync("read", access.Path, cancellationToken).ConfigureAwait(false);
                // 2c) 用户拒绝 → 返回给 LLM 一段解释,LLM 可以调整策略(换路径、缩小范围)
                if (!decision.Approved)
                {
                    return $"[Access Denied] {decision.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            var resolvedPath = access.Path;
            // 提前失败(FileNotFoundException),不留给后续
            // LLM 看到 "File not found: xxx" 会自己换路径
            if (!File.Exists(resolvedPath))
            {
                return $"[File Not Found] {path}";
            }
            // 分页参数先算(不依赖 totalLines)
            var startIndex = (offset ?? 1) - 1;              // 0-based 起始行
            if (startIndex < 0) startIndex = 0;              // 防 offset=0 或负数
            var readCount = limit ?? int.MaxValue;           // 没给 limit → 读到末尾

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
            return $"File: {path} (lines: {totalLines}){Environment.NewLine}{content}";
        }
    }
}
