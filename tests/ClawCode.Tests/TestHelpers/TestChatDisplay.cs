using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Host;
using ClawCode.TUI.Rendering;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Tests.TestHelpers
{
    /// <summary>
    /// ChatDisplay 测试桩 —— override 关键方法做两件事:
    ///   1) PromptUserInput:从预排队的 <see cref="Inputs"/> 队列取输入,
    ///      跳过 AnsiConsole.Prompt 在 dotnet test 里的阻塞/EOF 问题
    ///   2) RenderXxx:把渲染调用收进 <see cref="RenderCalls"/>(类型化)和
    ///      <see cref="StreamedChunks"/>(流式 chunk 序列),测试断言用
    ///
    /// 其它 Render 副作用(<see cref="RenderWelcome"/> 等)什么都不做 —— 测试不需要它们
    /// </summary>
    public sealed class TestChatDisplay : ChatDisplay
    {
        // 用户输入队列:每次 PromptUserInput 从队首取一条,取完移除
        //   测试场景:"/exit" 后下一轮取 "/exit" → ChatLoop while 退出
        public ConcurrentQueue<string> Inputs { get; } = new();

        // 渲染调用记录 —— 测试可以断言 "RenderWelcome 被调用 1 次"、"RenderGoodbye 被调用 1 次" 等
        //   用 object[] 是因为 RenderWelcome(info)、RenderError(msg)、RenderGoodbye() 等签名不同
        public ConcurrentQueue<(string Method, object? Arg)> RenderCalls { get; } = new();

        // 流式 chunk 序列 —— 每次 RenderStreamingAsync 调用期间收集到的全部 AgentStreamChunk
        //   用 ConcurrentBag 因为 RenderStreamingAsync 可能在 Task 上下文跑(虽然当前是主线程)
        public List<List<AgentStreamChunk>> StreamedChunks { get; } = new();

        // 当前正在收集的 chunk buffer —— RenderStreamingAsync 进入时 new,foreach 收集
        //   在 RenderStreamingAsync override 内 lock 一次,避免与外层并发读 StreamedChunks 撞
        private readonly object _currentStreamLock = new();
        private List<AgentStreamChunk>? _currentStreamBuffer;
        // Phase 5:测试桩自己持有 _lastPendingRequest / _pendingLock(基类的字段是 private,看不见)
        private readonly object _pendingLock = new();
        private AgentStreamChunk.InputRequest? _lastPendingRequest;

        // 喂输入的便捷方法:支持任意字符串数,逗号分隔
        public TestChatDisplay EnqueueInputs(params string[] inputs)
        {
            foreach (var i in inputs) Inputs.Enqueue(i);
            return this;
        }

        public override Task<string> PromptUserInput(CancellationToken ct = default)
        {
            RenderCalls.Enqueue(("PromptUserInput", null));
            // TryDequeue:测试没排够输入时返 "" 触发 ChatLoop 的 continue(空白输入)
            //   而非死锁 —— 这样测试也能跑一些"只排了 2 条输入但代码用了 3 次"的容错场景
            if (Inputs.TryDequeue(out var input))
            {
                return Task.FromResult(input);
            }
            return Task.FromResult("");
        }

        public override void RenderWelcome(WelcomeInfo info)
        {
            RenderCalls.Enqueue(("RenderWelcome", info));
            // 测试不需要真实 Spectre 渲染
        }

        public override void RenderError(string message)
        {
            RenderCalls.Enqueue(("RenderError", message));
        }

        public override void RenderGoodbye()
        {
            RenderCalls.Enqueue(("RenderGoodbye", null));
        }

        public override void RenderSystemInfo(string message)
        {
            RenderCalls.Enqueue(("RenderSystemInfo", message));
        }

        public override void RenderLastReasoning()
        {
            RenderCalls.Enqueue(("RenderLastReasoning", null));
        }

        public override void RenderTools(IReadOnlyList<AIFunction> tools, string? filter, int maxRows, bool showDescription)
        {
            // 收参数测试更关心"被调用过"和工具数量,不关心格式
            RenderCalls.Enqueue(("RenderTools", tools.Count));
        }

        public override void RenderToolDetail(AIFunction tool)
        {
            RenderCalls.Enqueue(("RenderToolDetail", tool.Name));
        }

        public override async Task RenderStreamingAsync(
            IAsyncEnumerable<AgentStreamChunk> stream,
            CancellationToken ct = default)
        {
            RenderCalls.Enqueue(("RenderStreamingAsync", null));

            // 每个 RenderStreamingAsync 一次独立 buffer(对应一次 SendAsync 调用的所有 chunk)
            var buf = new List<AgentStreamChunk>();
            lock (_currentStreamLock)
            {
                _currentStreamBuffer = buf;
                StreamedChunks.Add(buf);
            }
            try
            {
                await foreach (var chunk in stream.WithCancellation(ct).ConfigureAwait(false))
                {
                    lock (_currentStreamLock)
                    {
                        _currentStreamBuffer?.Add(chunk);
                    }
                    buf.Add(chunk);
                    // Phase 5:遇到 InputRequest chunk 时缓存,供 ChatLoop 调 GetLastPendingInputRequestAsync 取
                    //   行为跟 ChatDisplay 基类一致,但绕过 Spectre 渲染(测试不需要)
                    if (chunk is AgentStreamChunk.InputRequest req)
                    {
                        lock (_pendingLock)
                        {
                            _lastPendingRequest = req;
                        }
                    }
                }
            }
            finally
            {
                lock (_currentStreamLock) _currentStreamBuffer = null;
            }
        }

        // 预排队的审批响应:测试控制"用户批准 / 拒绝"
        //   队列按顺序消费,跟 Inputs 同款
        public ConcurrentQueue<bool> ApprovalResponses { get; } = new();

        // 喂响应的便捷方法:true=批准,false=拒绝
        public TestChatDisplay EnqueueApprovals(params bool[] approved)
        {
            foreach (var a in approved) ApprovalResponses.Enqueue(a);
            return this;
        }

        public override Task<AgentStreamChunk.InputRequest?> GetLastPendingInputRequestAsync(CancellationToken ct = default)
        {
            RenderCalls.Enqueue(("GetLastPendingInputRequestAsync", null));
            lock (_pendingLock)
            {
                return Task.FromResult(_lastPendingRequest);
            }
        }

        public override Task<AIContent> ReadApprovalAsync(
            AgentStreamChunk.InputRequest req,
            CancellationToken ct = default)
        {
            RenderCalls.Enqueue(("ReadApprovalAsync", req.ToolName));
            // 测试预排队:取队首 true=批准,false=拒绝;取空时默认拒绝(安全)
            var approved = ApprovalResponses.TryDequeue(out var a) ? a : false;
            var response = req.Source.CreateResponse(approved, approved ? null : "test denied");
            return Task.FromResult<AIContent>(response);
        }
    }
}