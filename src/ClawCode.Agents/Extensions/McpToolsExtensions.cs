using ClawCode.Core.Models;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace ClawCode.Agents.Extensions
{
    /// <summary>
    /// MCP 加载入口:把配置里的 McpServers 列表连接成工具集,跟内建 file/shell 工具合并。
    /// </summary>
    public static class McpToolsExtensions
    {
        /// <summary>
        /// 启动期一次性连接所有配置的 MCP server。失败的跳过(打 stderr 提示),
        /// 不让单个坏配置阻塞 TUI 起来 —— 降级到只剩内建工具。
        /// 返回的 McpSession 持有底层 McpClient 句柄,会话结束必须 DisposeAsync 才能杀掉 stdio 子进程。
        /// </summary>
        /// <param name="existingToolNames">
        /// 调用方必须把已经准备好的内建工具名(file/shell 等)传进来做种子。
        /// 不传就传 null —— null 表示"我不管冲突,你自己看着办"。
        /// 这样 MCP 工具和内建工具同名时能检测到,不会静默覆盖。
        /// </param>
        public static async Task<McpSession> LoadMcpServersAsync(
            IReadOnlyList<McpServerConfig> servers,
            IReadOnlyCollection<string>? existingToolNames,
            CancellationToken ct = default)
        {
            var session = new McpSession();
            // 没配 → 空会话直接返回,后面 AddTools / DisposeAsync 都是空操作
            if (servers.Count == 0) return session;

            // 已经收集的工具名集合(本批次内 + 内建工具都进来,做全集合冲突检测)
            //   HashSet 而不是 List:AIFunction 数量可能上百,O(1) 查重
            //   StringComparer.Ordinal:工具名是 SDK 暴露的标识符,不做大小写折叠
            //   existingToolNames 允许 null(调用方没传 = 信任 MCP 不会撞,降级到批次内检测)
            var takenNames = existingToolNames is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(existingToolNames, StringComparer.Ordinal);

            foreach (var cfg in servers)
            {
                // 字段校验:Name / Command 空的配置跳过,不让一个坏配置阻塞启动
                if (string.IsNullOrWhiteSpace(cfg.Name))
                {
                    Console.Error.WriteLine("[MCP] 跳过配置:Name 为空");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(cfg.Command))
                {
                    Console.Error.WriteLine($"[MCP] 跳过 {cfg.Name}:Command 为空");
                    continue;
                }

                var stdioOpts = new StdioClientTransportOptions
                {
                    Name = cfg.Name,
                    Command = cfg.Command,
                    Arguments = cfg.Args
                };
                // cfg.Environment:用户配置的 env vars,塞进子进程环境
                //   EnvironmentVariables 默认 null(SDK 不初始化),必须 ??= 初始化
                if (cfg.Environment.Count > 0)
                {
                    stdioOpts.EnvironmentVariables ??= new Dictionary<string, string?>();
                    foreach (var (k, v) in cfg.Environment)
                    {
                        stdioOpts.EnvironmentVariables[k] = v;
                    }
                }

                // Phase 11 只实现 stdio;http 走 default 分支跳过(留扩展点,不报错)
                IClientTransport transport;
                if (cfg.Transport.Equals("stdio", StringComparison.OrdinalIgnoreCase))
                {
                    transport = new StdioClientTransport(stdioOpts);
                }
                else
                {
                    Console.Error.WriteLine($"[MCP] 跳过 {cfg.Name}:不支持的 transport '{cfg.Transport}'(Phase 11 只支持 stdio)");
                    continue;
                }

                int effectiveTimeout=0;
                McpClient? client = null;
                try
                {
                    effectiveTimeout = cfg.StartupTimeoutMs > 0 ? cfg.StartupTimeoutMs: 30_000;
                    using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

                    // CreateAsync 内部会启动子进程 + 完成 MCP 握手;失败会抛(连接超时 / 进程起不来等)
                    client = await McpClient.CreateAsync(transport, cancellationToken: linkedCts.Token).ConfigureAwait(false);
                    session.AddClient(client);  // 先存,确保后续 ListToolsAsync 抛了也能被 DisposeAsync 兜底

                    // ListToolsAsync 用独立 CTS:不复用启动预算,防"启动慢 + 枚举慢"串起来误判超时
                    //   5s 独立预算:工具枚举纯内存操作,MCP server 已连上,5s 内必完成
                    //   不再依赖 ct(MCP 工具枚举是初始化阶段,用户在等 TUI 起来,不等外部取消)
                    using var listCts = new CancellationTokenSource(5_000);
                    var serverTools = await client.ListToolsAsync(cancellationToken: listCts.Token).ConfigureAwait(false);

                    // C-2 冲突检测:同 server 内同名工具 + 跟已加载工具(内建 + 前面 server)同名都跳过
                    //   安全降级优先于加前缀 —— 命名冲突的"谁优先"是策略,等用户反馈后再决定要不要加前缀
                    var accepted = 0;
                    foreach (var tool in serverTools)
                    {
                        if (!takenNames.Add(tool.Name))
                        {
                            Console.Error.WriteLine($"[MCP] {cfg.Name}: 工具 '{tool.Name}' 名称冲突(已存在),跳过");
                            continue;
                        }
                        session.AddTool(tool);
                        accepted++;
                    }

                    //Console.Error.WriteLine($"[MCP] {cfg.Name}: 已加载 {accepted}/{serverTools.Count} 个工具");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // C-3 触发:启动超时(我们自己的 timeoutCts 触发的,不是外部 ct)
                    //   client 已经在 try 内创建(超时也可能在 CreateAsync 期间),DisposeAsync 兜底
                    Console.Error.WriteLine($"[MCP] {cfg.Name} 启动超时({effectiveTimeout}ms)");
                }
                catch (Exception ex)
                {
                    // 单 server 失败不致命 → 已连上的 client 会随 session.DisposeAsync 一起释放
                    Console.Error.WriteLine($"[MCP] {cfg.Name} 加载失败: {ex.Message}");
                }
            }
            return session;
        }
    }


}
