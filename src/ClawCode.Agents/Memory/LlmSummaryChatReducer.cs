using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace ClawCode.Agents.Memory
{
    /// <summary>
    /// Phase 20:基于 LLM 的 chat reducer —— 把"老消息"调 LLM 压成一段结构化摘要,
    /// 保留最后 N 条消息原样,组合成 <c>[summary] + recent</c> 喂回 LLM。
    ///
    /// 实现 <see cref="IChatReducer"/>(来自 Microsoft.Extensions.AI)——
    /// 这是 MEAI 的稳定 API,不是 [Experimental] MAF 的 SummarizationCompactionStrategy。
    ///
    /// 设计:
    /// - 拿 <see cref="IChatClient"/>(复用主 chat pipeline,同 model 同 endpoint,省成本)
    /// - 拼 system prompt + 完整对话 → 调 <c>GetResponseAsync</c> 拿摘要文本
    /// - 摘要包成 Assistant role 消息(标注"这是 LLM 生成的总结",不是 user 输入)
    /// - 失败兜底:LLM 抛异常时返原 list,不破坏流程(allow 模型继续对话,下次自动重试压缩)
    ///
    /// 注入点:AgentFactory 装配时挂到 <c>InMemoryChatHistoryProviderOptions.ChatReducer</c>。
    /// </summary>
    public sealed class LlmSummaryChatReducer : IChatReducer
    {
        private readonly IChatClient _client;
        private readonly int _keepLastN;
        private readonly string _summaryPrompt;

        /// <summary>
        /// 构造一个 LLM 摘要 reducer。
        /// </summary>
        /// <param name="client">用于调 LLM 拿摘要的 <see cref="IChatClient"/>。复用主 chat client,同 model 同 endpoint。</param>
        /// <param name="keepLastN">压缩时保留最后多少条原样消息(防 LLM 一次看不到最近对话)。默认 6(约 3 轮 user/assistant 交替)。</param>
        /// <param name="summaryPrompt">system 提示,告诉 LLM 怎么压缩。空 → 用 <see cref="DefaultSummaryPrompt"/>。</param>
        public LlmSummaryChatReducer(IChatClient client, int keepLastN = 6, string? summaryPrompt = null)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            if (keepLastN < 0) throw new ArgumentOutOfRangeException(nameof(keepLastN), "must be >= 0");
            _keepLastN = keepLastN;
            _summaryPrompt = string.IsNullOrEmpty(summaryPrompt) ? DefaultSummaryPrompt : summaryPrompt;
        }

        /// <summary>
        /// 默认 system prompt:让 LLM 提取核心问题 / 已做决策 / 待办 / 关键工具结果。
        /// 中文 —— ClawCode 默认中文交流,prompt 用中文 LLM 看到更顺眼。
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
        /// 消息数 &lt;= keepLastN + 1 时跳过压缩直接返(留至少 1 条 system 给 LLM 看)。
        /// LLM 抛异常时返原 list(不破坏流程)—— /compact 触发时也会看到 "压缩失败" 错误,但下次 SendAsync 还能继续。
        /// </summary>
        public async Task<IEnumerable<ChatMessage>> ReduceAsync(
            IEnumerable<ChatMessage> messages,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(messages);
            var list = messages as IList<ChatMessage> ?? messages.ToList();
            if (list.Count <= _keepLastN + 1) return list;

            // 拆:前面是"待压缩",后面是"保留"
            var splitIdx = list.Count - _keepLastN;
            var toSummarize = list.Take(splitIdx).ToList();
            var preserved = list.Skip(splitIdx).ToList();

            // 拼 LLM 请求:system 提示 + 把 toSummarize 里的所有消息转成"角色: 内容"格式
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
                    return list;   // LLM 返空 → 视为失败,保留原 list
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
                // LLM 抽风/网络断/超时 → 返原 list,不破坏现有 session
                //   下次 SendAsync 触发 BeforeMessagesRetrieval 会再试一次压缩
                return list;
            }
        }

        // 把 ChatMessage[] 转成 LLM 友好的"角色: 内容"格式
        //   跨多条消息也按顺序排,LLM 看到的就是完整对话流
        private static string BuildSummaryRequest(IList<ChatMessage> messages)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("请把以下对话历史压缩成结构化摘要:");
            sb.AppendLine();
            foreach (var m in messages)
            {
                var role = m.Role.Value;  // "system" / "user" / "assistant"
                var text = m.Text ?? "";   // Text 拼所有 TextContent,忽略 FunctionCall/FunctionResult
                if (string.IsNullOrEmpty(text)) continue;
                sb.Append('[').Append(role).Append("]: ").AppendLine(text);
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
