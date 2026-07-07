using ClawCode.Core.Interfaces;
using ClawCode.Core.Observability;
using ClawCode.TUI.Rendering;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using static ClawCode.Core.Observability.FrameworkEvent;

namespace ClawCode.TUI.Approval
{
    /// <remarks>
    /// Phase 7 实现:
    ///   - RequestOutsideWorkspaceAccessAsync(越界访问)—— 真实实现,先查 WorkspaceAccessSession,
    ///     命中则免问放行;未命中则问用户 y/n,y 后 grant 到 session
    /// 设计要点:
    ///   - 跟 stream 输出的"插队"问题:不需要特殊处理。stream 是顺序的,工具执行时
    ///     await 审批 → 用户输入 → 工具返回 → stream 推 [工具结果] chunk。审批 prompt
    ///     就在 stream 中间出现,LLM 不会一边输出一边等审批
    ///   - grant 粒度:per (operation, path) —— 同一 read 操作对同一文件,只问一次
    ///     不同 operation(写同一个文件)会再问一次 —— 用户可能想读但不想写
    ///   - grant 生命周期:进程内,直到 TUI 退出;/reset 不清,RevokeAll 留给未来命令(/revoke)
    /// </remarks>

    public class TuiApprovalCallback : IFrameworkApprovalCallback
    {
        //   构造注入 WorkspaceAccessSession —— 进程内 memory,记录用户已批准的(操作, 路径)对
        //   同一个 TUI 会话里,同一路径第二次访问 → IsGranted 命中 → 跳过询问,直接放行
        //   /reset 不会清 session(只有重启 TUI 才清),跟"WorkspaceAccessSession 不跨进程持久化"一致
        //   传 null 是允许的(虽然不推荐)—— null 时退化为"每次都问",跟 Phase 7 第 1 步行为一致
        private readonly WorkspaceAccessSession? _session;
        // 构造注入 trace —— 审批前后 publish AwaitingApproval / ApprovalResolved 事件
        //   没有 trace → trace panel 看不到"等待审批"和"审批结果",用户视角少了上下文
        //   跟其他 publish 一样不 await(PublishAsync 是值类型 fire-and-forget,UI 不会被卡)
        private readonly IFrameworkTrace? _trace;

        public TuiApprovalCallback(WorkspaceAccessSession? session, IFrameworkTrace? trace = null)
        {
            _session = session;
            _trace = trace;
        }

        public async ValueTask<bool> RequestApprovalAsync(string toolName, string argumentJson, CancellationToken cancellationToken = default)
        {
            // 解析 argumentJson 拿 command 字段
            //   BashTool/PowerShellTool 传的是 { command, cwd, timeoutMs } 的 JSON
            //   解析成功 → 拿 command 做 grant key(用户对 "ls" 批一次,以后 "ls" 不再问)
            //   解析失败 → 兜底用 rawJson 显示(用户至少看得到完整参数)
            string displayCommand;
            try
            {
                using var doc = JsonDocument.Parse(argumentJson);
                displayCommand = doc.RootElement.TryGetProperty("command", out var cmd)
                    ? cmd.GetString() ?? argumentJson
                    : argumentJson;
            }
            catch (JsonException)
            {
                displayCommand = argumentJson;
            }

            // grant 缓存:跟 workspace access 一样的 (toolName, target) 粒度
            if (_session?.IsGranted(toolName, displayCommand) == true)
            {
                return true;
            }

            // 弹审批 —— 跟越界审批同样的提示风格,统一 UX
            // 审批前 publish AwaitingApproval:让 trace panel 知道"现在在等用户拍板"
            //   不 await —— 异步不阻塞审批主路径,fire-and-forget
            if (_trace is not null)
            {
                _ = _trace.PublishAsync(new AwaitingApproval(toolName, argumentJson));
            }
            lock (ConsoleGate.Sync)
            {
                Console.WriteLine($"[审批] {toolName}: {displayCommand}");
                Console.Write("放行?(y/n): ");
            }

            var line = await ReadLineCancellableAsync(cancellationToken).ConfigureAwait(false);
            // 审批后 publish ApprovalResolved:让 trace panel 知道结果(放行/拒绝)
            var approved = line?.Trim().ToLowerInvariant() == "y";
            if (_trace is not null)
            {
                _ = _trace.PublishAsync(new ApprovalResolved(toolName, approved));
                // Phase C:publish DecisionRecorded —— 审批点是人类最关注的"决策事件"
                //   decision="approval.ask" outcome=approved/rejected —— /checkpoint 表里会清晰列出
                //   duration 0(同步决策,无耗时)
                _ = _trace.PublishAsync(new DecisionRecorded(
                    Decision: "approval.ask",
                    Context: $"{toolName}: {Truncate(displayCommand, 60)}",
                    Outcome: approved ? "approved" : "rejected",
                    DurationMs: 0));
            }
            if (approved)
            {
                _session?.Grant(toolName, displayCommand);
                return true;
            }
            return false;
        }
        // Console.ReadLine 不可打断:用 WhenAny 让取消时 await 返回
        //   取消触发时返回 null(调用方按拒绝处理);后台 readTask 仍阻塞在 stdin,
        //   但取消场景 = 用户 Ctrl+C 退出,进程即将结束,泄漏的读线程无害
        private static async Task<string?> ReadLineCancellableAsync(CancellationToken ct)
        {
            var readTask = Task.Run(() => Console.ReadLine());   // ct 在这里拦不住阻塞读
            var completed = await Task.WhenAny(
                readTask,
                Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
            return completed == readTask ? await readTask.ConfigureAwait(false) : null;
        }
        // 越界访问审批 —— Phase 7 的核心
        //   文件工具在自己代码里直接调(不走 MAF 流),传 operation="read"/"write"/"edit"/"glob"/"grep"
        //   path 是 WorkspacePathResolver 解析后的绝对路径
        //   返回 ToolApprovalDecision(Approved=true/false, Reason=null/原因)
        public async ValueTask<ToolApprovalDecision> RequestOutsideWorkspaceAccessAsync(
            string operation,
            string path,
            string? diffPreview = null,
            CancellationToken cancellationToken = default)
        {

            // 0) 快速通道:已经 grant 过 → 直接放行,不问
            //   IsGranted(operation, path) 检查 _session 里的 grant 集合
            //   命中 → 静默 Approved=true(不打印提示,不打扰用户)
            //   为什么用 operation 当 toolName:WorkspaceAccessSession 设计的 Grant(toolName, target)
            //   接口,但我们的"工具"维度跟 operation 维度对齐(同一个 read 工具对 read 操作)
            //   所以"已批准 read 操作访问某路径"语义正确
            //   OrdinalIgnoreCase 由 WorkspaceAccessSession 内部保证(HashSet 用 OrdinalIgnoreCase)
            if (_session?.IsGranted(operation, path) == true)
            {
                return new ToolApprovalDecision(true);
            }
            // B:operation + path 显示出来,让用户知道在批什么(兑现注释承诺)
            //   审批前 publish AwaitingApproval:越界访问也走同一套 trace,ArgumentsJson 塞 operation+path
            if (_trace is not null)
            {
                _ = _trace.PublishAsync(new AwaitingApproval(operation, path));
            }
            Console.WriteLine($"[审批] 越界访问: {operation} → {path}");
            // diff 预览(Edit 越界时传):用户决定前看一眼"会改成什么样"
            //   不抛不 await —— 渲染失败就跳过,不让审批被破坏
            if (!string.IsNullOrEmpty(diffPreview))
            {
                Console.WriteLine();
                Console.WriteLine(diffPreview);
                Console.WriteLine();
            }
            Console.Write("放行?(y/n): ");
            var line = await ReadLineCancellableAsync(cancellationToken).ConfigureAwait(false);

            // A:line 为 null(EOF/取消)→ null-conditional 链路下 answer=null → ≠"y" → 拒绝
            //    才真正兑现"输入流关闭 → 拒绝"的语义(原代码 NRE 崩掉审批)
            var answer = line?.Trim().ToLowerInvariant();
            // 审批后 publish ApprovalResolved
            var approved = answer == "y";
            if (_trace is not null)
            {
                _ = _trace.PublishAsync(new ApprovalResolved(operation, approved));
                // Phase C:越界访问的决策记录 —— decision="approval.outside-workspace"
                _ = _trace.PublishAsync(new DecisionRecorded(
                    Decision: "approval.outside-workspace",
                    Context: $"{operation} → {path}",
                    Outcome: approved ? "approved" : "rejected",
                    DurationMs: 0));
            }
            if (approved)
            {
                _session?.Grant(operation, path);
                return new ToolApprovalDecision(true);
            }
            return new ToolApprovalDecision(false, $"user denied {operation} access to '{path}'");
        }

        // 上下文截断 —— 防 DecisionRecorded 的 context 把 trace 表格撑爆
        //   60 字符够 LLM 看"调了啥"了,长命令/长路径截断即可
        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
    }
}
