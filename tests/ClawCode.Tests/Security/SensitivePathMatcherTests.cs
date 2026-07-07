using ClawCode.Core.Security;

namespace ClawCode.Tests.Security
{
    /// <summary>
    /// SensitivePathMatcher 测试 —— 覆盖默认列表命中、additional 并集、跨平台路径归一化。
    /// 不依赖文件系统(直接传绝对路径字符串),测试快且可重复。
    /// </summary>
    public class SensitivePathMatcherTests
    {
        [Fact]
        public void 默认_命中ssh私钥()
        {
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_rsa")));
            Assert.True(m.IsSensitive("/home/user/.ssh/id_ed25519"));
        }

        [Fact]
        public void 默认_命中aws凭据()
        {
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aws", "credentials")));
        }

        [Fact]
        public void 默认_命中env文件()
        {
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive("/app/.env"));
            Assert.True(m.IsSensitive("/app/.env.local"));
            Assert.True(m.IsSensitive("/app/.env.production"));
        }

        [Fact]
        public void 默认_命中证书和key文件()
        {
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive("/etc/ssl/server.key"));
            Assert.True(m.IsSensitive("/var/ssl/cert.pem"));
            Assert.True(m.IsSensitive("/var/ssl/cert.p12"));
        }

        [Fact]
        public void 默认_命中gitconfig_netrc_npmrc()
        {
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gitconfig")));
            Assert.True(m.IsSensitive("/home/user/.netrc"));
            Assert.True(m.IsSensitive("/home/user/.npmrc"));
        }

        [Fact]
        public void 默认_不命中普通代码文件()
        {
            var m = new SensitivePathMatcher();
            Assert.False(m.IsSensitive("/app/src/main.cs"));
            Assert.False(m.IsSensitive("/home/user/Documents/notes.txt"));
            Assert.False(m.IsSensitive("/var/log/app.log"));
        }

        [Fact]
        public void additional_跟默认取并集()
        {
            // 配 additional:应该能命中,但默认仍生效
            var m = new SensitivePathMatcher(new[] { "**/secrets-pro/**" });
            // 默认仍命中
            Assert.True(m.IsSensitive("/app/.env"));
            // additional 命中
            Assert.True(m.IsSensitive("/app/secrets-pro/db.txt"));
            // 无关路径不命中
            Assert.False(m.IsSensitive("/app/src/main.cs"));
        }

        [Fact]
        public void additional_空_不影响默认行为()
        {
            var m1 = new SensitivePathMatcher();
            var m2 = new SensitivePathMatcher(Array.Empty<string>());
            var m3 = new SensitivePathMatcher(null);

            // 三种构造都应有相同默认行为
            Assert.True(m1.IsSensitive("/app/.env"));
            Assert.True(m2.IsSensitive("/app/.env"));
            Assert.True(m3.IsSensitive("/app/.env"));
        }

        [Fact]
        public void 路径_反斜杠_被归一化到正斜杠()
        {
            // Windows 风格路径 vs Unix 风格 → 应该都命中
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive(@"C:\Users\foo\.ssh\id_rsa"));
            Assert.True(m.IsSensitive("/C/Users/foo/.ssh/id_rsa"));
        }

        [Fact]
        public void 路径_空或null_不抛()
        {
            var m = new SensitivePathMatcher();
            Assert.False(m.IsSensitive(""));
            Assert.False(m.IsSensitive(null!));
        }

        [Fact]
        public void additional_无效pattern_静默忽略()
        {
            // 编译失败的 pattern 不应该让构造抛
            var ex = Record.Exception(() => new SensitivePathMatcher(new[] { "[unclosed", "**/valid/**" }));
            Assert.Null(ex);
            // 合法 pattern 仍生效
            var m = new SensitivePathMatcher(new[] { "[unclosed", "**/valid/**" });
            Assert.True(m.IsSensitive("/app/valid/x"));
        }

        [Fact]
        public void 默认_命中kube和gcp()
        {
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kube", "config")));
            Assert.True(m.IsSensitive("/home/user/.gcp/credentials.json"));
        }

        [Fact]
        public void 默认_命中htpasswd_apikey_apikey()
        {
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive("/etc/nginx/htpasswd"));
            Assert.True(m.IsSensitive("/app/config/apikey"));
            Assert.True(m.IsSensitive("/app/config/api_key"));
        }

        [Fact]
        public void 目录路径_无trailing_separator_也命中()
        {
            // 修复:目录路径可能没 trailing separator(如 ResolveDirectoryPath 直接返回 resolvedPath)
            // pattern `**/.ssh/**` 编译成 `^(.*/)?\.ssh/.*$` 要求 `.ssh/` 形式
            // 不补 trailing 时 `/foo/.ssh` 不匹配,补上 `/foo/.ssh/` 才匹配
            var m = new SensitivePathMatcher();
            Assert.True(m.IsSensitive("/foo/.ssh"));      // 无 trailing
            Assert.True(m.IsSensitive("/foo/.ssh/"));     // 有 trailing
            Assert.True(m.IsSensitive("/foo/.ssh/id_rsa"));  // 内部文件
        }
    }
}
