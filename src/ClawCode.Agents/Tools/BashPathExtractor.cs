using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 从 Bash / PowerShell 命令字符串里提取"看起来像路径"的 token。
    /// 给 ConfigurablePermissionPolicy 的 workspace 约束用。
    /// </summary>
    /// <remarks>
    /// 设计原则 —— "宁可误拦,不可漏放"(false positive > false negative):
    ///   - 用 regex 找所有 absolute-path-shape 子串(不解析 shell 语义)
    ///   - 不区分引号、变量、转义 —— 任何看起来像 /xxx 或 C:\xxx 的子串都当路径
    ///   - URL(http:// https://)显式排除
    ///   - 例:echo "see /etc/x" 也会被当含外部路径(用户配 Bash(*) 时这是"已知"行为)
    ///   - 例:cp src/foo /tmp/bar → /tmp/bar 命中
    ///
    /// 不做的事:
    ///   - 不解析 shell quote/escape/glob(精确语义留给真正解释命令的代码)
    ///   - 不区分 cd / pushd / set 等内建命令(本类只管"路径在哪")
    ///   - 不展开 ~/ / $env: / $(...)等动态路径(给 WorkspacePathResolver 处理)
    /// </remarks>
    internal static class BashPathExtractor
    {
        // 匹配两种绝对路径:
        //   1) /xxx/yyy[/zzz...]  Unix 绝对路径
        //   2) [A-Za-z]:[\/]xxx... Windows 盘符绝对路径
        // 路径段字符集:字母数字 + . _ - $ @ ~ (覆盖常见文件名 + 变量前缀 + 用户目录)
        //   不含 / \ (这两是路径分隔符,在外层 [\w.\-$@~]+ 中通过分组表达)
        //
        // (?<![\w/.]) 负向后瞻:避免误识 ./xxx / ../xxx 为绝对路径
        //   ./build/x 中 . 是 . 字符,后面的 /build/x 应该被忽略(整个 ./build/x 是相对路径)
        //   cat /etc/x 中 /etc/x 应该被识别
        //   path/to/file 中 /to/file 不会匹配(前面是 h 字母,[\w] 包含)
        //   file:C:\x 这种 URI scheme 不常见,故意不排除(简化逻辑)
        //
        // 不要求 anchor:命令里多处出现路径都能被 find,echo /etc/x && cat /etc/y 都能命中
        private static readonly Regex AbsolutePathRegex = new(
            @"(?<![\w/.])((?:/[A-Za-z0-9_.\-$@~]+)+(?:/[A-Za-z0-9_.\-$@~]*)*/?|[A-Za-z]:[\\/](?:[A-Za-z0-9_.\-$@~]+[\\\/])*[A-Za-z0-9_.\-$@~]*[\\\/]?)",
            RegexOptions.Compiled);

        // 命令可能含 URL —— 显式排除 http:// / https://
        //   echo "see http://example.com" 里的 URL 不该被当路径
        //   用 prefix 兜底,比 regex 排除更稳
        public static IEnumerable<string> ExtractAbsolutePaths(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) yield break;
            foreach (Match m in AbsolutePathRegex.Matches(command))
            {
                var path = m.Value;
                if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
                if (path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) continue;
                yield return path;
            }
        }

        // =====================================================================
        // Grant 骨架指纹 —— 把命令里的所有绝对路径替换为 <PATH>,用作审批 grant key
        //   例:`rm /etc/x` → `rm <PATH>`
        //   例:`cat /etc/passwd` → `cat <PATH>`
        //   批一次后,`rm /etc/y` / `cat /etc/hosts` 等同骨架命令也命中 grant,免问
        //   不含路径的命令(如 `ls`、`pwd`)原样返回
        //
        // 顺序敏感:长路径先替,避免 `/foo` 替了之后 `/foo/bar` 找不到
        //   OrderByDescending(p => p.Length) 一次排序,然后 foreach Replace
        // =====================================================================
        public static string BuildGrantKey(string command)
        {
            if (string.IsNullOrEmpty(command)) return command;
            var paths = ExtractAbsolutePaths(command).Distinct().ToList();
            if (paths.Count == 0) return command;
            // 长路径先替 —— 防止短路径 replace 之后长路径被切断
            //   例:命令 = `cp /etc/foo /etc/foo/bar`
            //   先替 /etc/foo/bar(长度 12),再替 /etc/foo(长度 8),不会冲突
            //   反之先替 /etc/foo 后剩 "/etc/<PATH>/bar",再替 /etc/foo/bar 找不到
            var sorted = paths.OrderByDescending(p => p.Length);
            var skeleton = command;
            foreach (var p in sorted) skeleton = skeleton.Replace(p, "<PATH>");
            return skeleton;
        }
    }
}
