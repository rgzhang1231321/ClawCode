using ClawCode.Core.Models;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClawCode.Agents
{
    /// <summary>
    /// 解析模型意外泄漏的 native 工具调用格式。不同模型有不同的"信封":
    ///   MiniMax-M3 : <]minimax[>...<invoke name="X">...</invoke>...<]minimax[>
    ///               或 <tool_call>...<invoke name="X">...</invoke>...</tool_call>
    ///               或 <]minimax[>...<ToolName>{"k":"v"}</ToolName>...<]minimax[>  (兜底 fallback)
    ///   DeepSeek   : <｜tool▁calls▁begin｜>...<invoke>...</invoke>...<｜tool▁calls▁end｜>
    ///   通用兼容层 : <tool_call>...<invoke>...</invoke>...</tool_call>
    ///   裸格式     : <invoke>...</invoke>(无 wrapper,fallback)
    ///   PascalCase 标签: <ToolName>{"k":"v"}</ToolName>(无 wrapper,fallback)
    /// </summary>
    /// <remarks>
    /// 【设计契约 —— 文本协议无执行权】
    /// 本类的输出**只用于渲染和错误反馈**,**绝不用于执行**。
    /// 模型把工具调用写在文本里(无论 <invoke> / <tool_call> / 裸 JSON / PascalCase 标签),
    /// 只是一种"格式泄漏" —— MAF 不会从 TextContent 里读这些当 tool call,工具不会被调用,
    /// 本类解析出来的"name + args"也不会被传给工具实现。
    ///
    /// 解析结果的两个用途:
    ///   1. 渲染层:合成 AgentStreamChunk.ToolCall + ToolResult("[Format Error]"),让用户看到
    ///      "LLM 试图调工具但格式错",聊天气泡不空。
    ///   2. 反馈层:ClawCode.SendAsync 末尾注入一条 system message,让 LLM 下一轮用
    ///      OpenAI tool_calls 协议重新发同一调用。
    ///
    /// 背景:某些模型虽然支持 OpenAI tool_calls 协议,但偶尔会把它内部 native XML
    /// 格式作为文本流式输出。OpenAI 协议下 MAF 看不到这些 XML 当成工具调用,所以工具不会真正执行。
    ///
    /// 兜底策略:
    ///   1. 预处理:剥掉已知 wrapper 标记(<]minimax[> / <tool_call> 等),只留 <invoke> 块
    ///   2. 找所有完整 <invoke name="X">...</invoke> 块,解析出工具名 + 参数
    ///   2b. 找所有完整 <ToolName>{...}</ToolName> 块 —— 真实 dump (2026-07-06) 观察到
    ///       MiniMax-M3 在被 retry 反馈后,放弃 <invoke> 改用 <ToolName>{"k":"v"}</ToolName>
    ///       兜底格式,这个 pattern 也必须能识别
    ///   3. 从文本中剥离这些块,避免用户看到原始 XML
    ///   4. 产出 AgentStreamChunk.ToolCall 让渲染层显示"[leaked]"标记
    ///   5. 跨 chunk 的半截块用 ref 状态累积,下个 chunk 续上
    ///
    /// 限制(再次强调):泄漏的调用 MAF 不会执行,本类解析出的工具名/参数也**绝不用于执行**。
    /// 调用方(ClawCode.cs)在 yield ToolCall 后会合成一条 [Format Error] ToolResult,
    /// 把"格式错误"反馈给用户/LLM,引导下一轮用 OpenAI tool_calls 协议重发。
    /// </remarks>
    internal static class LeakedToolCallParser
    {
        // 匹配 <invoke name="X">...</invoke> 块(wrapper 已在预处理阶段剥掉)
        //   name 属性值可带引号或不带
        //   body 跨多行,可包含 <param>value</param> 形式的参数
        //   Singleline 让 . 匹配换行,适配多行 body
        private static readonly Regex BlockRegex = new(
            @"<invoke\s+name\s*=\s*""?(?<name>[^""\s>]+)""?\s*>(?<body>.*?)</invoke>",
            RegexOptions.Compiled | RegexOptions.Singleline);

        // 匹配 <ToolName>{"k":"v"}</ToolName> 块(PascalCase 标签 + JSON body)
        //   实测 dump (leak-20260706-033013-903.txt L391) — MiniMax-M3 在 retry 后
        //   放弃 <invoke> 改用这个 PascalCase 标签兜底格式,把参数作为 JSON 对象
        //   直接放在标签 body 里(不再嵌套 <param> 标签)。
        //   标签名只允许 PascalCase / camelCase 标识符字符([A-Za-z][A-Za-z0-9_]*),
        //   第一个字符必须是大写字母,排除小写 HTML 标签(<p>/<div> 等)误伤。
        //   body 必须是 JSON 对象({...}) —— 以 { 开头,以 } 结尾,允许内部嵌套。
        //   闭标签用反向引用 \k<name> 锁定,避免 "<ReadFile>...</Foo>" 这种错位匹配。
        //   配合 StripWrappers 剥 ][ / wrapper 之后,JSON 里的 ][ 也被吞掉,可能破 JSON
        //   结构 —— TryParseJson 在 ParseJsonBody 里负责最终 JSON 合法性校验。
        private static readonly Regex TagJsonBlockRegex = new(
            @"<(?<name>[A-Z][A-Za-z0-9_]*)\s*>(?<body>\{[^{}]*(?:\{[^{}]*\}[^{}]*)*\})</\k<name>>",
            RegexOptions.Compiled | RegexOptions.Singleline);

        // 单个参数:<param>value</param>(value 可跨行,可包含 JSON)
        private static readonly Regex ParamRegex = new(
            @"<(?<pname>\w+)>\s*(?<pvalue>.*?)\s*</\k<pname>>",
            RegexOptions.Compiled | RegexOptions.Singleline);

        // 已知的 wrapper 标记 —— 预处理阶段全剥掉,只留 <invoke> 块
        //   原则:每个 token 必须足够"特殊" —— 自然文本里不会出现,避免误伤正文
        //   加新模型时:取一段真实输出 hex-dump 出 token,塞这里(必须 byte-for-byte 一致)
        //   单边 wrapper(<|observation|> / <|python_tag|>)无需闭标签 —— StripWrappers 是
        //   substring Replace,出现就剥。
        private static readonly string[] KnownWrappers =
        {
            // —— MiniMax-M3 (实测 dump)——
            // Anthropic 协议下的 MiniMax 私有信封
            "<]minimax[>",
            // miniMax-M3 实测:模型把 <invoke>...<param>value</param>...</invoke> 写成
            //   <invoke name="X"><param>value</param>][<param2>value2</param2>][</invoke>
            // 即每个 </param> 后都加 "][" 作为字段分隔符,导致 separator 跟参数值粘在一起被抓进去
            // 裸 "][" 在自然中英日韩文本里都极罕见(没有这种标点),剥掉可接受
            "][",

            // —— DeepSeek R1/V3 (Unicode 私有区字符 + 全角竖线)——
            // R1/V3 用复数 "calls"
            "<｜tool▁calls▁begin｜>",
            "<｜tool▁calls▁end｜>",
            // V3 新版用单数 "call" + 内部分隔符
            "<｜tool▁call▁begin｜>",
            "<｜tool▁call▁end｜>",
            "<｜tool▁sep｜>",
            // V3 result 通道
            "<｜tool▁outputs▁begin｜>",
            "<｜tool▁outputs▁end｜>",

            // —— 通用 OpenAI 兼容层 (Qwen / Hermes / NousResearch 等)——
            //   角括号 wrapper,自然文本不会写
            "<tool_call>",
            "</tool_call>",
            // Qwen2.5/3 工具定义 / 结果(实测走 <tool_call> 但有时也裸用 <tools>)
            "<tools>",
            "</tools>",
            "<tool_response>",
            "</tool_response>",

            // —— Kimi K2 (Moonshot)——
            // 外层 section + 内层 call + argument marker(都是 <|...|> 半角竖线)
            "<|tool_calls_section_begin|>",
            "<|tool_calls_section_end|>",
            "<|tool_call_begin|>",
            "<|tool_call_end|>",
            "<|tool_call_argument_begin|>",

            // —— Mistral (v0.3 系列)——
            // 方括号 + 全大写下划线 —— 自然 CJK/EN/code 里都不会以这种形态出现
            "[TOOL_CALLS]",
            "[/TOOL_CALLS]",
            "[TOOL_RES]",
            "[/TOOL_RES]",
            "[AVAILABLE_TOOLS]",
            "[/AVAILABLE_TOOLS]",

            // —— GLM-4 (Zhipu)——
            // 单边 observation 标记,只剥一次,不影响后续正文
            "<|observation|>",

            // —— Llama 3.1 ——
            // 单边 prefix-only,args 流到 <|eom_id|> 之前都会被剥离
            "<|python_tag|>",

            // —— Doubao legacy (旧 ByteDance)——
            "<function_calls>",
            "</function_calls>",
        };

        /// <summary>
        /// 剥掉已知 wrapper。空 / 长度 0 短路;否则用 StringBuilder 累积(避免长输入时 N 次 Replace 产生 N 个中间串)。
        /// 顺序:wrapper 数组顺序无关(都是 Replace 到空串),但每个 token 必须跟 LLM 真实输出 byte-for-byte 一致。
        /// </summary>
        private static string StripWrappers(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var sb = new StringBuilder(text);
            foreach (var w in KnownWrappers)
            {
                sb.Replace(w, string.Empty);
            }
            return sb.ToString();
        }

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

            // 2) 预处理:剥掉已知 wrapper(剥完只可能剩 <invoke>...</invoke> 块/或不完整尾巴)
            var stripped = StripWrappers(combined);

            // 3) 找最后一个未闭合的块位置 —— 之后的内容作为"未完成尾巴"返回
            //    wrapper 已剥,这里认两种开标签:
            //    a) <invoke ...>(旧 pattern,带 name 属性的 invoke 块)
            //    b) <TagName>(PascalCase,新 pattern,JSON body)
            //    找最晚出现的那个开标签位置,如果它在所有闭标签之后,说明块未完,留尾巴
            //    用 LastIndexOf 而不是 Regex,简单可靠
            var lastInvokeOpen = stripped.LastIndexOf("<invoke", StringComparison.Ordinal);
            var lastTagOpen = LastPascalTagOpen(stripped);
            var lastOpen = Math.Max(lastInvokeOpen, lastTagOpen);
            var lastClose = Math.Max(
                stripped.LastIndexOf("</invoke>", StringComparison.Ordinal),
                stripped.LastIndexOf("</", StringComparison.Ordinal));
            string processPart;
            string trailingPart;
            if (lastOpen > lastClose)
            {
                // 有未闭合的块,只处理 lastOpen 之前的部分
                processPart = stripped[..lastOpen];
                trailingPart = stripped[lastOpen..];
            }
            else
            {
                processPart = stripped;
                trailingPart = string.Empty;
            }

            // 4) 在 processPart 里扫所有完整块 —— 两个 pattern 都要扫,合并结果
            //   4a) <invoke name="X">...</invoke>(旧 pattern,多数模型用这个)
            //   4b) <ToolName>{"k":"v"}</ToolName>(新 pattern,MiniMax-M3 retry 后兜底用)
            //   实现:用 char[] masked 数组记录"哪些位置被剥离",默认全 ' ' 占位;
            //   命中区间则覆盖为原字符(反向语义)。
            //   这样的好处:StripMasked 直接 append 命中区间外的字符,
            //   避免 spaces/原字符混淆(用 ' ' 哨兵会让原文里的空格被误剥)。
            var calls = new List<AgentStreamChunk.ToolCall>();
            var masked = new char[processPart.Length];
            CollectInvokeMatches(processPart, BlockRegex, calls, masked);
            CollectTagJsonMatches(processPart, TagJsonBlockRegex, calls, masked);
            var cleanText = StripMasked(processPart, masked);

            // 5) 残余尾巴(可能含未闭合的 <invoke 块)留给下次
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

        // 扫 <invoke name="X">...</invoke> 块 → 合成 ToolCall + 同步把命中区间掩码
        //   body 走 ParseParameters(支持 <param>value</param> 嵌套)
        //   argsJson 走 JsonSerializer.Serialize(空 dict 序列化为 {},保留 ToolCall chunk 形态)
        //   masked 数组:位置 i == 1 表示 processPart[i] 在某个 match 范围内,应被剥掉
        private static void CollectInvokeMatches(
            string processPart, Regex regex,
            List<AgentStreamChunk.ToolCall> calls, char[] masked)
        {
            foreach (Match m in regex.Matches(processPart))
            {
                var name = m.Groups["name"].Value;
                var body = m.Groups["body"].Value;
                var args = ParseParameters(body);
                calls.Add(new AgentStreamChunk.ToolCall(name, JsonSerializer.Serialize(args, ClawCode.s_argsJsonOpts)));
                MarkRange(masked, m.Index, m.Length);
            }
        }

        // 扫 <ToolName>{...}</ToolName> 块 → 合成 ToolCall + 同步把命中区间掩码
        //   body 是 JSON 对象字符串(已由 TagJsonBlockRegex 强制 { ... } 形态),
        //   优先 JsonDocument.Parse 反序列化成 Dictionary<string, object?>
        //   解析失败 → 整体作为 _raw 字段塞 dict(避免漏掉)
        //   命名约定:_raw 字段名是项目内部 sentinel,LLM 看到 ToolCall chunk 时能从 argsJson 一眼看出"参数没解析开"
        private static void CollectTagJsonMatches(
            string processPart, Regex regex,
            List<AgentStreamChunk.ToolCall> calls, char[] masked)
        {
            foreach (Match m in regex.Matches(processPart))
            {
                var name = m.Groups["name"].Value;
                var body = m.Groups["body"].Value;
                Dictionary<string, object?> args;
                if (TryParseJson(body, out var parsed) && parsed is JsonElement je && je.ValueKind == JsonValueKind.Object)
                {
                    args = JsonElementToDict(je);
                }
                else
                {
                    // JSON 解析失败(可能 StripWrappers 把 ][ 剥掉破了结构)→ 整段作为 _raw 保留
                    args = new Dictionary<string, object?> { ["_raw"] = body };
                }
                calls.Add(new AgentStreamChunk.ToolCall(name, JsonSerializer.Serialize(args, ClawCode.s_argsJsonOpts)));
                MarkRange(masked, m.Index, m.Length);
            }
        }

        // 把 masked[start..start+len) 区间标记为 1(命中)
        //   char[] 默认 0 (C# char 数组初始化为零);只要标记成 'M' 即视为命中,
        //   跟 processPart 里可能出现的任何字符都不冲突
        private static void MarkRange(char[] masked, int start, int len)
        {
            for (var i = start; i < start + len; i++) masked[i] = 'M';
        }

        // 从 processPart 取出 masked 中未命中(0)的字符 → 纯文本
        //   masked[i] == 0 → 保留 processPart[i]
        //   masked[i] != 0 → 跳过(在某个 match 范围内,被剥掉)
        private static string StripMasked(string processPart, char[] masked)
        {
            var sb = new StringBuilder(processPart.Length);
            for (var i = 0; i < processPart.Length; i++)
            {
                if (masked[i] == 0) sb.Append(processPart[i]);
            }
            return sb.ToString();
        }

        // JsonElement (Object) → Dictionary<string, object?>
        //   嵌套 Object 递归转 Dict,Array 转 List,Primitive 直接 Clone 出去
        //   ToolCall chunk 的 argsJson 是 JsonSerializer.Serialize 的产物,
        //   这里的返回值会被立即序列化成 JSON 字符串,故 primitive 走 Clone 即可
        private static Dictionary<string, object?> JsonElementToDict(JsonElement el)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in el.EnumerateObject())
            {
                result[prop.Name] = ConvertJsonValue(prop.Value);
            }
            return result;
        }

        private static object? ConvertJsonValue(JsonElement el) => el.ValueKind switch
        {
            JsonValueKind.Object => JsonElementToDict(el),
            JsonValueKind.Array => EnumerateArray(el),
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => el.Clone(),
        };

        private static List<object?> EnumerateArray(JsonElement el)
        {
            var list = new List<object?>();
            foreach (var item in el.EnumerateArray())
            {
                list.Add(ConvertJsonValue(item));
            }
            return list;
        }

        // 找 stripped 里最后一个 PascalCase 开标签 "<TagName>" 的位置
        //   TagJsonBlockRegex 的开标签形态:大写字母开头 + 标识符字符 + 可选空白 + '>'
        //   这里手写线性扫描(不用 Regex.LastIndexOf)避免正则编译开销
        //   找不到返回 -1(让 caller 走 lastInvokeOpen 兜底)
        private static int LastPascalTagOpen(string s)
        {
            var best = -1;
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] != '<' || i + 1 >= s.Length) continue;
                var c = s[i + 1];
                if (c < 'A' || c > 'Z') continue;
                // 匹配 <TagName[whitespace]*> —— 标签名到第一个空白或 '>' 为止
                var j = i + 1;
                while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
                // 跳空白
                while (j < s.Length && s[j] == ' ') j++;
                if (j < s.Length && s[j] == '>') best = i;
            }
            return best;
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