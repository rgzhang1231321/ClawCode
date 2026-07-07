using System.Text.RegularExpressions;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 共享的 glob→regex 编译逻辑 —— 给 GlobTool 和 ConfigurablePermissionPolicy 共用。
    /// 防止两份 glob 语义不同步(之前 Phase 6 policy 是 `*`=`.*`,Phase 5 glob 是 `*`=`[^/]*`,
    /// 用户配 policy 时容易踩坑)。
    /// </summary>
    /// <remarks>
    /// Glob 语法(Phase 5 GlobTool 起就这版,Phase X 同步给 policy):
    ///   *    单段 —— 匹配除 / 外的任意字符
    ///   **   多段 —— 匹配任意字符(含 /)
    ///   **/  路径前缀 —— 匹配"任意层路径 + /"或空,常用于 "**/*.cs" 模式
    ///   ?    单字符
    /// 不支持 []/{} 这类字符集 —— LLM 用不到,加了反而复杂
    ///
    /// 设计要点:
    ///   - 用 4 个不可见占位符(\x00~\x03)替换通配符后再 Regex.Escape,防止 . ( [ 这些 regex 元字符被破坏
    ///   - **/ 必须先于 ** 替换(否则 **/ 会拆成两个 ** + /)
    ///   - 编译时 RegexOptions.Compiled:policy 是启动期一次编译,运行期 IsMatch 频繁
    ///   - 用 ^...$ 锚定全字符串,跟原 policy 行为一致("Bash(git)" 不会匹配 "git status")
    /// </remarks>
    public static class GlobMatcher
    {
        // 占位符:用控制字符,正常 glob pattern 不会出现
        private const string MarkerDoubleSlash = "\x00";  // **/
        private const string MarkerDoubleStar = "\x01";   // **
        private const string MarkerSingleStar = "\x02";   // *
        private const string MarkerQuestion = "\x03";     // ?

        /// <summary>
        /// 把 glob pattern 编译成正则。返回的正则用 ^...$ 锚定,匹配整个字符串。
        /// </summary>
        public static Regex Compile(string pattern)
        {
            // 顺序敏感:**/ 必须先于 ** 替换(否则 **/ 会被分成两个 ** + /)
            var normalized = pattern
                .Replace("**/", MarkerDoubleSlash)
                .Replace("**", MarkerDoubleStar)
                .Replace("*", MarkerSingleStar)
                .Replace("?", MarkerQuestion);

            // Regex.Escape 处理 . ( [ \ 等元字符 → \. \( \[ \\
            var escaped = Regex.Escape(normalized);

            // 把占位符换成对应的 regex 语义
            var regexPattern = escaped
                .Replace(MarkerDoubleSlash, "(.*/)?")  // **/ = 可选"任意路径 + /"
                .Replace(MarkerDoubleStar, ".*")        // ** = 任意字符含 /
                .Replace(MarkerSingleStar, "[^/]*")     // *  = 任意字符不含 /(单段)
                .Replace(MarkerQuestion, ".");          // ?  = 单字符

            return new Regex("^" + regexPattern + "$", RegexOptions.Compiled);
        }
    }
}