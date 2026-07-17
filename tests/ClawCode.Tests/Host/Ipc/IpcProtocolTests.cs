using ClawCode.Host.Ipc;
using System.Text.Json;
using Xunit;

namespace ClawCode.Tests.Host.Ipc
{
    /// <summary>
    /// Phase 3:IPC 协议 DTO 编解码测试。
    /// 覆盖 docs/ipc-protocol.md §3 的 11 个请求类型 + §4 的事件类型。
    /// </summary>
    public class IpcProtocolTests
    {
        // ============================================================
        // 请求类型 round-trip
        // ============================================================

        [Fact]
        public void HelloRequest_序列化_反序列化_保持字段()
        {
            IpcRequest req = new HelloRequest(
                Id: "req-hello-1",
                ProtocolVersion: 1,
                ClientVersion: "0.1.0",
                ClientCapabilities: null);
            var json = JsonSerializer.Serialize(req, GetOptions());
            var parsed = JsonSerializer.Deserialize<IpcRequest>(json, GetOptions());
            Assert.NotNull(parsed);
            var asHello = Assert.IsType<HelloRequest>(parsed);
            Assert.Equal("req-hello-1", asHello.Id);
            Assert.Equal(1, asHello.ProtocolVersion);
            Assert.Equal("0.1.0", asHello.ClientVersion);
        }

        [Fact]
        public void SendRequest_序列化_反序列化_保持字段()
        {
            IpcRequest req = new SendRequest(
                Id: "req-send-1",
                Message: "帮我加一个 IPC 协议文档",
                Context: new SendContext("d:\\code\\ClawCode\\docs\\ipc-protocol.md", "markdown", ""));
            var json = JsonSerializer.Serialize(req, GetOptions());
            var parsed = JsonSerializer.Deserialize<IpcRequest>(json, GetOptions());
            var asSend = Assert.IsType<SendRequest>(parsed);
            Assert.Equal("req-send-1", asSend.Id);
            Assert.Equal("帮我加一个 IPC 协议文档", asSend.Message);
            Assert.NotNull(asSend.Context);
            Assert.Equal("markdown", asSend.Context!.LanguageId);
        }

        [Theory]
        [InlineData("req-1", "hello")]
        [InlineData("req-2", "send")]
        [InlineData("req-3", "cancel")]
        [InlineData("req-4", "reset")]
        [InlineData("req-5", "approve")]
        [InlineData("req-6", "save")]
        [InlineData("req-7", "resume")]
        [InlineData("req-8", "list_sessions")]
        [InlineData("req-9", "checkpoint")]
        [InlineData("req-10", "compact")]
        [InlineData("req-11", "shutdown")]
        public void 各类型请求_type字段正确(string id, string expectedType)
        {
            IpcRequest req = expectedType switch
            {
                "hello" => new HelloRequest(id, 1, "0.1.0"),
                "send" => new SendRequest(id, "hi"),
                "cancel" => new CancelRequest(id),
                "reset" => new ResetRequest(id),
                "approve" => new ApproveRequest(id, "rid", "approve", "once"),
                "save" => new SaveRequest(id, "my-session"),
                "resume" => new ResumeRequest(id, "my-session"),
                "list_sessions" => new ListSessionsRequest(id),
                "checkpoint" => new CheckpointRequest(id),
                "compact" => new CompactRequest(id),
                "shutdown" => new ShutdownRequest(id),
                _ => throw new System.ArgumentException(expectedType),
            };
            // 用 base 类型序列化 -- JsonPolymorphism 才会写 discriminator
            var json = JsonSerializer.Serialize<IpcRequest>(req, GetOptions());
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(expectedType, doc.RootElement.GetProperty("type").GetString());
            Assert.Equal(id, doc.RootElement.GetProperty("id").GetString());
        }

        // ============================================================
        // 事件类型 round-trip
        // ============================================================

        [Fact]
        public void HelloAckEvent_序列化_反序列化_保持字段()
        {
            IpcEvent evt = new HelloAckEvent(
                ProtocolVersion: 1,
                CliVersion: "0.1.0",
                AgentConfigSnapshot: new AgentConfigSnapshot(
                    Model: "gpt-4o",
                    Endpoint: "https://api.openai.com/v1",
                    WorkspaceRoot: "d:\\code\\ClawCode",
                    McpServers: new[] { "filesystem" },
                    Skills: new[] { "coding-best-practices" },
                    Summarization: "llm",
                    MaxTokenCompact: 8000,
                    HasApiKey: true),
                Capabilities: null);
            var json = JsonSerializer.Serialize(evt, GetOptions());
            var parsed = JsonSerializer.Deserialize<IpcEvent>(json, GetOptions());
            var asHello = Assert.IsType<HelloAckEvent>(parsed);
            Assert.Equal(1, asHello.ProtocolVersion);
            Assert.Equal("gpt-4o", asHello.AgentConfigSnapshot.Model);
            Assert.True(asHello.AgentConfigSnapshot.HasApiKey);
        }

        [Fact]
        public void ChunkEvent_text_只含content字段()
        {
            IpcEvent evt = new ChunkEvent(IpcChunkKinds.Text, Content: "hello");
            var json = JsonSerializer.Serialize(evt, GetOptions());
            // 验证不发送 Source / ArgsJson / ToolName 等其他字段
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("chunk", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal("text", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal("hello", doc.RootElement.GetProperty("content").GetString());
            // text 不应该带 toolName / argumentsJson
            Assert.False(doc.RootElement.TryGetProperty("toolName", out _));
        }

        [Fact]
        public void ChunkEvent_input_request_包含options_不包含Source字段()
        {
            IpcEvent evt = new ChunkEvent(
                IpcChunkKinds.InputRequest,
                RequestId: "af-req-7f3a2b",
                ToolName: "BashTool",
                ArgsJson: "{\"command\":\"rm -rf node_modules\"}",
                Options: IpcInputRequestOptions.All);
            var json = JsonSerializer.Serialize(evt, GetOptions());
            using var doc = JsonDocument.Parse(json);
            // 关键断言:wire 上没有 source 字段(D2)
            Assert.False(doc.RootElement.TryGetProperty("source", out _));
            Assert.False(doc.RootElement.TryGetProperty("Source", out _));
            // 关键断言:有 options 数组
            var options = doc.RootElement.GetProperty("options");
            Assert.Equal(4, options.GetArrayLength());
            Assert.Equal("approve", options[0].GetString());
            Assert.Equal("deny", options[1].GetString());
        }

        [Fact]
        public void TraceEvent_session_started_映射字段()
        {
            IpcEvent evt = new TraceEvent(
                Event: "session_started",
                AgentId: "agent-1",
                SessionId: "sess-abc");
            var json = JsonSerializer.Serialize(evt, GetOptions());
            var parsed = JsonSerializer.Deserialize<IpcEvent>(json, GetOptions());
            var asTrace = Assert.IsType<TraceEvent>(parsed);
            Assert.Equal("session_started", asTrace.Event);
            Assert.Equal("agent-1", asTrace.AgentId);
            Assert.Equal("sess-abc", asTrace.SessionId);
        }

        [Fact]
        public void ResultEvent_成功格式()
        {
            IpcEvent evt = new ResultEvent(Id: "req-1", Ok: true);
            var json = JsonSerializer.Serialize(evt, GetOptions());
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("result", doc.RootElement.GetProperty("type").GetString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            // 成功不带 error 字段
            Assert.False(doc.RootElement.TryGetProperty("error", out _));
        }

        [Fact]
        public void ResultEvent_失败格式_包含error对象()
        {
            IpcEvent evt = new ResultEvent(
                Id: "req-2",
                Ok: false,
                Error: new IpcErrorDetail("agent_error", "session data corrupted", Fatal: false));
            var json = JsonSerializer.Serialize(evt, GetOptions());
            using var doc = JsonDocument.Parse(json);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            var err = doc.RootElement.GetProperty("error");
            Assert.Equal("agent_error", err.GetProperty("code").GetString());
            Assert.False(err.GetProperty("fatal").GetBoolean());
        }

        [Fact]
        public void ErrorEvent_顶层错误()
        {
            IpcEvent evt = new ErrorEvent(
                Code: "protocol_mismatch",
                Message: "protocol version mismatch",
                Fatal: true);
            var json = JsonSerializer.Serialize(evt, GetOptions());
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
            Assert.True(doc.RootElement.GetProperty("fatal").GetBoolean());
        }

        [Fact]
        public void SessionsListedEvent_包含sessions数组()
        {
            IpcEvent evt = new SessionsListedEvent(new[]
            {
                new IpcSessionItem(
                    Id: "sess-abc",
                    Name: "ipc-doc-draft",
                    CreatedAt: System.DateTime.UtcNow,
                    UpdatedAt: System.DateTime.UtcNow,
                    Model: "gpt-4o",
                    SizeBytes: 12345L),
            });
            var json = JsonSerializer.Serialize(evt, GetOptions());
            using var doc = JsonDocument.Parse(json);
            var sessions = doc.RootElement.GetProperty("sessions");
            Assert.Equal(1, sessions.GetArrayLength());
            Assert.Equal("sess-abc", sessions[0].GetProperty("id").GetString());
        }

        [Fact]
        public void CompactedEvent_字段完整()
        {
            IpcEvent evt = new CompactedEvent(Before: 42, After: 10, Strategy: "llm");
            var json = JsonSerializer.Serialize(evt, GetOptions());
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("compacted", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal(42, doc.RootElement.GetProperty("before").GetInt32());
            Assert.Equal(10, doc.RootElement.GetProperty("after").GetInt32());
            Assert.Equal("llm", doc.RootElement.GetProperty("strategy").GetString());
        }

        // ============================================================
        // 边界 / 编码细节
        // ============================================================

        [Fact]
        public void JSON_不带缩进_每行紧凑()
        {
            IpcEvent evt = new ResultEvent("r", true);
            var json = JsonSerializer.Serialize(evt, GetOptions());
            // 不能含换行(NDJSON 单行约束)
            Assert.DoesNotContain("\n", json);
            Assert.DoesNotContain("\r", json);
        }

        [Fact]
        public void SpecialChars_ArgsJson包含嵌套引号能正常序列化()
        {
            IpcEvent evt = new ChunkEvent(
                IpcChunkKinds.ToolCall,
                ToolName: "BashTool",
                ArgumentsJson: "{\"command\":\"echo \\\"hi\\\"\"}");
            var json = JsonSerializer.Serialize(evt, GetOptions());
            var parsed = JsonSerializer.Deserialize<IpcEvent>(json, GetOptions());
            var asChunk = Assert.IsType<ChunkEvent>(parsed);
            Assert.Contains("echo", asChunk.ArgumentsJson);
        }

        [Fact]
        public void 反序列化_unrelated_type_字段_抛错()
        {
            // type 字段不在已知列表里 -> System.Text.Json 抛 NotSupportedException(未知 discriminator)
            // 我们的 IpcRequest/IpcEvent 用 JsonPolymorphism + JsonDerivedType,
            //   未注册的 type 会抛 NotSupportedException
            var bad = "{\"id\":\"r\",\"type\":\"unknown_type_xxx\"}";
            Assert.ThrowsAny<System.Exception>(() =>
                JsonSerializer.Deserialize<IpcRequest>(bad, GetOptions()));
        }

        private static JsonSerializerOptions GetOptions() => new()
        {
            WriteIndented = false,
            PropertyNameCaseInsensitive = true,
            // 跟 IpcProtocolWriter 默认配置对齐:camelCase 序列化 + 忽略 null 字段
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
    }
}
