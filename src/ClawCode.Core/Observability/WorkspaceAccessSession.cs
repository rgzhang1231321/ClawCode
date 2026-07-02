using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Observability
{
    /// <summary>
    /// 当前会话里,用户已经授权过的(工具,操作)对。
    /// 比如用户授权了"Read 工具可以读 C:\foo\bar.txt",后续 Read 调用就直接放行不再问。
    /// 进程内 memory,不跨进程持久化。
    /// </summary>
    public sealed class WorkspaceAccessSession
    {
        private readonly HashSet<string> _grants = new(StringComparer.OrdinalIgnoreCase);
        public bool IsGranted(string toolName, string target)
        {
            return _grants.Contains($"{toolName}|{target}");
        }
        public void Grant(string toolName, string target)
        {
            _grants.Add($"{toolName}|{target}");
        }
        public void RevokeAll()
        {
            _grants.Clear();
        }
    }
}
