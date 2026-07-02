using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Agents.Extensions
{
    /// <summary>
    /// 加载完成的 MCP 会话:持有所有 McpClient 句柄 + 合并的工具集。
    /// IAsyncDisposable:TUI 退出时必须 dispose 才能杀掉 stdio 子进程,避免孤儿进程。
    /// </summary>
    public sealed class McpSession : IAsyncDisposable
    {
        private readonly List<McpClient> _clients = new();
        private readonly List<AIFunction> _tools = new();
        private bool _disposed;

        // internal 构造:外部拿不到无参实例,必须走 McpToolsExtensions.LoadMcpServersAsync 创建
        internal McpSession() { }
        // 空会话工厂:加载异常降级时用,或者没配 MCP server 时用
        //   比 public 构造语义更明确 —— "我要一个空会话",也避免外部乱建实例
        public static McpSession Empty { get; } = new();
        // 暴露给 AgentConfig.Tools 用的只读视图
        public IReadOnlyList<AIFunction> Tools => _tools;
        // 已成功连接的 MCP server 数量(欢迎屏展示用);加载失败的 server 不计入
        public int ClientCount => _clients.Count;

        // internal 方法:只给 McpToolsExtensions 用,外部不能改
        //   AddTool 单个添加 —— 加载代码要在 add 之前查重(避免同名工具静默覆盖)
        //   原 AddTools(IEnumerable) 拆掉:批量 add 没法做单工具级别的冲突检测
        internal void AddClient(McpClient client) => _clients.Add(client);
        internal void AddTool(AIFunction tool) => _tools.Add(tool);

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;

            // 逐个 dispose,best-effort:某个 dispose 抛了不能让后面的泄漏
            foreach (var client in _clients)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); }
                catch { /* ignore: best-effort shutdown */ }
            }
            _clients.Clear();
        }
    }
}
