using ClawCode.Core.Models;

namespace ClawCode.Tests.Models
{
    public class AgentStreamChunkTests
    {
        [Fact]
        public void Text_携带Content字段()
        {
            AgentStreamChunk chunk = new AgentStreamChunk.Text("hello world");

            var text = Assert.IsType<AgentStreamChunk.Text>(chunk);
            Assert.Equal("hello world", text.Content);
        }

        [Fact]
        public void ToolCall_携带工具名和参数()
        {
            AgentStreamChunk chunk = new AgentStreamChunk.ToolCall("Bash", "{\"cmd\":\"ls\"}");

            var call = Assert.IsType<AgentStreamChunk.ToolCall>(chunk);
            Assert.Equal("Bash", call.ToolName);
            Assert.Equal("{\"cmd\":\"ls\"}", call.ArgumentsJson);
        }

        [Fact]
        public void ToolResult_携带结果和成功标志()
        {
            AgentStreamChunk chunk = new AgentStreamChunk.ToolResult("Bash", "file.txt", true);

            var result = Assert.IsType<AgentStreamChunk.ToolResult>(chunk);
            Assert.Equal("Bash", result.ToolName);
            Assert.Equal("file.txt", result.ResultText);
            Assert.True(result.IsSuccess);
        }

        [Fact]
        public void ToolResult_IsSuccess为false时表示失败()
        {
            var chunk = new AgentStreamChunk.ToolResult("Bash", "err", false);
            Assert.False(chunk.IsSuccess);
        }

        [Fact]
        public void TurnComplete_无字段()
        {
            AgentStreamChunk chunk = new AgentStreamChunk.TurnComplete();
            Assert.IsType<AgentStreamChunk.TurnComplete>(chunk);
        }

        [Fact]
        public void PatternMatch_能区分4种类型()
        {
            // 验证 TUI 的 ChatDisplay.RenderStreamingAssistantAsync 实际用的 switch pattern match
            var chunks = new AgentStreamChunk[]
            {
                new AgentStreamChunk.Text("a"),
                new AgentStreamChunk.ToolCall("t", "{}"),
                new AgentStreamChunk.ToolResult("t", "r", true),
                new AgentStreamChunk.TurnComplete()
            };

            var kinds = chunks.Select(c => c switch
            {
                AgentStreamChunk.Text => "text",
                AgentStreamChunk.ToolCall => "call",
                AgentStreamChunk.ToolResult => "result",
                AgentStreamChunk.TurnComplete => "end",
                _ => "unknown"
            }).ToArray();

            Assert.Equal(new[] { "text", "call", "result", "end" }, kinds);
        }
    }
}
