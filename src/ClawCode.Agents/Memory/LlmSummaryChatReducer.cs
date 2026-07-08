using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Memory
{
    /// <summary>
    /// Phase 20:基于 LLM 的 chat reducer -- 把"老消息"调 LLM 压成一段结构化摘要,
    /// 保留最后 N 条消息原样,组合成 <c>[summary] + recent</c> 喂回 LLM。
    ///
    /// 实现 <see cref="IChatReducer"/>(来自 Microsoft.Extensions.AI)--
    /// 这是 MEAI 的稳定 API,不是 [Experimental] MAF 的 SummarizationCompactionStrategy。
    ///
    /// 设计:
    /// - 拿 <see cref="IChatClient"/>(复用主 chat pipeline,同 model 同 endpoint,省成本)
    /// - 拼 system prompt + 完整对话(含工具调用/结果) -> 调 <c>GetResponseAsync</c> 拿摘要文本
    /// - 摘要包成 Assistant role 消息(标注"这是 LLM 生成的总结",不是 user 输入)
    /// - 失败兜底:LLM 抛异常时返原 list,不破坏流程(allow 模型继续对话,下次自动重试压缩)
    ///
    /// 注入点:AgentFactory 装配时挂到 <c>InMemoryChatHistoryProviderOptions.ChatReducer</c>。
    /// </summary>
    public sealed class LlmSummaryChatReducer : IChatReducer
    {
        private readonly IChatClient _client;
        private readonly UsageCapturingChatClient _usageSource;
        private readonly int _keepLastN;
        private readonly string _summaryPrompt;
        private readonly int? _maxTokens;

        /// <summary>
        /// 工具结果渲染时的截断上限。一个 <c>read_file</c> 可能返回 5KB 代码,
        /// 全部喂给摘要 LLM 会撑爆它自己的 context -- 截到 <see cref="ToolResultRenderLimit"/> 字符,
        /// 让 LLM 知道"用户读了这个文件、大致开头是啥"就够摘要用了。
        /// </summary>
        private const int ToolResultRenderLimit = 1500;

        /// <summary>
        /// 构造一个 LLM 摘要 reducer。
        /// </summary>
        /// <param name="client">用于调 LLM 拿摘要的 <see cref="IChatClient"/>。复用主 chat client,同 model 同 endpoint。</param>
        /// <param name="usageSource">共享的 <see cref="UsageCapturingChatClient"/> -- 主聊天 pipeline 和 reducer 共用同一个实例,
        /// 这样 reducer 能读到主聊天捕获的 <see cref="UsageCapturingChatClient.LastTotalTokens"/>。</param>
        /// <param name="keepLastN">压缩时保留最后多少条原样消息(防 LLM 一次看不到最近对话)。默认 6(约 3 轮 user/assistant 交替)。</param>
        /// <param name="summaryPrompt">system 提示,告诉 LLM 怎么压缩。空 -> 用 <see cref="DefaultSummaryPrompt"/>。</param>
        /// <param name="maxTokens">非空时走 token 触发:上次 LLM 响应的 <c>TotalTokenCount</c> &gt; maxTokens 才压缩;
        /// 空(或 usageSource 还没捕获到 usage)时退化到 keepLastN+1 消息数判断。两种模式下 keepLastN 都生效。</param>
        public LlmSummaryChatReducer(
            IChatClient client,
            UsageCapturingChatClient usageSource,
            int keepLastN = 8,
            string? summaryPrompt = null,
            int? maxTokens = null)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _usageSource = usageSource ?? throw new ArgumentNullException(nameof(usageSource));
            if (keepLastN < 0) throw new ArgumentOutOfRangeException(nameof(keepLastN), "must be >= 0");
            if (maxTokens.HasValue && maxTokens.Value <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxTokens), "must be > 0 when set");
            _keepLastN = keepLastN;
            _summaryPrompt = string.IsNullOrEmpty(summaryPrompt) ? DefaultSummaryPrompt : summaryPrompt;
            _maxTokens = maxTokens;
        }

        /// <summary>
        /// 默认 system prompt:让 LLM 提取核心问题 / 已做决策 / 待办 / 关键工具结果。
        /// 中文 -- ClawCode 默认中文交流,prompt 用中文 LLM 看到更顺眼。
        /// </summary>
        public const string DefaultSummaryPrompt =
            "你是一个对话压缩助手。把以下聊天历史压缩成结构化中文摘要,保留:\n" +
            "1) 用户的核心问题/目标\n" +
            "2) 已做的关键决策(以及理由)\n" +
            "3) 待完成的事项\n" +
            "4) 重要的工具调用结果(文件路径 / 错误信息等)\n" +
            "5) 重要的代码片段或文件路径\n" +
            "要求:不要废话,不要重复用户原话,不要带\"以上是摘要\"这种元描述。";

        /// <summary>
        /// 调 LLM 把"老消息"压成一段摘要,返 <c>[summary] + 保留 N 条原消息</c>。
        /// 触发条件(三选一,按顺序判断):
        ///   <list type="bullet">
        ///     <item><paramref name="maxTokens"/> 非空 + 有 usage 数据:上次 LLM 响应 TotalTokenCount &gt; maxTokens 才压缩</item>
        ///     <item><paramref name="maxTokens"/> 非空 + 还没 usage 数据(首次请求/刚 /new):退化到消息数 &gt; keepLastN+1 才压缩</item>
        ///     <item><paramref name="maxTokens"/> 空:消息数 &gt; keepLastN+1 才压缩</item>
        ///   </list>
        /// 两种模式下 <c>keepLastN</c> 都生效 -- 压缩时保留最近 keepLastN 条消息不压。
        /// LLM 抛异常时返原 list(不破坏流程)-- /compact 触发时也会看到 "压缩失败" 错误,但下次 SendAsync 还能继续。
        /// </summary>
        public async Task<IEnumerable<ChatMessage>> ReduceAsync(
            IEnumerable<ChatMessage> messages,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(messages);
            var list = messages as IList<ChatMessage> ?? messages.ToList();

            // 触发判断:
            //   - maxTokens 非空 + 有 usage 数据:用 LLM 返的 TotalTokenCount 判断(最准,包含工具调用 JSON/结果)
            //   - maxTokens 非空 + 还没 usage 数据(首次请求/刚 /new 重建):退化到 keepLastN+1 消息数判断
            //     不能"没 usage 就跳过" -- /resume 大 history 第一次请求会因没 usage 漏压,
            //     下一轮直接 context_length_exceeded 而 Usage 没返,死锁
            //   - maxTokens 空:走原 keepLastN 逻辑(消息数 > keepLastN+1 才压缩)
            if (_maxTokens.HasValue)
            {
                var lastTotal = _usageSource.LastTotalTokens;
                if (lastTotal.HasValue)
                {
                    if (lastTotal.Value <= _maxTokens.Value)
                        return list;
                }
                else
                {
                    if (list.Count <= _keepLastN + 1)
                        return list;
                }
            }
            else
            {
                if (list.Count <= _keepLastN + 1)
                    return list;
            }

            // 拆:前面是"待压缩",后面是"保留"
            //   边界保护:不能在 FunctionCallContent / FunctionResultContent 对中间切。
            //   场景:list = [..., assistant(fc=X), tool(fr=X), user, ...]
            //     朴素 splitIdx 落在 assistant(fc=X) 后、tool(fr=X) 前 ->
            //     toSummarize 吃掉 fc,preserved 留下 fr -> 下次 SendAsync 把 preserved 发给 LLM
            //     OpenAI 协议要求每个 tool_result 必须有 matching tool_call,fr 变孤儿 ->
            //     HTTP 400 "tool result's tool id not found"
            //   修复:扫 toSummarize 收集所有 FunctionCallContent.CallId,从朴素 splitIdx
            //     向前推进,把所有"matching 的 tool result 消息"一并纳入 toSummarize。
            //     preserved 起点必是"无 pending tool result"的安全边界。
            //     (反向不可能:tool_call 在前、tool_result 在后,若 fc 在 preserved 则 fr 必也在 preserved)
            var splitIdx = list.Count - _keepLastN;

            // 收集 toSummarize 范围内所有 FunctionCallContent.CallId
            var toSummarizeCallIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < splitIdx; i++)
            {
                foreach (var c in list[i].Contents)
                {
                    if (c is FunctionCallContent fc && !string.IsNullOrEmpty(fc.CallId))
                    {
                        toSummarizeCallIds.Add(fc.CallId);
                    }
                }
            }

            // 从朴素 splitIdx 向前推进:遇到"含 matching fr 的消息"就并进 toSummarize
            //   一旦遇到"不含 matching fr 的消息"就停 -- 后面才是真正要 preserve 的 recent
            //   含 non-matching fr 但同时含 matching fr 的消息(同条挂多个 fr)也并进 toSummarize:
            //     non-matching fr 的 fc 必在更早的 toSummarize 里(fr 严格在 fc 后,不可能 fc 在 preserved)
            //     所以 non-matching fr 也是有 fc 对应的,不会真孤儿;保守并进 toSummarize 无害
            while (splitIdx < list.Count)
            {
                var msg = list[splitIdx];
                var hasMatchingFr = false;
                foreach (var c in msg.Contents)
                {
                    if (c is FunctionResultContent fr && toSummarizeCallIds.Contains(fr.CallId))
                    {
                        hasMatchingFr = true;
                        break;
                    }
                }
                if (!hasMatchingFr) break;
                splitIdx++;
            }

            var toSummarize = list.Take(splitIdx).ToList();
            var preserved = list.Skip(splitIdx).ToList();

            // 拼 LLM 请求:system 提示 + 把 toSummarize 里的所有消息(含工具调用/结果)转成"角色: 内容"格式
            var summaryRequest = BuildSummaryRequest(toSummarize);
            var requestMessages = new List<ChatMessage>
            {
                new(ChatRole.System, _summaryPrompt),
                new(ChatRole.User, summaryRequest),
            };

            try
            {
                var response = await _client.GetResponseAsync(requestMessages, cancellationToken: cancellationToken).ConfigureAwait(false);
                // 拿最后一个 Assistant 消息的文本(MAF OpenAI 实现 response.Messages 通常 1 条)
                var summaryText = ExtractAssistantText(response);
                if (string.IsNullOrEmpty(summaryText))
                {
                    return list;   // LLM 返空 -> 视为失败,保留原 list
                }
                // 摘要包成 Assistant role 消息(标注"这是 LLM 生成的总结",不是 user 也不是 system)
                // [Summary] 前缀让后续读 history 的人一眼分辨
                var summary = new ChatMessage(ChatRole.Assistant, $"[Summary]\n{summaryText}");
                return ConcatPreservingOrder(summary, preserved);
            }
            catch (OperationCanceledException)
            {
                throw;   // 取消语义不能吞
            }
            catch (Exception)
            {
                // LLM 抽风/网络断/超时 -> 返原 list,不破坏现有 session
                //   下次 SendAsync 触发 BeforeMessagesRetrieval 会再试一次压缩
                return list;
            }
        }

        // 把 ChatMessage[] 转成 LLM 友好的"角色: 内容"格式
        //   跨多条消息也按顺序排,LLM 看到的就是完整对话流
        //   **包含工具调用 / 工具结果** -- 之前只读 m.Text 会漏掉 FunctionCallContent +
        //   FunctionResultContent,LLM 看不到用户读过什么文件、调过什么工具,摘要质量差
        private static string BuildSummaryRequest(IList<ChatMessage> messages)
        {
            var sb = new StringBuilder();
            sb.AppendLine("请把以下对话历史压缩成结构化摘要:");
            sb.AppendLine();
            foreach (var m in messages)
            {
                var role = m.Role.Value;
                foreach (var content in m.Contents)
                {
                    switch (content)
                    {
                        case TextContent tc when !string.IsNullOrEmpty(tc.Text):
                            sb.Append('[').Append(role).Append("]: ").AppendLine(tc.Text);
                            break;

                        case FunctionCallContent fc:
                            // 渲染成 "[assistant/调用工具]: read_file(path: foo.cs, limit: 100)"
                            //   Arguments 是 IReadOnlyDictionary<string, object?>,默认 ToString 返类型名
                            //   手动展开成 "key: value" 格式,LLM 看着顺眼
                            var args = fc.Arguments is null
                                ? ""
                                : string.Join(", ", fc.Arguments.Select(kv => $"{kv.Key}: {kv.Value}"));
                            sb.Append('[').Append(role).Append("/调用工具]: ")
                              .Append(fc.Name).Append('(')
                              .Append(args)
                              .AppendLine(")");
                            break;

                        case FunctionResultContent fr:
                            // 渲染成 "[tool/工具返回]: <截断到 ToolResultRenderLimit 字符>"
                            //   Result 可能是 string / object / 任何工具返回的类型 -- ToString 兜底
                            //   长 result(读整个文件)截到 N 字符,加 "...(截断)" 标记
                            var resultText = fr.Result?.ToString() ?? "";
                            if (resultText.Length > ToolResultRenderLimit)
                            {
                                resultText = resultText[..ToolResultRenderLimit] + "...(截断)";
                            }
                            if (resultText.Length > 0)
                            {
                                sb.Append('[').Append(role).Append("/工具返回]: ")
                                  .AppendLine(resultText);
                            }
                            break;
                    }
                }
            }
            return sb.ToString();
        }

        // 从 ChatResponse 里抽最后一条 Assistant 消息的文本
        //   MAF OpenAI 实现 response.Messages 通常 1 条 Assistant;其他实现可能多条
        private static string ExtractAssistantText(ChatResponse response)
        {
            if (response is null) return "";
            // 直接用 response.Text(MAF 1.13 有这个聚合属性,等价于把 Messages 的 text 拼起来)
            if (!string.IsNullOrEmpty(response.Text)) return response.Text;
            // 兜底:从 Messages 里反查
            var lastAssistant = response.Messages?
                .LastOrDefault(m => m.Role == ChatRole.Assistant);
            return lastAssistant?.Text ?? "";
        }

        // 把 summary 接在 preserved 前面,返新 list(IEnumerable<ChatMessage>)
        private static IEnumerable<ChatMessage> ConcatPreservingOrder(ChatMessage summary, IEnumerable<ChatMessage> preserved)
        {
            yield return summary;
            foreach (var m in preserved) yield return m;
        }
    }
}
