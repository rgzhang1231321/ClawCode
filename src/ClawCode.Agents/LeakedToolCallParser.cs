using ClawCode.Core.Models;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClawCode.Agents
{
    /// <summary>
    /// 解析模型意外泄漏的 <tool_call>&lt;invoke name="X"&gt;...&lt;/invoke&gt;</tool_call> 工具调用格式。
    /// </summary>
    /// <remarks>
    /// 背景:某些模型(MiniMax 等)虽然支持 OpenAI tool_calls 协议,但偶尔会把它内部的 native XML
    /// 格式作为文本流式输出。OpenAI 协议下 MAF 看不到这些 XML 当成工具调用,所以工具不会真正执行。
    ///
    /// 兜底策略:
    ///   1. 从 TextContent 里扫出完整的 <tool_call>...</tool_call> 块
    ///   2. 解析出工具名(name 属性)和参数(子标签 &lt;param&gt;value&lt;/param&gt;)
    ///   3. 从文本中剥离这些块,避免用户看到原始 XML
    ///   4. 产出 AgentStreamChunk.ToolCall 让渲染层显示"[leaked]"标记 —— 让用户知道模型"试图"调用了
    ///   5. 跨 chunk 的半截块用 ref 状态累积,下个 chunk 续上
    ///
    /// 限制:泄漏的调用 MAF 不会执行,LLM 需要下一轮用 OpenAI tool_calls 协议重新调用。
    /// 这里的兜底只是让 UI 不显示脏数据,以及给 LLM 留个视觉提示。
    /// </remarks>
    internal static class LeakedToolCallParser
    {
        // 匹配完整块:<tool_call><invoke name="X">...</invoke></tool_call>
        // 允许 invoke 内的内容跨多行
        // name 属性值可带引号或不带
        private static readonly Regex BlockRegex = new(
            @"<tool_call>\s*<invoke\s+name\s*=\s*""?(?<name>[^""\s>]+)""?\s*>(?<body>.*?)</invoke>\s*</tool_call>",
            RegexOptions.Compiled | RegexOptions.Singleline);

        // 单个参数:<param>value</param>(value 可跨行,可包含 JSON)
        private static readonly Regex ParamRegex = new(
            @"<(?<pname>\w+)>\s*(?<pvalue>.*?)\s*</\k<pname>>",
            RegexOptions.Compiled | RegexOptions.Singleline);

        /// <summary>
        /// 处理一段文本,返回剥掉泄漏块后的纯文本和合成工具调用列表。
        /// pendingTail 是上次未处理完的尾巴(可能半截块),需要在下次调用前续上。
        /// </summary>
        public static (string CleanText, IReadOnlyList<AgentStreamChunk.ToolCall> Calls) Process(
            string input, ref string? pendingTail)
        {
            // 1) 拼接上次的尾巴 + 本次输入
            var combined = pendingTail is null ? input : pendingTail + input;
            pendingTail = null;

            // 2) 找最后一个未闭合的 <tool_call> 位置 —— 之后的内容作为"未完成尾巴"返回
            //    用 LastIndexOf 而不是 Regex,简单可靠
            var lastOpen = combined.LastIndexOf("<tool_call>", StringComparison.Ordinal);
            var lastClose = combined.LastIndexOf("</tool_call>", StringComparison.Ordinal);
            string processPart;
            string trailingPart;
            if (lastOpen > lastClose)
            {
                // 有未闭合的 <tool_call>,只处理 lastOpen 之前的部分
                processPart = combined[..lastOpen];
                trailingPart = combined[lastOpen..];
                // trailingPart 可能含 </tool_call> 在更后面,但为了简单,如果 lastOpen > lastClose 就整段留作尾巴
            }
            else
            {
                processPart = combined;
                trailingPart = string.Empty;
            }

            // 3) 在 processPart 里扫所有完整块
            var calls = new List<AgentStreamChunk.ToolCall>();
            var cleanText = new StringBuilder();
            var lastEnd = 0;
            foreach (Match m in BlockRegex.Matches(processPart))
            {
                // 把块前的纯文本追加
                cleanText.Append(processPart, lastEnd, m.Index - lastEnd);
                lastEnd = m.Index + m.Length;

                var name = m.Groups["name"].Value;
                var body = m.Groups["body"].Value;
                var args = ParseParameters(body);
                var argsJson = JsonSerializer.Serialize(args);
                calls.Add(new AgentStreamChunk.ToolCall(name, argsJson));
            }
            cleanText.Append(processPart, lastEnd, processPart.Length - lastEnd);

            // 4) 残余尾巴(可能含未闭合的 <tool_call> 块)留给下次
            if (trailingPart.Length > 0)
            {
                pendingTail = trailingPart;
            }

            return (cleanText.ToString(), calls);
        }

        // 从 invoke body 里解析所有 <param>value</param> 标签为字典
        //   value 优先尝试 JSON 解析(JSON 对象/数组/字符串/数字/布尔)
        //   解析失败 → 当成原始字符串
        private static Dictionary<string, object?> ParseParameters(string body)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (Match m in ParamRegex.Matches(body))
            {
                var key = m.Groups["pname"].Value;
                var raw = m.Groups["pvalue"].Value;
                if (TryParseJson(raw, out var parsed))
                {
                    result[key] = parsed;
                }
                else
                {
                    result[key] = raw;
                }
            }
            return result;
        }

        private static bool TryParseJson(string raw, out object? value)
        {
            value = null;
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) return false;
            // 只对看起来像 JSON 的尝试解析(开头是 { [ " 数字 - t f n)
            var first = trimmed[0];
            if (first != '{' && first != '[' && first != '"' && first != '-' && !char.IsDigit(first)
                && first != 't' && first != 'f' && first != 'n')
            {
                return false;
            }
            try
            {
                value = JsonDocument.Parse(trimmed).RootElement.Clone();
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}