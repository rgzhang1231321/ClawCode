using ClawCode.Core.Observability;

namespace ClawCode.Tests.Tools
{
    public class WorkspaceAccessSessionTests
    {
        [Fact]
        public void 新建会话_没任何grant()
        {
            var s = new WorkspaceAccessSession();
            Assert.False(s.IsGranted("Read", "/etc/passwd"));
        }

        [Fact]
        public void Grant后IsGranted返回true()
        {
            var s = new WorkspaceAccessSession();
            s.Grant("Read", "/etc/passwd");
            Assert.True(s.IsGranted("Read", "/etc/passwd"));
        }

        [Fact]
        public void IsGranted_工具名大小写不敏感()
        {
            // OrdinalIgnoreCase:跟 Windows 路径比较一致
            var s = new WorkspaceAccessSession();
            s.Grant("Read", "/etc/passwd");
            Assert.True(s.IsGranted("READ", "/etc/passwd"));
            Assert.True(s.IsGranted("read", "/etc/passwd"));
        }

        [Fact]
        public void IsGranted_路径大小写不敏感()
        {
            var s = new WorkspaceAccessSession();
            s.Grant("Read", "/etc/passwd");
            Assert.True(s.IsGranted("Read", "/ETC/PASSWD"));
        }

        [Fact]
        public void Grant_只对该工具加路径组合生效()
        {
            // 安全契约:grant "Read /a" 不应该让 "Write /a" 通过
            var s = new WorkspaceAccessSession();
            s.Grant("Read", "/etc/passwd");

            Assert.True(s.IsGranted("Read", "/etc/passwd"));
            Assert.False(s.IsGranted("Write", "/etc/passwd"));
            Assert.False(s.IsGranted("Read", "/etc/shadow"));
        }

        [Fact]
        public void Grant_同一组合多次调用幂等()
        {
            // HashSet.Add 重复添加不会出错,IsGranted 还是 true
            var s = new WorkspaceAccessSession();
            s.Grant("Read", "/a");
            s.Grant("Read", "/a");
            s.Grant("Read", "/a");

            Assert.True(s.IsGranted("Read", "/a"));
        }

        [Fact]
        public void RevokeAll_清空所有grant()
        {
            var s = new WorkspaceAccessSession();
            s.Grant("Read", "/a");
            s.Grant("Write", "/b");
            s.Grant("Edit", "/c");

            s.RevokeAll();

            Assert.False(s.IsGranted("Read", "/a"));
            Assert.False(s.IsGranted("Write", "/b"));
            Assert.False(s.IsGranted("Edit", "/c"));
        }

        [Fact]
        public void RevokeAll后可以重新Grant()
        {
            // 验证 RevokeAll 不是把对象变成"已死",后续还能继续用
            var s = new WorkspaceAccessSession();
            s.Grant("Read", "/a");
            s.RevokeAll();
            s.Grant("Read", "/a");

            Assert.True(s.IsGranted("Read", "/a"));
        }
    }
}
