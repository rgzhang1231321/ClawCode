using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 工作区路径解析器 —— 把传入的相对/绝对路径归一化为绝对路径,并判断是否在 workspace 内。
    /// 5 个文件工具(Read/Write/Edit/Glob/Grep)共用,每个工具在构造函数注入同一个实例。
    /// </summary>
    /// <remarks>
    /// 严格模式(<c>strictMode=true</c>)两种触发:
    ///   (1) 越界(location-based)—— 路径解析后落在 workspace 外,直接抛 <see cref="UnauthorizedAccessException"/>
    ///   (2) 敏感路径(content-based,见 <see cref="ClawCode.Core.Security.SensitivePathMatcher"/>)
    ///       —— 路径形态命中 SSH key / .env / id_rsa 等模式,无论是否越界,直接抛
    /// 用于对安全敏感的部署(Gateway 默认配置)。
    /// 非严格模式(默认):越界用 <see cref="PathAccessResult.IsOutsideWorkspace"/>=true 返回,
    /// 敏感路径命中走 <see cref="IFrameworkApprovalCallback.RequestOutsideWorkspaceAccessAsync"/>,
    /// 由调用方决定后续动作。
    /// </remarks>
    internal sealed class WorkspacePathResolver
    {
        // WorkspaceRoot 暴露成 public —— 各工具在错误信息里读 _paths.WorkspaceRoot 显示给 LLM/用户
        public string WorkspaceRoot => _workspaceRoot;
        // StrictMode 暴露成 public —— 各工具在敏感路径/content-based 检查时复用同一份配置
        //   避免每个工具都把 strictMode 字段单独存一份
        public bool StrictMode => _strictMode;

        private readonly string _workspaceRoot;
        private readonly bool _strictMode;

        // 平台感知的路径大小写比较:
        //   Windows 文件系统不区分大小写 (C:\Users\foo == c:\users\foo) → OrdinalIgnoreCase
        //   macOS HFS+ 默认不区分大小写 → OrdinalIgnoreCase
        //   Linux 文件系统区分大小写 (/FOO ≠ /foo) → Ordinal
        //   OperatingSystem.IsXxx() .NET 5+ 内置,比 RuntimeInformation 简洁
        //   缓存为 static readonly 字段:启动时算一次,后续每次比较 O(1) 字段读
        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;



        public WorkspacePathResolver(string? workspaceRoot = null, bool strictMode = false)
        {
            //workspaceRoot 为空时退到Environment.CurrentDirectory
            // TUI 启动时 CWD 一般是项目根,Gateway 可能用配置里的路径
            var root = string.IsNullOrWhiteSpace(workspaceRoot) ? Environment.CurrentDirectory : workspaceRoot;

            // 规范化:相对 → 绝对 + 末尾补 separator
            // GetFullPath 同时处理 "..",".","/" 这些相对路径片段
            _workspaceRoot = EnsureTrailingSeparator(Path.GetFullPath(root));
            _strictMode = strictMode;
        }
        public PathAccessResult ResolveFilePath(string path)
        {
            // 文件路径必须非空(空字符串无意义)
            // ThrowIfNullOrWhiteSpace 同时拒绝 null 和 "" 和 "   "
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var resolvedPath = Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(path, _workspaceRoot);
            return ToResult(resolvedPath, path);
        }
        public PathAccessResult ResolveDirectoryPath(string? path)
        {
            // 目录路径允许空:空 = workspaceRoot 本身(用来 glob 全工作区)
            var resolvedPath = string.IsNullOrWhiteSpace(path)
                ? _workspaceRoot
                : Path.IsPathRooted(path)
                    ? Path.GetFullPath(path)
                    : Path.GetFullPath(path, _workspaceRoot);

            return ToResult(resolvedPath, path ?? ".");
        }
        // 越界判断 + 严格模式抛异常 + 返回结果
        // 私有方法 —— 业务核心,文件/目录路径解析都走它
        private PathAccessResult ToResult(string resolvedPath, string originalPath)
        {
            // 规范化:
            //   目录(存在) → 末尾补 separator,跟 _workspaceRoot 形式一致
            //   文件(不存在或不是目录) → GetFullPath 一次(处理 "..")
            var normalized = Directory.Exists(resolvedPath)
                ? EnsureTrailingSeparator(resolvedPath)
                : Path.GetFullPath(resolvedPath);



            var isOutside = !normalized.StartsWith(_workspaceRoot, PathComparison);


            if (isOutside && _strictMode)
            {
                // 严格模式:越界直接抛,不让调用方"问用户"(用户没机会回答)
                // 用于 Gateway 这种"agent 跑在用户看不见的地方"场景
                throw new UnauthorizedAccessException(
                    $"Path '{originalPath}' resolves outside the workspace root '{_workspaceRoot}'.");
            }

            // 非严格模式:返回结果,IsOutsideWorkspace=true 让调用方决定下一步
            // 通常 ReadFileTool 会调 _approval.RequestOutsideWorkspaceAccessAsync(...)
            return new PathAccessResult(resolvedPath, isOutside);
        }

        // 辅助:确保路径末尾有 DirectorySeparatorChar
        // 静态 —— 不依赖实例字段
        private static string EnsureTrailingSeparator(string path)
        {
            var fullPath = Path.GetFullPath(path);
            return fullPath.EndsWith(Path.DirectorySeparatorChar)
                ? fullPath
                : fullPath + Path.DirectorySeparatorChar;
        }
    }
}
