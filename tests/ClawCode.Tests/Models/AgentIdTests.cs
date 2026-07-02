using ClawCode.Core.Models;

namespace ClawCode.Tests.Models
{
    public class AgentIdTests
    {
        [Fact]
        public void New_每次返回不同的Id()
        {
            var a = AgentId.New();
            var b = AgentId.New();

            Assert.NotEqual(a, b);
        }

        [Fact]
        public void New_返回的Id非空()
        {
            var id = AgentId.New();
            Assert.False(string.IsNullOrWhiteSpace(id.Value));
        }

        [Fact]
        public void Parse_空字符串抛异常()
        {
            Assert.Throws<ArgumentException>(() => AgentId.Parse(""));
            Assert.Throws<ArgumentException>(() => AgentId.Parse("   "));
        }

        [Fact]
        public void Parse_null抛异常()
        {
            Assert.Throws<ArgumentException>(() => AgentId.Parse(null!));
        }

        [Fact]
        public void Parse_合法字符串往返一致()
        {
            var original = AgentId.New();
            var parsed = AgentId.Parse(original.Value);

            Assert.Equal(original, parsed);
        }

        [Fact]
        public void ToString_返回Value字段()
        {
            var id = new AgentId("test-123");
            Assert.Equal("test-123", id.ToString());
        }
    }
}
