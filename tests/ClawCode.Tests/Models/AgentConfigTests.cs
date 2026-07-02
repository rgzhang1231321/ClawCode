using ClawCode.Core.Enums;
using ClawCode.Core.Models;
using Microsoft.Extensions.AI;

namespace ClawCode.Tests.Models
{
    public class AgentConfigTests
    {
        [Fact]
        public void 默认Name是ClawCode()
        {
            var c = new AgentConfig();
            Assert.Equal("ClawCode", c.Name);
        }

        [Fact]
        public void 默认SystemInstruction是助手提示()
        {
            var c = new AgentConfig();
            Assert.Equal("You are a helpful assistant.", c.SystemInstruction);
        }

        [Fact]
        public void 默认Tools是空列表()
        {
            var c = new AgentConfig();
            Assert.Empty(c.Tools);
        }

        [Fact]
        public void 默认ApprovalMode是Always()
        {
            var c = new AgentConfig();
            Assert.Equal(ApprovalMode.Always, c.approvalMode);
        }

        [Fact]
        public void 默认WorkspaceRoot为null()
        {
            var c = new AgentConfig();
            Assert.Null(c.WorkspaceRoot);
        }

        [Fact]
        public void Tools_init_only_用对象初始化器赋值()
        {
            // Tools 是 init-only,只能在构造时设,后续不能改
            //   验证:对象初始化器赋值生效,且通过 IReadOnlyList 暴露
            AIFunction fakeTool = AIFunctionFactory.Create(() => "hi", "fakeTool", "fake description");
            var c = new AgentConfig { Tools = new[] { fakeTool } };

            Assert.Single(c.Tools);
            Assert.Equal("fakeTool", c.Tools[0].Name);
        }

        [Fact]
        public void Id和Name可读可写()
        {
            // Id / Name 是 set 属性(不是 init),可后续修改 —— 跟 Tools 的 init-only 区分
            var c = new AgentConfig
            {
                Id = AgentId.New(),
                Name = "MyAgent"
            };
            c.Name = "Renamed";

            Assert.Equal("Renamed", c.Name);
        }
    }
}
