using System;
using System.Text.Json.Serialization;
using ClawCode.Agents;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:IPC 协议的请求/事件 DTO。
    ///
    /// wire 格式契约:严格对齐 docs/ipc-protocol.md §3(请求)+ §4(事件)。
    ///   - 每行一个 JSON 对象(NDJSON)
    ///   - 顶层用 <c>"type"</c> 字段做多态分派(JsonPolymorphism)
    ///   - Source 字段不跨进程序列化(D2 决策):chunk input_request 只发 RequestId + 元信息
    ///
    /// 设计要点:
    ///   - 请求基类 <see cref="IpcRequest"/> 派生 11 个 type(按 §3 列表)
    ///   - 事件基类 <see cref="IpcEvent"/> 派生若干 type,其中 chunk / trace 用 union 模式
    ///     (<c>kind</c> / <c>event</c> 子字段决定其余字段语义,可空字段走 nullable)
    ///   - JsonDerivedType 注册所有已知 type 字符串,反序列化才能路由到正确 record
    /// </summary>
    public static class IpcProtocolVersion
    {
        /// <summary>当前支持的协议版本号。对应 docs/ipc-protocol.md §2.2 hello.protocolVersion。</summary>
        public const int Current = 1;
    }

    // ============================================================
    // 请求基类 + 11 个派生(对应 docs/ipc-protocol.md §3)
    // ============================================================

    /// <summary>
    /// 插件 -> CLI 的请求基类。所有请求共享 <c>id</c>(请求 ID,字符串形式)
    /// 和 <c>type</c>(类型,由 JsonDerivedType 注册)。
    /// </summary>
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type", UnknownDerivedTypeHandling = System.Text.Json.Serialization.JsonUnknownDerivedTypeHandling.FallBackToNearestAncestor)]
    [JsonDerivedType(typeof(HelloRequest), "hello")]
    [JsonDerivedType(typeof(SendRequest), "send")]
    [JsonDerivedType(typeof(CancelRequest), "cancel")]
    [JsonDerivedType(typeof(ResetRequest), "reset")]
    [JsonDerivedType(typeof(ApproveRequest), "approve")]
    [JsonDerivedType(typeof(SaveRequest), "save")]
    [JsonDerivedType(typeof(ResumeRequest), "resume")]
    [JsonDerivedType(typeof(ListSessionsRequest), "list_sessions")]
    [JsonDerivedType(typeof(CheckpointRequest), "checkpoint")]
    [JsonDerivedType(typeof(CompactRequest), "compact")]
    [JsonDerivedType(typeof(ShutdownRequest), "shutdown")]
    public abstract record IpcRequest(string Id);

    /// <summary>
    /// §2.2 hello 握手:协议版本 + 客户端版本 + 能力声明。
    /// CLI 收到后回 hello_ack,版本不匹配回 error(protocol_mismatch, fatal)。
    /// </summary>
    public sealed record HelloRequest(
        string Id,
        int ProtocolVersion,
        string ClientVersion,
        ClientCapabilities? ClientCapabilities = null) : IpcRequest(Id);

    /// <summary>
    /// 客户端能力声明,目前保留为空,后续可扩展(如 supportsDiffPreview 等)。
    /// 用 record class 留扩展位。
    /// </summary>
    public sealed record ClientCapabilities();

    /// <summary>
    /// §3.2 send:发送一条用户消息,触发一轮 agent 流式输出。
    /// Context 是可选的编辑器上下文(activeFile / languageId / selection / diagnostics / referencedFiles)。
    /// </summary>
    public sealed record SendRequest(
        string Id,
        string Message,
        SendContext? Context = null) : IpcRequest(Id);

    /// <summary>
    /// send 的可选上下文,字段全可空(对齐 §3.2 context 字段)。
    /// Phase 6 起:Selection 从 string 升级为 <see cref="SelectionContext"/> 对象,
    /// 新增 Diagnostics(最多 10 条)+ ReferencedFiles(@file:path 解析结果)。
    /// </summary>
    public sealed record SendContext(
        string? ActiveFile = null,
        string? LanguageId = null,
        SelectionContext? Selection = null,
        DiagnosticItem[]? Diagnostics = null,
        string[]? ReferencedFiles = null);

    /// <summary>
    /// 选区对象(Phase 6 起)。行号统一 1-indexed,对齐 VSCode TextDocument.lineAt。
    /// </summary>
    public sealed record SelectionContext(string Text, int StartLine, int EndLine);

    /// <summary>
    /// 诊断条目(Phase 6 新增)。Severity 走 4 档字符串(error/warning/info/hint),
    /// 便于跨语言消费(C# / Python / Go 都能直读)。
    /// </summary>
    public sealed record DiagnosticItem(
        string Severity,
        string Message,
        string? Source = null,
        int? StartLine = null,
        int? StartColumn = null,
        string? Code = null);

    /// <summary>§3.3 cancel:取消当前 send / approve。取消不算错误。</summary>
    public sealed record CancelRequest(string Id) : IpcRequest(Id);

    /// <summary>§3.4 reset:清空当前会话历史(对应 /reset / /new)。</summary>
    public sealed record ResetRequest(string Id) : IpcRequest(Id);

    /// <summary>
    /// §3.5 approve:对挂起的 InputRequest 给出审批决定。
    /// RequestId 关联最近一次 chunk input_request 的 RequestId;
    /// Decision 决定用哪个 Source 扩展方法构造响应。
    /// Scope 跟 Decision 语义对齐(once / standing)。
    /// </summary>
    public sealed record ApproveRequest(
        string Id,
        string RequestId,
        string Decision,
        string Scope,
        string? Reason = null) : IpcRequest(Id);

    /// <summary>§3.6 save:把当前会话持久化到磁盘(对应 /save)。</summary>
    public sealed record SaveRequest(string Id, string? Name = null) : IpcRequest(Id);

    /// <summary>§3.7 resume:从已存会话恢复(对应 /resume),idOrName 优先 ID 精确匹配。</summary>
    public sealed record ResumeRequest(string Id, string IdOrName) : IpcRequest(Id);

    /// <summary>§3.8 list_sessions:列出所有已存会话(对应 /sessions)。</summary>
    public sealed record ListSessionsRequest(string Id) : IpcRequest(Id);

    /// <summary>§3.9 checkpoint:把当前会话的决策记录快照到磁盘(对应 /checkpoint)。</summary>
    public sealed record CheckpointRequest(string Id) : IpcRequest(Id);

    /// <summary>§3.10 compact:手动触发当前会话历史压缩(对应 /compact)。</summary>
    public sealed record CompactRequest(string Id) : IpcRequest(Id);

    /// <summary>§3.11 shutdown:优雅退出(对应 /exit)。</summary>
    public sealed record ShutdownRequest(string Id) : IpcRequest(Id);

    // ============================================================
    // 事件基类 + 派生(对应 docs/ipc-protocol.md §4)
    // ============================================================

    /// <summary>
    /// CLI -> 插件的事件基类。
    /// chunk / trace 走"union + 子字段"模式(共用一个 record,字段全可空),
    /// 其他事件(sessions_listed / compacted 等)各自独立 record。
    /// </summary>
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
    [JsonDerivedType(typeof(HelloAckEvent), "hello_ack")]
    [JsonDerivedType(typeof(ChunkEvent), "chunk")]
    [JsonDerivedType(typeof(TraceEvent), "trace")]
    [JsonDerivedType(typeof(SessionSavedEvent), "session_saved")]
    [JsonDerivedType(typeof(SessionsListedEvent), "sessions_listed")]
    [JsonDerivedType(typeof(SessionResumedEvent), "session_resumed")]
    [JsonDerivedType(typeof(CheckpointWrittenEvent), "checkpoint_written")]
    [JsonDerivedType(typeof(CompactedEvent), "compacted")]
    [JsonDerivedType(typeof(ResultEvent), "result")]
    [JsonDerivedType(typeof(ErrorEvent), "error")]
    // Phase 6:调度子系统 fire 通知 -- 独立顶层事件,不复用 chunk union。
    //   走单独 type 让插件按 "wakeup_event" 分发,不跟 chunk 流的 kind 字段串扰。
    //   IpcAgentInjector 在 SchedulingRegistry.TickAsync 里调 IpcProtocolWriter.Write(...) 发出。
    [JsonDerivedType(typeof(WakeupEventMessage), "wakeup_event")]
    public abstract record IpcEvent();

    /// <summary>§2.3 hello_ack:握手成功回执,带 agentConfigSnapshot(不含 ApiKey 明文)。</summary>
    public sealed record HelloAckEvent(
        int ProtocolVersion,
        string CliVersion,
        AgentConfigSnapshot AgentConfigSnapshot,
        ServerCapabilities? Capabilities = null) : IpcEvent();

    /// <summary>agent 配置快照(对齐 §2.3 agentConfigSnapshot 字段表)。</summary>
    public sealed record AgentConfigSnapshot(
        string Model,
        string Endpoint,
        string WorkspaceRoot,
        string[] McpServers,
        string[] Skills,
        string Summarization,
        int? MaxTokenCompact,
        bool HasApiKey);

    /// <summary>服务端能力声明,保留为空用于未来扩展。</summary>
    public sealed record ServerCapabilities();

    /// <summary>
    /// §4.2 chunk:agent 流式输出的一帧。
    /// Kind 决定其余字段语义(8 个 kind 共用这个 record,字段全可空)。
    /// </summary>
    public sealed record ChunkEvent(
        string Kind,
        // text / reasoning
        string? Content = null,
        // usage
        int? InputTokens = null,
        int? OutputTokens = null,
        int? TotalTokens = null,
        // tool_call / tool_result
        string? ToolName = null,
        string? ArgumentsJson = null,
        string? ResultText = null,
        bool? IsSuccess = null,
        // auto_retry
        string? Reason = null,
        // input_request
        string? RequestId = null,
        string? ArgsJson = null,
        string? PromptText = null,
        string[]? Options = null) : IpcEvent();

    /// <summary>
    /// §4.3 trace:框架运行期主动发出的事件(对齐 FrameworkEvent 9 个规范化子类)。
    /// Event 决定其余字段语义,字段全可空。
    /// </summary>
    public sealed record TraceEvent(
        string Event,
        // session_started
        string? AgentId = null,
        string? SessionId = null,
        // text_emitted
        string? Content = null,
        // tool_invoking / awaiting_approval
        // (ToolName / ArgumentsJson 在下面统一声明)
        // tool_completed
        bool? IsError = null,
        long? ElapsedMs = null,
        // approval_resolved
        bool? Approved = null,
        // input_request_emitted / input_request_resolved
        string? RequestId = null,
        string? ToolName = null,
        string? ArgumentsJson = null,
        string? Outcome = null,
        // decision_recorded
        string? Decision = null,
        string? Context = null,
        string? ResultOutcome = null,
        int? DurationMs = null) : IpcEvent();

    /// <summary>§4.4 session_saved:save 成功的回执。</summary>
    public sealed record SessionSavedEvent(string SessionId, string? Name = null) : IpcEvent();

    /// <summary>§4.5 sessions_listed:list_sessions 成功的回执,带会话列表(按 UpdatedAt 倒序)。</summary>
    public sealed record SessionsListedEvent(IpcSessionItem[] Sessions) : IpcEvent();

    /// <summary>
    /// session_resumed:resume 成功后回执,带刚恢复的会话消息列表(已转成 UI 可渲染的简化形态)。
    /// 让 VSCode 插件能直接还原历史对话的 webview 显示,不用自己解析 MAF session JSON。
    /// 反模式:不要回传完整 ChatMessage(含 tool call / function call 等) -- 协议只承担 UI 还原职责。
    /// IpcChatMessage 类型在 ClawCode.Agents 命名空间(避免 Host <-> Agents 循环依赖)。
    /// </summary>
    public sealed record SessionResumedEvent(string SessionId, IpcChatMessage[] Messages) : IpcEvent();

    /// <summary>sessions 列表元素(对齐 §4.5 sessions 元素字段表)。</summary>
    public sealed record IpcSessionItem(
        string Id,
        string Name,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        string Model,
        long SizeBytes);

    /// <summary>§4.6 checkpoint_written:checkpoint 成功的回执,带落盘文件路径。</summary>
    public sealed record CheckpointWrittenEvent(string Path) : IpcEvent();

    /// <summary>§4.7 compacted:compact 成功的回执(对齐 CompactResult)。</summary>
    public sealed record CompactedEvent(int Before, int After, string Strategy) : IpcEvent();

    /// <summary>
    /// §4.8 result:请求回执。成功 ok=true;失败 ok=false + error 对象。
    /// </summary>
    public sealed record ResultEvent(string Id, bool Ok, IpcErrorDetail? Error = null) : IpcEvent();

    /// <summary>
    /// §4.9 error:无对应请求 ID 的异常事件(协议级错误 / CLI 即将崩溃等)。
    /// fatal=true 时插件应尝试重启 CLI。
    /// </summary>
    public sealed record ErrorEvent(string Code, string Message, bool Fatal) : IpcEvent();

    /// <summary>
    /// Phase 6:调度子系统 cron/wakeup fire 通知。
    /// 由 <see cref="IpcAgentInjector"/> 在 <see cref="SchedulingRegistry.TickAsync"/> 路径上发出,
    /// 经 <see cref="IpcProtocolWriter"/> 序列化成一行 NDJSON 推到 stdout。
    /// </summary>
    /// <remarks>
    /// 设计决策(对齐 Phase 6 决策 #3:不自动注入,用户主动选择):
    ///   <list type="bullet">
    ///     <item>协议层只负责"通知",插件收到后弹窗 / 高亮让用户决定是否 send 出这条 prompt;</item>
    ///     <item>不在 CLI 侧自动 enqueue 对应 send -- 那样会越过用户审批,跟 ToolApprovalAgent 的语义冲突。</item>
    ///   </list>
    /// 字段:
    ///   <list type="bullet">
    ///     <item><c>Prompt</c>:cron/wakeup 的 prompt 文本(可能是任意长度,插件侧自己截断);</item>
    ///     <item><c>SourceId</c>:任务 id("cron-xxxxxx" / "wakeup-xxxxxx"),供插件去重或关联已展示条目;</item>
    ///     <item><c>Kind</c>:"cron" 或 "wakeup",让插件用不同图标 / 颜色区分。</item>
    ///   </list>
    /// </remarks>
    public sealed record WakeupEventMessage(string Prompt, string SourceId, string Kind) : IpcEvent();

    /// <summary>错误详情(嵌套在 ResultEvent.Error / ErrorEvent 的标准字段)。</summary>
    public sealed record IpcErrorDetail(string Code, string Message, bool Fatal);

    /// <summary>§5.2 错误码常量。集中维护,避免拼写漂移。</summary>
    public static class IpcErrorCodes
    {
        public const string ProtocolMismatch = "protocol_mismatch";
        public const string UnknownRequest = "unknown_request";
        public const string BadJson = "bad_json";
        public const string UnknownRequestId = "unknown_request_id";
        public const string AgentError = "agent_error";
        public const string IoError = "io_error";
        public const string McpError = "mcp_error";
        public const string NotReady = "not_ready";
        public const string InvalidState = "invalid_state";
        public const string InternalError = "internal_error";
    }

    /// <summary>§3.5 approve decision 字符串常量。集中维护,避免拼写漂移。</summary>
    public static class IpcDecisionTypes
    {
        public const string Approve = "approve";
        public const string Deny = "deny";
        public const string AlwaysApproveTool = "always_approve_tool";
        public const string AlwaysApproveToolWithArgs = "always_approve_tool_with_args";
    }

    /// <summary>§3.5 approve scope 字符串常量。</summary>
    public static class IpcScopeTypes
    {
        public const string Once = "once";
        public const string Standing = "standing";
    }

    /// <summary>§4.2 chunk kind 字符串常量(对齐 AgentStreamChunk 8 个子类)。</summary>
    public static class IpcChunkKinds
    {
        public const string Text = "text";
        public const string Reasoning = "reasoning";
        public const string Usage = "usage";
        public const string ToolCall = "tool_call";
        public const string ToolResult = "tool_result";
        public const string TurnComplete = "turn_complete";
        public const string AutoRetry = "auto_retry";
        public const string InputRequest = "input_request";
    }

    /// <summary>input_request chunk 的 options 字段(对齐 §4.2.8)。</summary>
    public static class IpcInputRequestOptions
    {
        public static readonly string[] All =
        {
            IpcDecisionTypes.Approve,
            IpcDecisionTypes.Deny,
            IpcDecisionTypes.AlwaysApproveTool,
            IpcDecisionTypes.AlwaysApproveToolWithArgs,
        };
    }
}