/**
 * Phase 4:IPC 协议的 TypeScript 类型定义。
 *
 * 1:1 对齐 docs/ipc-protocol.md(§2-§4)+ C# 侧 src/ClawCode.Host/Ipc/IpcMessageTypes.cs。
 * wire 字段命名一律 camelCase(对齐 IpcProtocolWriter.JsonOptions.PropertyNamingPolicy=CamelCase)。
 *
 * 设计要点(对齐 IpcMessageTypes.cs 注释):
 *   - 请求基类 IpcRequest 用 type 字段做 discriminated union(11 个 type)
 *   - 事件基类 IpcEvent 用 type 字段做 discriminated union(10 个 type)
 *   - chunk / trace 走 union + 子字段模式,字段全可空 -- 跟 C# ChunkEvent / TraceEvent nullable 字段一致
 *   - C# 字段 RequestId 经 CamelCase 转换输出为 wire `requestId`(非 `request_id`)
 *
 * 反模式(避免):
 *   - 不要在 wire 上传 Source 对象(协议 §6)
 *   - 不要在 agentConfigSnapshot 里出现 ApiKey 明文(只发 hasApiKey 布尔)
 *   - 不要假设 result 必有 error 字段(失败才有,成功不带)
 */

// ============================================================
// 协议常量(对齐 IpcMessageTypes.cs 的 const string)
// ============================================================

/** 当前支持的协议版本号。对应 docs/ipc-protocol.md §2.2 hello.protocolVersion。 */
export const PROTOCOL_VERSION = 1;

/** 请求 type 字符串常量(11 个,对齐 IpcRequest JsonDerivedType)。 */
export type RequestType =
    | 'hello'
    | 'send'
    | 'cancel'
    | 'reset'
    | 'approve'
    | 'save'
    | 'resume'
    | 'list_sessions'
    | 'checkpoint'
    | 'compact'
    | 'shutdown';

/** 事件 type 字符串常量(11 个,对齐 IpcEvent JsonDerivedType)。 */
export type EventType =
    | 'hello_ack'
    | 'chunk'
    | 'trace'
    | 'session_saved'
    | 'sessions_listed'
    | 'session_resumed'
    | 'checkpoint_written'
    | 'compacted'
    | 'result'
    | 'error'
    | 'wakeup_event';

/** chunk.kind 字符串常量(8 个,对齐 IpcChunkKinds)。 */
export type ChunkKind =
    | 'text'
    | 'reasoning'
    | 'usage'
    | 'tool_call'
    | 'tool_result'
    | 'turn_complete'
    | 'auto_retry'
    | 'input_request';

/** trace.event 字符串常量(9 个规范化子类,对齐 FrameworkEvent)。 */
export type TraceEventKind =
    | 'session_started'
    | 'text_emitted'
    | 'tool_invoking'
    | 'tool_completed'
    | 'awaiting_approval'
    | 'approval_resolved'
    | 'input_request_emitted'
    | 'input_request_resolved'
    | 'decision_recorded';

/** §5.2 错误码常量(对齐 IpcErrorCodes)。 */
export type ErrorCode =
    | 'protocol_mismatch'
    | 'unknown_request'
    | 'bad_json'
    | 'unknown_request_id'
    | 'agent_error'
    | 'io_error'
    | 'mcp_error'
    | 'not_ready'
    | 'invalid_state'
    | 'internal_error';

/** §3.5 approve.decision 取值(对齐 IpcDecisionTypes)。 */
export type ApproveDecision =
    | 'approve'
    | 'deny'
    | 'always_approve_tool'
    | 'always_approve_tool_with_args';

/** §3.5 approve.scope 取值(对齐 IpcScopeTypes)。 */
export type ApproveScope = 'once' | 'standing';

/** §3.5 input_request chunk 的 options 数组固定取值(对齐 IpcInputRequestOptions.All)。 */
export const INPUT_REQUEST_OPTIONS: readonly ApproveDecision[] = [
    'approve',
    'deny',
    'always_approve_tool',
    'always_approve_tool_with_args',
] as const;

// ============================================================
// 请求 schema(插件 -> CLI,§3)
// ============================================================

/** §3 公共字段:所有请求共享 id + type。 */
export interface IpcRequestBase {
    /** 请求 ID,字符串形式,建议 UUID 或递增序号;CLI 在对应 result 回执里原样回填。 */
    id: string;
}

/** §2.2 hello 握手请求。 */
export interface HelloRequest extends IpcRequestBase {
    type: 'hello';
    /** 插件期望的协议版本,当前必须为 1。 */
    protocolVersion: number;
    /** 插件自身版本号(如 "0.1.0"),用于诊断。 */
    clientVersion: string;
    /** 插件能力声明,目前保留为空对象,后续可扩展(如 { supportsDiffPreview: true })。 */
    clientCapabilities?: Record<string, never> | object;
}

/**
 * §3.2 send 的选区上下文(Phase 6 起从纯字符串升级为结构化对象)。
 *
 * 行号统一 1-indexed,对齐 VSCode TextDocument.lineAt + Selection.start.line(0-indexed)+1。
 * 反模式(避免):
 *   - 不要塞整个文件内容(只塞选区文本,文件读取交给 CLI 工具)
 *   - 不要 0-indexed 与 1-indexed 混用(协议上统一 1-indexed 便于人类阅读)
 */
export interface SelectionContext {
    /** 选中的文本(空串表示光标位置无选区)。 */
    text: string;
    /** 选区起始行(1-indexed,包含)。 */
    startLine: number;
    /** 选区结束行(1-indexed,包含)。 */
    endLine: number;
}

/**
 * §3.2 send 的诊断条目(Phase 6 新增,从 vscode.languages.getDiagnostics 拉取后裁剪)。
 * severity 走 4 档字符串而非数字,便于跨语言消费(C# / Python / Go 都能直读)。
 */
export interface DiagnosticItem {
    /** 严重程度,对齐 vscode.DiagnosticSeverity 字符串映射。 */
    severity: 'error' | 'warning' | 'info' | 'hint';
    /** 诊断消息原文(不裁剪,但 CLI 可自行截断)。 */
    message: string;
    /** 来源(如 "typescript" / "eslint"),可选。 */
    source?: string;
    /** 起始行(1-indexed),可选。 */
    startLine?: number;
    /** 起始列(1-indexed),可选。 */
    startColumn?: number;
    /** 诊断 code(如 "TS2304"),可选。 */
    code?: string;
}

/** §3.2 send 的可选编辑器上下文(Phase 6 扩展:selection 改对象 + 新增 diagnostics / referencedFiles)。 */
export interface SendContext {
    /** 当前打开文件的绝对路径。 */
    activeFile?: string;
    /** VSCode languageId(如 typescript / python / csharp)。 */
    languageId?: string;
    /** 选区对象(Phase 6 起为结构化字段;旧 wire 上的 string 格式已废弃)。 */
    selection?: SelectionContext;
    /** 当前文件诊断(最多 10 条,errors 优先),可选。 */
    diagnostics?: DiagnosticItem[];
    /** 用户消息里 @file:path 解析出的绝对路径列表,可选。 */
    referencedFiles?: string[];
}

/** §3.2 send 请求:触发一轮 agent 流式输出。 */
export interface SendRequest extends IpcRequestBase {
    type: 'send';
    /** 用户输入的原文(不裁剪,CLI 不做 trim)。 */
    message: string;
    /** 编辑器上下文,可选。Phase 6 起注入 activeFile/languageId/selection/diagnostics/referencedFiles。 */
    context?: SendContext;
}

/** §3.3 cancel 请求:取消当前 send / approve。 */
export interface CancelRequest extends IpcRequestBase {
    type: 'cancel';
}

/** §3.4 reset 请求:清空当前会话历史。 */
export interface ResetRequest extends IpcRequestBase {
    type: 'reset';
}

/** §3.5 approve 请求:对挂起的 InputRequest 给出审批决定。 */
export interface ApproveRequest extends IpcRequestBase {
    type: 'approve';
    /** 关联的 InputRequest 的 RequestId(即 chunk 事件里的 requestId)。 */
    requestId: string;
    decision: ApproveDecision;
    /** 用户给出的理由(deny 时建议填),CLI 会透传给 source.CreateResponse(reason)。 */
    reason?: string;
    scope: ApproveScope;
}

/** §3.6 save 请求:持久化当前会话。 */
export interface SaveRequest extends IpcRequestBase {
    type: 'save';
    /** 会话名(缺省则保留原 SessionId 作默认名)。 */
    name?: string;
}

/** §3.7 resume 请求:从已存会话恢复。 */
export interface ResumeRequest extends IpcRequestBase {
    type: 'resume';
    /** 会话 ID 或会话名(CLI 优先 ID 精确匹配,退化 name 大小写不敏感)。 */
    idOrName: string;
}

/** §3.8 list_sessions 请求。 */
export interface ListSessionsRequest extends IpcRequestBase {
    type: 'list_sessions';
}

/** §3.9 checkpoint 请求:决策记录快照到磁盘。 */
export interface CheckpointRequest extends IpcRequestBase {
    type: 'checkpoint';
}

/** §3.10 compact 请求:手动触发当前会话历史压缩。 */
export interface CompactRequest extends IpcRequestBase {
    type: 'compact';
}

/** §3.11 shutdown 请求:优雅退出。 */
export interface ShutdownRequest extends IpcRequestBase {
    type: 'shutdown';
}

/** 请求 discriminated union(11 个 type)。 */
export type IpcRequest =
    | HelloRequest
    | SendRequest
    | CancelRequest
    | ResetRequest
    | ApproveRequest
    | SaveRequest
    | ResumeRequest
    | ListSessionsRequest
    | CheckpointRequest
    | CompactRequest
    | ShutdownRequest;

// ============================================================
// 事件 schema(CLI -> 插件,§4)
// ============================================================

/** §4.8 result 错误详情(嵌套在 ResultEvent.error / ErrorEvent)。 */
export interface IpcErrorDetail {
    code: ErrorCode | string;
    message: string;
    fatal: boolean;
}

/** §2.3 agent 配置快照字段表。 */
export interface AgentConfigSnapshot {
    model: string;
    endpoint: string;
    workspaceRoot: string;
    mcpServers: string[];
    skills: string[];
    summarization: 'truncate' | 'llm' | 'off' | string;
    maxTokenCompact: number | null;
    /** 是否已配置 API Key(协议禁止回传 Key 本身)。 */
    hasApiKey: boolean;
}

/** §2.3 hello_ack 握手回执。 */
export interface HelloAckEvent {
    type: 'hello_ack';
    protocolVersion: number;
    cliVersion: string;
    agentConfigSnapshot: AgentConfigSnapshot;
    capabilities?: Record<string, never> | object;
}

/**
 * §4.2 chunk 事件:agent 流式输出的一帧。
 * kind 决定其余字段语义,字段全可空(union 模式,对齐 C# ChunkEvent)。
 */
export interface ChunkEvent {
    type: 'chunk';
    kind: ChunkKind;
    // text / reasoning
    content?: string;
    // usage
    inputTokens?: number;
    outputTokens?: number;
    totalTokens?: number;
    // tool_call / tool_result
    toolName?: string;
    argumentsJson?: string;
    resultText?: string;
    isSuccess?: boolean;
    // auto_retry
    reason?: string;
    // input_request
    requestId?: string;
    argsJson?: string;
    promptText?: string | null;
    options?: ApproveDecision[];
}

/**
 * §4.3 trace 事件:框架运行期主动发出的事件(对齐 FrameworkEvent 9 个规范化子类)。
 * event 字段决定其余字段语义,字段全可空。
 */
export interface TraceEvent {
    type: 'trace';
    event: TraceEventKind | string;
    // session_started
    agentId?: string;
    sessionId?: string;
    // text_emitted
    content?: string;
    // tool_invoking / awaiting_approval / tool_completed
    toolName?: string;
    argumentsJson?: string;
    isError?: boolean;
    elapsedMs?: number;
    // approval_resolved
    approved?: boolean;
    // input_request_emitted / input_request_resolved
    requestId?: string;
    outcome?: string;
    // decision_recorded
    decision?: string;
    context?: string;
    resultOutcome?: string;
    durationMs?: number;
}

/** §4.4 session_saved 事件。 */
export interface SessionSavedEvent {
    type: 'session_saved';
    sessionId: string;
    name?: string | null;
}

/** §4.5 sessions 列表元素。 */
export interface IpcSessionItem {
    id: string;
    name: string;
    createdAt: string;
    updatedAt: string;
    model: string;
    sizeBytes: number;
}

/** §4.5 sessions_listed 事件。 */
export interface SessionsListedEvent {
    type: 'sessions_listed';
    sessions: IpcSessionItem[];
}

/**
 * UI 渲染用的简化消息形态(对齐 C# IpcChatMessage,见 ClawCode.Agents.IpcChatMessage)。
 *
 * 反模式(避免):
 *   - 不要回传完整 ChatMessage(含 tool_call / function_call 等结构) -- 协议层只承担 UI 还原
 *   - 不要把 tool_call 的 ArgumentsJson 塞进 content(否则前端要再解析一遍,职责混乱)
 *   - 角色枚举限定 5 档,跟 C# 端 GetMessagesForUi 的 switch 对齐,其他角色用 'other'
 */
export interface IpcChatMessage {
    role: 'user' | 'assistant' | 'system' | 'tool' | 'other';
    /** 文本内容(已合并多段 TextContent,非文本段用 "[非文本内容]" 占位)。 */
    content: string;
}

/**
 * §4.5 session_resumed 事件:resume 成功后立即发出,带还原后的历史消息。
 *
 * 顺序保证(对齐 IpcLoop.HandleResumeAsync):
 *   1) session_resumed -- 带 messages 数组
 *   2) result(ok=true) -- 请求回执
 *
 * VSCode 插件在 handleOpenHistory 里 await process.send(resumeReq),等到的 result 时
 * session_resumed 已被 process 缓存到 _lastResumedMessages,可一并取走推 webview。
 */
export interface SessionResumedEvent {
    type: 'session_resumed';
    sessionId: string;
    messages: IpcChatMessage[];
}

/** §4.6 checkpoint_written 事件。 */
export interface CheckpointWrittenEvent {
    type: 'checkpoint_written';
    path: string;
}

/** §4.7 compacted 事件。 */
export interface CompactedEvent {
    type: 'compacted';
    before: number;
    after: number;
    strategy: string;
}

/** §4.8 result 事件:请求最终回执。 */
export interface ResultEvent {
    type: 'result';
    id: string;
    ok: boolean;
    error?: IpcErrorDetail;
}

/** §4.9 error 事件:无对应请求 ID 的异常事件。 */
export interface ErrorEvent {
    type: 'error';
    code: ErrorCode | string;
    message: string;
    fatal: boolean;
}

/**
 * §4.10 wakeup_event 事件:调度子系统(cron / wakeup)到期的 fire-and-forget 通知。
 * 由 IpcAgentInjector 在 SchedulingRegistry.TickAsync 路径上发出,经 IpcProtocolWriter 推到 stdout。
 * 协议层只负责通知,不带 id,插件收到后自行决定是否 send 出 prompt(详见 docs §9)。
 */
export interface WakeupEvent {
    type: 'wakeup_event';
    /** 任务到期的 prompt 文本(可能较长,插件侧自行截断显示)。 */
    prompt: string;
    /** 任务 ID("cron-xxxxxx" / "wakeup-xxxxxx"),用于插件去重或关联已展示条目。 */
    sourceId: string;
    /** 取值 "cron" 或 "wakeup",让插件用不同图标 / 颜色区分。 */
    kind: 'cron' | 'wakeup' | string;
}

/** 事件 discriminated union(11 个 type)。 */
export type IpcEvent =
    | HelloAckEvent
    | ChunkEvent
    | TraceEvent
    | SessionSavedEvent
    | SessionsListedEvent
    | SessionResumedEvent
    | CheckpointWrittenEvent
    | CompactedEvent
    | ResultEvent
    | ErrorEvent
    | WakeupEvent;

// ============================================================
// 类型守卫(用于窄化联合类型)
// ============================================================

/** 是否带 id 字段(result 唯一)。其他事件 type!=result 不带 id。 */
export function isResultEvent(evt: IpcEvent): evt is ResultEvent {
    return evt.type === 'result';
}

/**
 * 是否为流式事件(无 id,直接转发给 webview)。
 *
 * 注意:wakeup_event 虽然也无 id,但**不**是流式事件 -- 它是调度子系统的
 * fire-and-forget 通知,语义上走"弹窗 + 用户决策"路径(详见 docs §9),
 * 不应被当作 chunk / trace 之类的流式事件转发给 webview。
 */
export function isStreamEvent(evt: IpcEvent): evt is
    | HelloAckEvent
    | ChunkEvent
    | TraceEvent
    | SessionSavedEvent
    | SessionsListedEvent
    | CheckpointWrittenEvent
    | CompactedEvent {
    return evt.type !== 'result' && evt.type !== 'error' && evt.type !== 'wakeup_event';
}
