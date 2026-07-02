using ClawCode.Core.Models;

namespace ClawCode.Tests.Models
{
    public class SessionIdTests
    {
        [Fact]
        public void New_每次返回不同的Id()
        {
            var a = SessionId.New();
            var b = SessionId.New();

            Assert.NotEqual(a, b);
        }

        [Fact]
        public void New_返回的Id非空()
        {
            var id = SessionId.New();
            Assert.False(string.IsNullOrWhiteSpace(id.Value));
        }

        [Fact]
        public void Parse_空字符串抛异常()
        {
            Assert.Throws<ArgumentException>(() => SessionId.Parse(""));
            Assert.Throws<ArgumentException>(() => SessionId.Parse("   "));
        }

        [Fact]
        public void Parse_null抛异常()
        {
            Assert.Throws<ArgumentException>(() => SessionId.Parse(null!));
        }

        [Fact]
        public void Parse_合法字符串往返一致()
        {
            var original = SessionId.New();
            var parsed = SessionId.Parse(original.Value);

            Assert.Equal(original, parsed);
        }

        [Fact]
        public void ToString_返回Value字段()
        {
            var id = new SessionId("sess-456");
            Assert.Equal("sess-456", id.ToString());
        }
    }
}
