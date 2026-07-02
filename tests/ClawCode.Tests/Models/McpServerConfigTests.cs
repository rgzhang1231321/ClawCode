using ClawCode.Core.Models;

namespace ClawCode.Tests.Models
{
    public class McpServerConfigTests
    {
        [Fact]
        public void 默认值正确()
        {
            // 验证所有字段的内建默认值 —— 配置文件没填某字段时,record 用这些值
            var c = new McpServerConfig();

            Assert.Equal("", c.Name);
            Assert.Equal("stdio", c.Transport);
            Assert.Equal("", c.Command);
            Assert.Empty(c.Args);
            Assert.Empty(c.Environment);
            Assert.Equal("", c.Url);
            Assert.Equal(10000, c.StartupTimeoutMs);
        }

        [Fact]
        public void With_表达式_能覆盖单个字段()
        {
            // record 的 with 表达式:拷贝一份只改指定字段
            //   实际场景:Program.cs 把 dictionary key 填进 Name 用这个
            var c = new McpServerConfig();
            var updated = c with { Name = "aliyun-oss" };

            Assert.Equal("aliyun-oss", updated.Name);
            // 原对象不变(record 不可变)
            Assert.Equal("", c.Name);
        }

        [Fact]
        public void With_表达式_能批量覆盖()
        {
            var c = new McpServerConfig();
            var updated = c with
            {
                Name = "aliyun-oss",
                Command = "node",
                Args = new() { "server.js" }
            };

            Assert.Equal("aliyun-oss", updated.Name);
            Assert.Equal("node", updated.Command);
            Assert.Single(updated.Args);
            Assert.Equal("server.js", updated.Args[0]);
        }

        [Fact]
        public void Environment_能塞多个键值对()
        {
            // 模拟 aliyun-oss 配置:4 个 env vars
            var env = new Dictionary<string, string>
            {
                ["OSS_ACCESS_KEY_ID"] = "id",
                ["OSS_ACCESS_KEY_SECRET"] = "secret",
                ["OSS_BUCKET"] = "uplabimg",
                ["OSS_REGION"] = "oss-cn-zhangjiakou"
            };
            var c = new McpServerConfig { Environment = env };

            Assert.Equal(4, c.Environment.Count);
            Assert.Equal("id", c.Environment["OSS_ACCESS_KEY_ID"]);
            Assert.Equal("oss-cn-zhangjiakou", c.Environment["OSS_REGION"]);
        }

        [Fact]
        public void StartupTimeoutMs_可设为自定义值()
        {
            var c = new McpServerConfig { StartupTimeoutMs = 5000 };
            Assert.Equal(5000, c.StartupTimeoutMs);
        }

        [Fact]
        public void Transport_可设为http_留扩展点()
        {
            // Phase 11 不实现 http transport,但字段能配(加载时会跳过 + 打提示)
            var c = new McpServerConfig { Transport = "http", Url = "http://localhost:8080" };
            Assert.Equal("http", c.Transport);
            Assert.Equal("http://localhost:8080", c.Url);
        }
    }
}
