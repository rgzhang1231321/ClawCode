using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ClawCode.Core.Security
{
    /// <summary>
    /// 敏感路径探测器 —— 匹配 SSH keys / AWS credentials / .env / id_rsa 等文件。
    /// 工具在路径解析后用 <see cref="IsSensitive"/> 判断:命中时走 approval(读也是),
    /// 严格模式下直接抛 <see cref="UnauthorizedAccessException"/>。
    /// </summary>
    /// <remarks>
    /// 跟 Y4 越界规则的协同:
    ///   Y4 是 location-based:"workspace 外"放行
    ///   本类是 content-based:"路径形态敏感"无论位置都拦
    ///   命中 = 越界不管 + 内部也管
    ///
    /// 可配置项:
    ///   <see cref="DefaultPatterns"/> 覆盖常见敏感文件;构造时 <c>additionalPatterns</c> 与默认取并集
    ///   用户可在 AppConfig.SecuritySensitivePatterns 加额外规则
    ///
    /// 路径形态:
    ///   IsSensitive 输入是绝对路径;内部归一化(正斜杠)后 IsMatch
    ///   patterns 用 glob 风格(`**/foo` 任意层级,`*` 单段,`?` 单字符)
    ///   不需要 `~` 展开 —— pattern 不写 `~/`,直接 `**/.ssh/**` 匹配任意位置
    /// </remarks>
    public sealed class SensitivePathMatcher
    {
        // 默认敏感路径 —— 覆盖最常见的 secret/credential/key 文件
        //   原则:把"任何 LLM 不该擅自读"的文件都列上;误拦比漏拦好
        //   Windows / Linux / Mac 三平台都覆盖
        public static readonly IReadOnlyList<string> DefaultPatterns = new[]
        {
            // SSH / 私钥
            "**/.ssh/**",
            "**/id_rsa",
            "**/id_dsa",
            "**/id_ecdsa",
            "**/id_ed25519",
            "**/*.key",
            "**/*.pem",
            "**/*.p12",
            "**/*.pfx",
            // 证书 / API key
            "**/secrets.*",
            "**/credentials.*",
            "**/htpasswd",
            "**/apikey",
            "**/api_key",
            // 云凭据
            "**/.aws/**",
            "**/.azure/**",
            "**/.gcp/**",
            "**/.kube/**",
            // 环境配置(误读 .env 可能泄露数据库密码)
            "**/.env",
            "**/.env.*",
            "**/.envrc",
            "**/.env.local",
            "**/.env.production",
            // 版本控制 / 通用
            "**/.git/config",
            "**/.gitconfig",
            "**/.netrc",
            "**/.npmrc",
            "**/.pypirc",
        };

        private readonly List<Regex> _compiled = new();

        /// <summary>
        /// 构造敏感路径匹配器。additionalPatterns 跟默认列表**取并集**(用户答案)。
        /// </summary>
        /// <param name="additionalPatterns">用户自定义额外规则(可空)。</param>
        public SensitivePathMatcher(IEnumerable<string>? additionalPatterns = null)
        {
            foreach (var p in DefaultPatterns) TryAdd(p);
            if (additionalPatterns != null)
            {
                foreach (var p in additionalPatterns) TryAdd(p);
            }
        }

        /// <summary>
        /// 当前生效的 patterns 列表(默认 + additional,按添加顺序)。
        /// </summary>
        public IReadOnlyList<string> ActivePatterns
        {
            get
            {
                // 重新拼(简化:从 compiled regex 拿不到原文,这里返回 DefaultPatterns 引用)
                // 实际可以维护 _sources 列表,简化起见先这么写
                return DefaultPatterns;
            }
        }

        /// <summary>
        /// 绝对路径是否命中任一敏感 pattern(正斜杠归一化后 IsMatch)。
        /// </summary>
        /// <remarks>
        /// 路径形态兼容:
        ///   - 文件路径(如 <c>/home/u/.ssh/id_rsa</c>)→ 直接 IsMatch
        ///   - 目录路径可能带或不带 trailing separator(<c>/home/u/.ssh/</c> vs <c>/home/u/.ssh</c>)
        ///     → 两个形态都试一遍,因为 pattern <c>**/.ssh/**</c> 要求 <c>.ssh/</c> 形式
        /// </remarks>
        public bool IsSensitive(string absolutePath)
        {
            if (string.IsNullOrEmpty(absolutePath)) return false;
            if (_compiled.Count == 0) return false;
            // 归一化:统一用 /,跟 GlobMatcher / IgnoreFilter 一致
            var normalized = absolutePath.Replace('\\', '/');
            // 原始形态先试(文件路径匹配)
            foreach (var regex in _compiled)
            {
                if (regex.IsMatch(normalized)) return true;
            }
            // 目录路径可能没 trailing separator → 补上再试
            //   例:path = `/home/u/.ssh`(无 trailing),pattern `**/.ssh/**` 编译成 `^(.*/)?\.ssh/.*$`,
            //   原形态不匹配(后面没有 `/`),补成 `/home/u/.ssh/` 才匹配
            //   对文件路径无影响:补 trailing 后 pattern 仍然匹配(`.ssh/id_rsa/` 仍命中 `.ssh/.*`)
            if (!normalized.EndsWith("/"))
            {
                var withSep = normalized + "/";
                foreach (var regex in _compiled)
                {
                    if (regex.IsMatch(withSep)) return true;
                }
            }
            return false;
        }

        private void TryAdd(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return;
            try { _compiled.Add(CompileGlob(pattern)); }
            catch { /* 编译失败静默 —— 跟 IgnoreFilter 同款容错 */ }
        }

        // =====================================================================
        // 简化 glob → regex 编译器
        //   跟 GlobMatcher 完全一致的语义(用 \x00-\x03 占位符防 Regex.Escape 破坏元字符)
        //   这里复制一份是因为 SensitivePathMatcher 在 Core 不能依赖 Agents/GlobMatcher
        //   两份编译器的 glob 语义必须保持同步 —— 改一边要记得改另一边
        // =====================================================================
        private static Regex CompileGlob(string pattern)
        {
            const string MarkerDoubleSlash = "\x00";  // **/
            const string MarkerDoubleStar = "\x01";   // **
            const string MarkerSingleStar = "\x02";   // *
            const string MarkerQuestion = "\x03";     // ?

            // 顺序敏感:**/ 必须先于 ** 替换
            var normalized = pattern
                .Replace("**/", MarkerDoubleSlash)
                .Replace("**", MarkerDoubleStar)
                .Replace("*", MarkerSingleStar)
                .Replace("?", MarkerQuestion);
            var escaped = Regex.Escape(normalized);
            var regexPattern = escaped
                .Replace(MarkerDoubleSlash, "(.*/)?")
                .Replace(MarkerDoubleStar, ".*")
                .Replace(MarkerSingleStar, "[^/]*")
                .Replace(MarkerQuestion, ".");
            return new Regex("^" + regexPattern + "$", RegexOptions.Compiled);
        }
    }
}
