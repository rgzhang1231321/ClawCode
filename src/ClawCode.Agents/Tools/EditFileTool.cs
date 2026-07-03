using ClawCode.Core.Observability;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 文件编辑工具 —— 5 个文件工具里**最复杂**的一个。
    /// 行为:把文件中**恰好出现 1 次**的 oldContent 替换成 newContent。
    /// </summary>
    /// <remarks>
    /// 关键设计 —— **唯一匹配**(oldContent 在文件中必须恰好出现 1 次):
    ///   - 找不到(0 次)→ 抛 InvalidOperationException,LLM 看错误信息调整 oldContent
    ///   - 多匹配(≥2 次)→ 抛 InvalidOperationException,LLM 加更多上下文缩小范围
    /// 这样设计是为了**安全**:Edit 不能误伤,任何"模糊"都让 LLM 重来
    /// 
    /// 流程:
    ///   (1) WorkspacePathResolver 解析路径(归一化 + 越界判断)
    ///   (2) 越界处理:strictMode=true 抛;false 调 approval(operation="edit")
    ///   (3) 文件存在性检查
    ///   (4) 读全文(UTF-8)
    ///   (5) IndexOf 找 oldContent(Ordinal 严格匹配)
    ///   (6) 唯一性检查:从 indexOfMatch+oldContent.Length 再找一次
    ///   (7) 拼接新内容 + 写回(UTF-8 无 BOM)
    /// </remarks>
    public sealed class EditFileTool
    {
        // 跟 ReadFileTool/WriteFileTool 一样的模式:实例 + 构造注入
        //   approval 字段保持可空(跟兄弟工具一致),caller 不传也能跑
        private readonly WorkspacePathResolver _paths;
        private readonly IFrameworkApprovalCallback? _approval;

        public EditFileTool(string? workspaceRoot = null, IFrameworkApprovalCallback? approval = null, bool strictMode = false)
        {
            // 每个 EditFileTool 实例独立一个 WorkspacePathResolver
            // Phase 5 暂时每个工具都 self-contained(简单清晰)
            // Phase 6+ 5 个工具可共享一个 resolver
            _paths = new WorkspacePathResolver(workspaceRoot, strictMode);
            _approval = approval;
        }

        [Description("Edit a file by replacing an exact string match with new content. " +
            "The oldContent must appear exactly once in the file — " +
            "if it appears multiple times, include more surrounding context to make it unique.")]
        public async Task<string> EditFileAsync(
            [Description("Absolute or relative file path. Relative paths are resolved against the current working directory.")]
            string path,
            [Description("The exact text to find in the file. Must match exactly (case-sensitive) and appear exactly once. Include enough surrounding context to ensure uniqueness.")]
            string oldContent,
            [Description("The text to replace oldContent with.")]
            string newContent,
            CancellationToken cancellationToken = default)
        {
            // 参数兜底:缺参时返回可恢复错误,不要让 ArgumentException/NullReferenceException 冒到上层
            if (string.IsNullOrWhiteSpace(path))
            {
                return "[Error] EditFile requires a non-empty 'path' argument. " +
                       "If you don't know the file path, use Glob/Grep first to locate it, or ask the user.";
            }
            if (string.IsNullOrEmpty(oldContent))
            {
                return "[Error] EditFile requires a non-empty 'oldContent' argument. Read the file first and provide an exact unique match.";
            }
            if (newContent is null)
            {
                return "[Error] EditFile requires a non-null 'newContent' argument.";
            }

            // (1) 解析路径(归一化 + 越界判断)—— 跟 Read/Write 一模一样的入口
            var access = _paths.ResolveFilePath(path);
            // (2) 越界处理 —— 跟 Read/Write 一模一样的模式
            if (access.IsOutsideWorkspace)
            {
                // 2a) 没注册 approval callback → 无法问用户,直接拒绝
                if (_approval is null)
                {
                    return $"[Access Denied] Path '{path}' is outside workspace root '{_paths.WorkspaceRoot}' and no approval callback is registered.";
                }
                // 2b) 调 approval callback —— 注意 operation="edit"(不是 "read"/"write")
                // UI/审计/策略据此区分这次操作的类型(弹窗文案、日志分类、白名单都靠这个)
                var decision = await _approval.RequestOutsideWorkspaceAccessAsync("edit", access.Path, cancellationToken).ConfigureAwait(false);
                if (!decision.Approved)
                {
                    return $"[Access Denied] {decision.Reason ?? "user denied access to path outside workspace"}";
                }
            }
            var resolvedPath = access.Path;
            // (3) 文件存在性检查 —— Edit 不能凭空创建文件(创建是 Write 的活)
            // 不存在就抛 FileNotFoundException,LLM 看错误会改用 WriteFileTool
            if (!File.Exists(resolvedPath))
            {
                return $"[File Not Found] {path}";
            }
            // ===== 读 + IndexOf + 写 包进 try/catch =====s
            string updatedContent;
            // 写回:UTF-8 无 BOM(跟 WriteFileTool 一样的编码策略)
            //   File.WriteAllTextAsync:异步写,跟方法签名 async 对齐
            //   ConfigureAwait(false):库代码,不需要回原 SynchronizationContext
            var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            try
            {
                var originalContent = File.ReadAllText(resolvedPath, System.Text.Encoding.UTF8);
                // (5) 第一次找:Ordinal 严格匹配
                //   Ordinal vs CurrentCulture:"i" 在土耳其语里 CurrentCulture 匹配成 "İ"
                //   Edit 工具不能容忍这种"文化差异"——必须严格 byte-for-byte
                //   IndexOf 返回 -1 表示没找到
                var indexOfMatch = originalContent.IndexOf(oldContent, StringComparison.Ordinal);
                // (6a) 找不到 → 抛 InvalidOperationException(不是 Access Denied,是逻辑错误)
                // 错误信息明确告诉 LLM:可能是空格/缩进/换行/特殊字符对不上
                if (indexOfMatch == -1)
                {
                    return $"[Edit Error] {path}: oldContent not found in file. Check whitespace, indentation, line endings.";
                }
                // (6b) 多匹配 → 业务逻辑错,返回字符串
                //(6b) 唯一性检查 —— 这是 EditFileTool 的** 核心安全机制**
                // 从 indexOfMatch + oldContent.Length 往后找第二个匹配
                //   如果还能找到 → 至少有两个匹配 → "模糊" → 抛错让 LLM 加上下文
                // 不允许"模糊替换"是 Edit 跟 Write/Read 的本质区别:
                //   Write 是"我说啥就写啥",Read 是"我说啥就读啥",Edit 是"我说改 X 但 X 有好几个"
                if (originalContent.IndexOf(oldContent, indexOfMatch + oldContent.Length, StringComparison.Ordinal) != -1)
                {
                    return $"[Edit Error] {path}: oldContent appears multiple times. Include more surrounding context to make it unique.";
                }
                //
                // (7) 拼接新内容 —— 三段拼起来
                //   before: original[0..indexOfMatch]              → 原文件从开头到匹配点之前
                //   middle: newContent                              → 替换进去的新内容
                //   after:  original[indexOfMatch + oldContent.Length..] → 原文件从匹配点之后到末尾
                // 用 Substring 不用 string.Concat/Span:对学习者更直观,跟 ClawAgent 写法一致
                updatedContent = originalContent.Substring(0, indexOfMatch)
                    + newContent
                    + originalContent.Substring(indexOfMatch + oldContent.Length);
                // 写回
                await File.WriteAllTextAsync(resolvedPath, updatedContent, utf8NoBom, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                return $"[Edit Error] {path}: {ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"[Edit Error] {path}: {ex.Message}";
            }
            catch (Exception ex)
            {
                return $"[Edit Error] {path}: {ex.Message}";
            }
            // 返回结果:让 LLM 知道成功 + 改了多大一块(字符数 LLM 能直接判断"改对了没")
            return $"Successfully replaced {oldContent.Length} characters with {newContent.Length} characters in file: {path}.";
        }
    }
}
