using ClawCode.Core.Interfaces;
using ClawCode.Core.Models;
using ClawCode.Core.Observability;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Agents
{
    public sealed class AgentFactory: IAgentFactory
    {
        private readonly IChatClient _chatClient;
        private readonly IFrameworkTrace _trace;
        private readonly IFrameworkApprovalCallback _approvalCallback;
        /// <summary>
        /// 创建 <see cref="IClawAgent"/> 实例的工厂。
        /// 把传入的 <see cref="IChatClient"/> 装进 <see cref="ChatClientAgent"/>,
        /// 再包成我们自己的 <see cref="ClawCode"/>。
        ///
        /// Phase 2 最小实现:不挂中间件管线、不挂工具审批(那些是后续 Phase 的事)。
        /// </summary>
        public AgentFactory(IChatClient chatClient, IFrameworkTrace trace, IFrameworkApprovalCallback approvalCallback)
        {
            _chatClient = chatClient?? throw new ArgumentNullException(nameof(chatClient));
            _trace = trace?? throw new ArgumentNullException(nameof(trace));
            _approvalCallback = approvalCallback?? throw new ArgumentNullException(nameof(approvalCallback))    ;
        }

        public IClawAgent Create(AgentConfig agentConfig)
        {
            ArgumentNullException.ThrowIfNull(agentConfig, nameof(agentConfig));
            var chatOptions = new ChatOptions()
            {
                Instructions = agentConfig.SystemInstruction,
            };
            if (agentConfig.Tools is { Count: > 0 })
            {
                chatOptions.Tools = [..agentConfig.Tools];
            }

            var agentOptions = new ChatClientAgentOptions()
            {
                Id = string.IsNullOrWhiteSpace(agentConfig.Id.Value) ? null: agentConfig.Id.Value,
                Name = string.IsNullOrWhiteSpace(agentConfig.Name) ? null : agentConfig.Name,
                ChatOptions = chatOptions
            };
            // 关键改动:把 _chatClient 包进 ChatClientBuilder 管道,UseFunctionInvocation 才会生效
            // 这一步等于告诉 MAF:"遇到 FunctionCallContent 时,自己找工具去执行,把结果塞回 FunctionResultContent"
            // 没有这一步,LLM 会"决定调工具"但 MAF 不会"真的去调",我们收不到 ToolResult chunk
            var pipeline = _chatClient
                .AsBuilder()
                .UseFunctionInvocation(configure: cfg =>
            {
                cfg.MaximumIterationsPerRequest = 10;
                cfg.AllowConcurrentInvocation = false;
                cfg.IncludeDetailedErrors = true;  // ← 临时打开
                cfg.TerminateOnUnknownCalls = false;
            }).Build();

            var innerAgent = new ChatClientAgent(pipeline, agentOptions);

            return new ClawCode(innerAgent, agentConfig, _trace, _approvalCallback);
        }
    }
}
