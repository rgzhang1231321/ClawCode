using ClawCode.Agents;
using ClawCode.Core.Models;

namespace ClawCode.Tests.Agents
{
    /// <summary>
    /// LeakedToolCallParser 测试 —— 覆盖 4 种 wrapper + 跨 chunk 续接 + 多块 + 参数解析。
    /// 背景:某些模型(MiniMax / DeepSeek 等)偶尔把内部 native XML 工具调用当文本流式输出,
    ///   parser 负责剥 wrapper + 抓 invoke 块,合成 AgentStreamChunk.ToolCall 给渲染层。
    /// </summary>
    public class LeakedToolCallParserTests
    {
        // —— 1. MiniMax wrapper ——
        [Fact]
        public void MiniMax格式_剥wrapper后解析出invoke块()
        {
            var input = "<]minimax[><invoke name=\"ReadFile\"><path>\"/tmp/a.txt\"</path></invoke><]minimax[>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("ReadFile", calls[0].ToolName);
            Assert.Contains("/tmp/a.txt", calls[0].ArgumentsJson);
            // wrapper + invoke 块都剥掉,clean 应为空
            Assert.Equal("", clean);
            Assert.Null(pending);
        }

        // —— 2. 通用 wrapper ——
        [Fact]
        public void 通用tool_call_wrapper_被剥掉()
        {
            var input = "前缀文本 <tool_call><invoke name=\"Bash\"><command>\"ls\"</command></invoke></tool_call> 后缀";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("Bash", calls[0].ToolName);
            Assert.Contains("ls", calls[0].ArgumentsJson);
            // wrapper 剥掉、invoke 块剥掉,剩前缀+后缀
            Assert.Contains("前缀文本", clean);
            Assert.Contains("后缀", clean);
            Assert.DoesNotContain("invoke", clean);
        }

        // —— 3. 裸 invoke 块(无 wrapper) ——
        [Fact]
        public void 裸invoke块_无wrapper_也能解析()
        {
            var input = "<invoke name=\"Grep\"><pattern>\"TODO\"</pattern><path>\"src\"</path></invoke>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("Grep", calls[0].ToolName);
            Assert.Contains("TODO", calls[0].ArgumentsJson);
            Assert.Contains("src", calls[0].ArgumentsJson);
            Assert.Equal("", clean);
        }

        // —— 4. 跨 chunk:半截 <invoke 在 chunk1,余下在 chunk2 ——
        [Fact]
        public void 跨chunk_半截invoke块_第二chunk续接()
        {
            string? pending = null;
            // chunk1: 只到 <invoke name="X" 就被切
            var chunk1 = "前面文本 <invoke name=\"X\"";
            var (clean1, calls1) = LeakedToolCallParser.Process(chunk1, ref pending);

            Assert.Empty(calls1);
            // clean1 是 chunk1 减去半截 invoke(因为 lastOpen > lastClose 时,最后一段 <invoke 之后全留作尾巴)
            Assert.Contains("前面文本", clean1);
            Assert.NotNull(pending);

            // chunk2: 续上 rest
            var chunk2 = "><path>\"p\"</path></invoke> 后面文本";
            var (clean2, calls2) = LeakedToolCallParser.Process(chunk2, ref pending);

            Assert.Single(calls2);
            Assert.Equal("X", calls2[0].ToolName);
            Assert.Contains("\"p\"", calls2[0].ArgumentsJson);
            Assert.Contains("后面文本", clean2);
            Assert.Null(pending);
        }

        // —— 5. 多块同 chunk ——
        [Fact]
        public void 同chunk多个invoke块_都解析()
        {
            var input = "<invoke name=\"A\"><x>1</x></invoke> 中间 <invoke name=\"B\"><y>2</y></invoke>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Equal(2, calls.Count);
            Assert.Equal("A", calls[0].ToolName);
            Assert.Equal("B", calls[1].ToolName);
            Assert.Contains("1", calls[0].ArgumentsJson);
            Assert.Contains("2", calls[1].ArgumentsJson);
            Assert.Contains("中间", clean);
        }

        // —— 6. JSON 参数解析 ——
        [Fact]
        public void JSON对象参数_被反序列化()
        {
            var input = "<invoke name=\"WriteFile\"><path>\"a.cs\"</path><content>{\"key\":\"value\",\"n\":42}</content></invoke>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("WriteFile", calls[0].ToolName);
            // content 是个 JSON 对象,反序列化后应保留 key/n 字段
            Assert.Contains("key", calls[0].ArgumentsJson);
            Assert.Contains("value", calls[0].ArgumentsJson);
            Assert.Contains("42", calls[0].ArgumentsJson);
        }

        // —— 7. 普通文本(无任何 wrapper / invoke)—— 应原样返回,无 calls ——
        [Fact]
        public void 普通文本_无泄漏_原样返回()
        {
            var input = "这是普通文本,没有任何工具调用。tool_call 字样也不该被误识别。";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Empty(calls);
            // 已知 wrapper 只剥带角括号的 <tool_call> / </tool_call>,
            //   裸 "tool_call" 字符串保留(避免误伤自然文本)
            Assert.Contains("tool_call", clean);
            Assert.Contains("这是普通文本", clean);
            Assert.Null(pending);
        }

        // —— 8. MiniMax wrapper 含正文文本 + 块 ——
        [Fact]
        public void MiniMax_wrapper_含正文_只剥invoke块()
        {
            var input = "用户问:你好。<]minimax[><invoke name=\"Reply\"><msg>\"hi\"</msg></invoke><]minimax[> 我回应了。";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("Reply", calls[0].ToolName);
            Assert.Contains("hi", calls[0].ArgumentsJson);
            // 正文 + 后续文本保留,wrapper + invoke 块剥掉
            Assert.Contains("用户问:你好。", clean);
            Assert.Contains("我回应了。", clean);
            Assert.Null(pending);
        }

        // —— 9. 参数值是纯字符串(非 JSON)——
        [Fact]
        public void 参数值是非JSON字符串_保留为原始字符串()
        {
            // "hello" 不是合法 JSON(没引号也没括号),parser 应该当原始字符串保留
            var input = "<invoke name=\"Echo\"><text>hello</text></invoke>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("Echo", calls[0].ToolName);
            // hello 在 JSON 里被序列化为 "hello"(JSON 字符串带引号)
            Assert.Contains("hello", calls[0].ArgumentsJson);
        }

        // —— 10. 空 / null 输入 ——
        [Fact]
        public void 空字符串_无calls_无pending()
        {
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process("", ref pending);

            Assert.Empty(calls);
            Assert.Equal("", clean);
            Assert.Null(pending);
        }

        // —— 11. miniMax-M3 实测的 ][ 分隔符:每个 </param> 后跟 "][",需要被剥掉 ——
        [Fact]
        public void miniMax格式_带字段分隔符_能正常解析()
        {
            // 真实 miniMax-M3 输出形如:
            //   <invoke name="ReadFile"><path>D:\\code\\ClawCode\\x.cs</path>][<timeout>30</timeout>][</invoke>
            // 我们的 BlockRegex 抓整个 invoke 块,StripWrappers 把 ][ 剥掉,ParamRegex 拿到干净的 value
            var input = "<invoke name=\"ReadFile\"><path>\"D:\\\\code\\\\ClawCode\\\\x.cs\"</path>][<timeout>30</timeout>][</invoke>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("ReadFile", calls[0].ToolName);
            // path 和 timeout 都应被解析,值里不应有 ][ 残留
            Assert.Contains("path", calls[0].ArgumentsJson);
            Assert.Contains("D:\\\\code\\\\ClawCode\\\\x.cs", calls[0].ArgumentsJson);
            Assert.Contains("timeout", calls[0].ArgumentsJson);
            Assert.Contains("30", calls[0].ArgumentsJson);
            Assert.DoesNotContain("][", calls[0].ArgumentsJson);
            Assert.Equal("", clean);
        }

        // —— 12. 含 ][ 但不是工具调用:裸文本里的 ][ 也应被剥(模型/历史日志污染场景)——
        [Fact]
        public void 含裸分隔符的文本_被剥掉()
        {
            var input = "前面有段话 ][ 中间还有 ][ 结束。";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Empty(calls);
            // ][ 被剥掉(虽不是工具调用格式,但属于 KnownWrappers)
            Assert.DoesNotContain("][", clean);
            Assert.Contains("前面有段话", clean);
            Assert.Contains("结束。", clean);
        }

        // —— 13. PascalCase 标签 + JSON body:实测 MiniMax-M3 retry 后的兜底格式 ——
        [Fact]
        public void PascalCase标签_JSON对象_解析为ToolCall()
        {
            // 真实 dump (leak-20260706-033013-903.txt L391) 片段
            var input = "继续读:<tool_call><ReadFile>{\"path\":\"D:\\\\code\\\\ClawCode\\\\x.cs\"}</ReadFile></tool_call> 后面文本";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("ReadFile", calls[0].ToolName);
            Assert.Contains("path", calls[0].ArgumentsJson);
            Assert.Contains("x.cs", calls[0].ArgumentsJson);
            // wrapper + 块都被剥,只剩前后纯文本
            Assert.Contains("继续读:", clean);
            Assert.Contains("后面文本", clean);
            Assert.Null(pending);
        }

        // —— 14. PascalCase 标签无 wrapper(裸格式) ——
        [Fact]
        public void PascalCase标签_裸格式_也能解析()
        {
            var input = "前缀<Bash>{\"command\":\"ls\"}</Bash>后缀";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("Bash", calls[0].ToolName);
            Assert.Contains("ls", calls[0].ArgumentsJson);
            Assert.Contains("前缀", clean);
            Assert.Contains("后缀", clean);
        }

        // —— 15. 多个 PascalCase 标签同 chunk ——
        [Fact]
        public void 同chunk多个PascalCase块_都解析()
        {
            var input = "<ReadFile>{\"path\":\"/a\"}</ReadFile> 中间 <WriteFile>{\"path\":\"/b\",\"content\":\"x\"}</WriteFile>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Equal(2, calls.Count);
            Assert.Equal("ReadFile", calls[0].ToolName);
            Assert.Equal("WriteFile", calls[1].ToolName);
            Assert.Contains("/a", calls[0].ArgumentsJson);
            Assert.Contains("/b", calls[1].ArgumentsJson);
            Assert.Contains("x", calls[1].ArgumentsJson);
            Assert.Contains("中间", clean);
        }

        // —— 16. 小写 HTML 标签不被误识(<p>/<div> 等)——
        [Fact]
        public void 小写HTML标签_不解析为ToolCall()
        {
            // <p> 是小写 —— 我们的 TagJsonBlockRegex 强制 PascalCase,不应匹配
            // 同样的 <div><span> 等也都不该被误识
            var input = "<p>这是段落</p><div>这是div</div>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Empty(calls);
            // 原文未被剥掉(没匹配,等于原样)
            Assert.Contains("这是段落", clean);
            Assert.Contains("这是div", clean);
        }

        // —— 17. PascalCase 标签 + 非 JSON body → 不匹配(必须 JSON 对象)——
        [Fact]
        public void PascalCase标签_非JSONbody_不匹配()
        {
            // body 不是合法 JSON,且不是 { ... } 形态 → TagJsonBlockRegex 不匹配
            // 这是有意设计:如果 body 不是 JSON 对象,无法用反向引用定位闭标签,
            // 所以正则强制 body 必须是 {...} 形态 —— 跟 <invoke> 的 <param>...</param> 不同
            var input = "<Tool>plain text not json</Tool>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Empty(calls);
            // 原文未被剥掉(没匹配,等于原样)
            Assert.Contains("plain text not json", clean);
        }

        // —— 18. PascalCase 标签 + JSON body 但不是对象(数组)—— _raw fallback ——
        [Fact]
        public void PascalCase标签_JSON数组body_作为_raw保留()
        {
            // body 是 JSON 数组 [1,2,3] —— TagJsonBlockRegex 强制 { ... } 形态,所以
            // 实际根本不会匹配,这里验证兜底:即使 body 是数组格式(理论外),
            // 不会因数组形态就当成对象塞 args(避免 LLM 拿到错位 schema)
            var input = "<Tool>[1,2,3]</Tool>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            // TagJsonBlockRegex 的 body 形态是 \{...\},所以 [1,2,3] 不会匹配
            Assert.Empty(calls);
            Assert.Contains("[1,2,3]", clean);
        }

        // —— 19. <invoke> 块和 PascalCase 块同 chunk 共存,两组都解析 ——
        [Fact]
        public void invoke和PascalCase混合_两组都解析()
        {
            var input = "<invoke name=\"ReadFile\"><path>\"/a\"</path></invoke> 中间 <Bash>{\"command\":\"ls\"}</Bash>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Equal(2, calls.Count);
            Assert.Equal("ReadFile", calls[0].ToolName);
            Assert.Equal("Bash", calls[1].ToolName);
            Assert.Contains("/a", calls[0].ArgumentsJson);
            Assert.Contains("ls", calls[1].ArgumentsJson);
            Assert.Contains("中间", clean);
        }

        // —— 20. Doubao legacy: <function_calls>...</function_calls> 包 <invoke> ——
        [Fact]
        public void Doubao_legacy_function_calls_wrapper_剥掉并解析()
        {
            var input = "<function_calls><invoke name=\"ReadFile\"><path>\"/a\"</path></invoke></function_calls>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("ReadFile", calls[0].ToolName);
            Assert.Contains("/a", calls[0].ArgumentsJson);
            Assert.DoesNotContain("function_calls", clean);
            Assert.Null(pending);
        }

        // —— 21. Qwen: <tools> 和 <tool_response> 都剥,内层 invoke 解析,result 保留 ——
        [Fact]
        public void Qwen_tools和tool_response_wrapper_都剥掉()
        {
            var input = "<tools><invoke name=\"Bash\"><command>\"ls\"</command></invoke></tools><tool_response>ok</tool_response>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("Bash", calls[0].ToolName);
            Assert.DoesNotContain("<tools>", clean);
            Assert.DoesNotContain("</tools>", clean);
            Assert.DoesNotContain("<tool_response>", clean);
            Assert.DoesNotContain("</tool_response>", clean);
            // "ok" 作为 tool_response 的 body,剥 wrapper 后保留
            Assert.Contains("ok", clean);
            Assert.Null(pending);
        }

        // —— 22. DeepSeek V3 singular: <｜tool▁call▁begin｜> 单数版本 ——
        [Fact]
        public void DeepSeekV3_singular单数call_wrapper_剥掉()
        {
            var input = "<｜tool▁call▁begin｜><invoke name=\"Grep\"><pattern>\"x\"</pattern></invoke><｜tool▁call▁end｜>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("Grep", calls[0].ToolName);
            Assert.Contains("x", calls[0].ArgumentsJson);
            Assert.DoesNotContain("tool▁call▁begin", clean);
            Assert.DoesNotContain("tool▁call▁end", clean);
            Assert.Null(pending);
        }

        // —— 23. DeepSeek V3 result channel: <｜tool▁outputs▁begin｜>..<｜tool▁outputs▁end｜> ——
        //   没有内层 invoke(结果是 tool 输出的回执,不是新的 tool call),只剥 wrapper
        [Fact]
        public void DeepSeekV3_outputs_result_wrapper_剥掉()
        {
            var input = "<｜tool▁outputs▁begin｜>这是工具结果<｜tool▁outputs▁end｜>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Empty(calls);
            Assert.DoesNotContain("tool▁outputs▁begin", clean);
            Assert.DoesNotContain("tool▁outputs▁end", clean);
            Assert.Contains("这是工具结果", clean);
            Assert.Null(pending);
        }

        // —— 24. Kimi K2 双层 wrapper: section 外层 + call 内层,中间包 invoke ——
        [Fact]
        public void KimiK2_双层wrapper_剥掉并解析()
        {
            var input = "<|tool_calls_section_begin|><|tool_call_begin|><invoke name=\"WriteFile\"><path>\"/b\"</path></invoke><|tool_call_end|><|tool_calls_section_end|>";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("WriteFile", calls[0].ToolName);
            Assert.Contains("/b", calls[0].ArgumentsJson);
            Assert.DoesNotContain("tool_calls_section_begin", clean);
            Assert.DoesNotContain("tool_call_begin", clean);
            Assert.DoesNotContain("tool_call_end", clean);
            Assert.DoesNotContain("tool_calls_section_end", clean);
            Assert.Null(pending);
        }

        // —— 25. Mistral: [TOOL_CALLS] 方括号 wrapper,包 <invoke> ——
        [Fact]
        public void Mistral方括号wrapper_剥掉并解析()
        {
            var input = "[TOOL_CALLS]<invoke name=\"Echo\"><text>\"hi\"</text></invoke>[/TOOL_CALLS]";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Single(calls);
            Assert.Equal("Echo", calls[0].ToolName);
            Assert.Contains("hi", calls[0].ArgumentsJson);
            Assert.DoesNotContain("[TOOL_CALLS]", clean);
            Assert.DoesNotContain("[/TOOL_CALLS]", clean);
            Assert.Null(pending);
        }

        // —— 26. GLM-4 + Llama 3.1 单边 wrapper: 出现就剥,不要求闭标签 ——
        [Fact]
        public void GLM4和Llama3_1_单边wrapper_被剥()
        {
            // 混一段 GLM-4 observation + Llama 3.1 python_tag + 普通正文
            var input = "前面 <|observation|> 中间结果 <|python_tag|> 后面的代码";
            string? pending = null;
            var (clean, calls) = LeakedToolCallParser.Process(input, ref pending);

            Assert.Empty(calls);
            Assert.DoesNotContain("<|observation|>", clean);
            Assert.DoesNotContain("<|python_tag|>", clean);
            // 正文保留
            Assert.Contains("前面", clean);
            Assert.Contains("中间结果", clean);
            Assert.Contains("后面的代码", clean);
            Assert.Null(pending);
        }
    }
}
