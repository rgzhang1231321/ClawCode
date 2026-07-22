# ClawCode IPC 协议规范

> 适用范围：ClawCode CLI 与 VSCode 插件（以及任何外部宿主）之间的进程间通信契约。
> 这是 CLI 侧（Phase 3）与插件侧（Phase 4）开发的共同契约，两侧各自对着本文档编码，互不相问。

---

## 0. 设计决策摘要

下列决策是协议的不可动摇前提，文档其余部分均围绕它们展开：

| 编号 | 决策 | 理由 |
|------|------|------|
| D1 | NDJSON over stdio | 每行一个 JSON 对象，行级独立解析，无需 Content-Length 分帧 |
| D2 | CLI 持有 `ToolApprovalRequestContent.Source` | 不跨进程重建 Source 对象，插件只发 `requestId + decision` |
| D3 | `RequestId` 作跨进程关联键 | 所有审批/恢复场景以 RequestId 对齐 |
| D8 | 不使用 `vscode-languageclient` | LSP 专用，与 NDJSON 流式协议不匹配 |
| D9 | stdout 严格只走 NDJSON | stderr 留诊断日志，绝不混人类日志到 stdout |

---

## 1. wire 格式定义

### 1.1 传输通道

| 通道 | 方向 | 内容 |
|------|------|------|
| stdout | CLI -> 插件 | NDJSON 事件流，每行一个 JSON 对象 |
| stdin | 插件 -> CLI | NDJSON 请求流，每行一个 JSON 对象 |
| stderr | CLI -> 插件 | 诊断日志（自由文本），插件可读可不读，**绝不**当作协议数据解析 |

### 1.2 编码与行尾

- 编码：UTF-8（不带 BOM）
- 行尾：`\n`（LF，不使用 CRLF）
- 每行必须独立可解析为单个 JSON 对象；**不允许跨行 JSON**

### 1.3 NDJSON 约束

- 每行一个完整的 JSON 对象，对象内不得出现裸露的换行符
- JSON 字符串中的 `\n` 必须转义为 `\\n`（标准 JSON 行为）
- 空行忽略（容错：解析失败时跳过该行，不终止协议）
- 单行长度无硬上限，但建议每行 < 1 MB（工具结果可能较大，由 CLI 自行截断或拆 chunk）

### 1.4 stdout 写入纪律

- stdout 上的每一字节都属于协议数据，**严禁**直接 `Console.WriteLine("xxx")` 写人类日志
- 调试日志必须走 stderr 或独立的 trace 通道
- CLI 内部必须用锁串行化 stdout 写入，避免多线程交错半行（详见"实现约束"）

### 1.5 stderr 用途

- 仅供人类阅读的诊断信息（异常堆栈、配置加载日志、MCP 连接诊断等）
- 插件可以选择：忽略 / 显示在独立输出通道 / 用于崩溃诊断
- **绝不**把 stderr 内容当作协议事件解析

### 1.6 最小骨架示例

stdout 一行：
```json
{"type":"chunk","kind":"text","content":"hello"}
```

stdin 一行：
```json
{"id":"req-1","type":"send","message":"你好"}
```

stderr 一行（非协议）：
```
[14:32:01 INF] Agent initialized, model=gpt-4o
```

---

## 2. 版本握手

插件 spawn 出 CLI 子进程后，必须先发 `hello` 请求完成握手；握手成功前，CLI 忽略任何其他请求类型（回应 `error` `unknown_request`）。

### 2.1 握手流程

```
插件                                  CLI
 |                                     |
 |  -- hello (protocolVersion:1) -->  |
 |                                     |
 |  <-- hello_ack -----------------    |
 |                                     |
 |  -- send / save / ... ---------->   |
 |                                     |
```

### 2.2 hello 请求（插件 -> CLI）

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID，CLI 在 `hello_ack` 之外的 `result` 回执里回填此 ID |
| `type` | string | 是 | 固定 `"hello"` |
| `protocolVersion` | int | 是 | 插件期望的协议版本，当前必须为 `1` |
| `clientVersion` | string | 是 | 插件自身版本号（如 `"0.1.0"`），用于诊断 |
| `clientCapabilities` | object | 否 | 插件能力声明，目前保留为空对象 `{}`，后续可扩展（如 `{"supportsDiffPreview": true}`） |

JSON 示例：
```json
{
  "id": "req-hello-001",
  "type": "hello",
  "protocolVersion": 1,
  "clientVersion": "0.1.0",
  "clientCapabilities": {}
}
```

### 2.3 hello_ack 事件（CLI -> 插件）

CLI 收到 `hello` 后立即回 `hello_ack`（**不**走 `result` 通道，是独立事件），并附上 agent 配置快照（不含 ApiKey 明文）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"hello_ack"` |
| `protocolVersion` | int | 是 | CLI 实际支持的协议版本，当前为 `1` |
| `cliVersion` | string | 是 | CLI 版本号（如 `"0.1.0"`） |
| `agentConfigSnapshot` | object | 是 | agent 配置快照（见下表） |
| `capabilities` | object | 否 | CLI 能力声明，目前保留为 `{}` |

`agentConfigSnapshot` 字段表：

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `model` | string | 是 | 当前 LLM 模型名（如 `"gpt-4o"`） |
| `endpoint` | string | 是 | API endpoint URL |
| `workspaceRoot` | string | 是 | 工作区绝对路径 |
| `mcpServers` | string[] | 是 | 已注册的 MCP server 名称列表（无则 `[]`） |
| `skills` | string[] | 是 | 已加载的 skill 名称列表（无则 `[]`） |
| `summarization` | string | 是 | 压缩策略，取值 `"truncate"` / `"llm"` / `"off"` |
| `maxTokenCompact` | int\|null | 是 | LLM 档 token 触发阈值，null 表示走 keepLastN |
| `hasApiKey` | bool | 是 | 是否已配置 API Key（**不**回传 Key 本身） |

JSON 示例：
```json
{
  "type": "hello_ack",
  "protocolVersion": 1,
  "cliVersion": "0.1.0",
  "agentConfigSnapshot": {
    "model": "gpt-4o",
    "endpoint": "https://api.openai.com/v1",
    "workspaceRoot": "d:\\code\\ClawCode",
    "mcpServers": ["filesystem", "git"],
    "skills": ["coding-best-practices", "make-plan"],
    "summarization": "llm",
    "maxTokenCompact": 8000,
    "hasApiKey": true
  },
  "capabilities": {}
}
```

### 2.4 版本不匹配

当 `protocolVersion` 与 CLI 支持的版本不一致时：

- CLI **不**回 `hello_ack`
- CLI 回 `error` 事件：

| 字段 | 值 |
|------|------|
| `type` | `"error"` |
| `code` | `"protocol_mismatch"` |
| `message` | 人类可读说明，如 `"protocol version mismatch: client=2, cli=1"` |
| `fatal` | `true` |

JSON 示例：
```json
{"type":"error","code":"protocol_mismatch","message":"protocol version mismatch: client=2, cli=1","fatal":true}
```

插件收到 fatal error 后应提示用户升级 CLI 或插件，并尝试重启 CLI（指数退避，最多 3 次，见"生命周期"章节）。

---

## 3. 请求类 schema（插件 -> CLI，stdin）

所有请求共享以下公共字段：

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID，字符串形式，建议 UUID 或递增序号；CLI 在对应 `result` 回执里原样回填 |
| `type` | string | 是 | 请求类型，取值见下方各小节 |

### 3.1 hello

见 §2.2。

### 3.2 send

发送一条用户消息，触发一轮 agent 流式输出。CLI 会陆续推 `chunk` 事件，最终以 `chunk` `kind:"turn_complete"` 或 `chunk` `kind:"input_request"` 结束（后者需 `approve` 恢复）。

> **Phase 6 协议扩展**（向后兼容）：
> - `context` 字段从 3 个子字段扩展到 5 个，新增 `diagnostics` / `referencedFiles`（均 optional）
> - `context.selection` 从 string 升级为结构化对象 `{ text, startLine, endLine }`
> - 协议版本号保持 `1`（旧插件不带 `context` 字段时 CLI 仍正常处理，`Context` 反序列化为 `null`）
> - CLI 端 Phase 6 仅做 trace 诊断，不消费 `context` 内容；后续 phase 可基于 `context.activeFile` / `selection` 给 LLM 提示

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"send"` |
| `message` | string | 是 | 用户输入的原文（不裁剪，CLI 不做 trim） |
| `context` | object | 否 | 编辑器上下文，可选（Phase 6 起结构见下表） |
| `context.activeFile` | string | 否 | 当前打开文件的绝对路径 |
| `context.languageId` | string | 否 | 语言标识（如 `"csharp"` / `"python"`，VSCode languageId） |
| `context.selection` | object | 否 | 选区对象（Phase 6 起为 `{ text, startLine, endLine }`，旧 string 格式已废弃） |
| `context.selection.text` | string | 是 | 选中文本（空串表示光标位置无选区） |
| `context.selection.startLine` | int | 是 | 选区起始行（1-indexed，包含） |
| `context.selection.endLine` | int | 是 | 选区结束行（1-indexed，包含） |
| `context.diagnostics` | array | 否 | 当前文件诊断条目（最多 10 条，errors 优先），Phase 6 新增 |
| `context.diagnostics[].severity` | string | 是 | `"error"` / `"warning"` / `"info"` / `"hint"` |
| `context.diagnostics[].message` | string | 是 | 诊断消息原文 |
| `context.diagnostics[].source` | string | 否 | 来源（如 `"typescript"` / `"eslint"`） |
| `context.diagnostics[].startLine` | int | 否 | 起始行（1-indexed） |
| `context.diagnostics[].startColumn` | int | 否 | 起始列（1-indexed） |
| `context.diagnostics[].code` | string | 否 | 诊断 code（如 `"TS2304"`） |
| `context.referencedFiles` | string[] | 否 | 用户消息里 `@file:path` 解析出的绝对路径列表，Phase 6 新增 |

JSON 示例（Phase 6 完整 context）：
```json
{
  "id": "req-send-001",
  "type": "send",
  "message": "看一下这段代码 @file:src/foo.ts",
  "context": {
    "activeFile": "d:\\code\\ClawCode\\docs\\ipc-protocol.md",
    "languageId": "markdown",
    "selection": {
      "text": "## 3.2 send",
      "startLine": 195,
      "endLine": 195
    },
    "diagnostics": [
      {
        "severity": "error",
        "message": "Cannot find name 'foo'",
        "source": "typescript",
        "startLine": 10,
        "startColumn": 6,
        "code": "TS2304"
      }
    ],
    "referencedFiles": ["d:\\code\\ClawCode\\src\\foo.ts"]
  }
}
```

JSON 示例（无 context，向后兼容旧插件）：
```json
{"id":"req-send-001","type":"send","message":"你好"}
```

Phase 6 注入策略（插件端 ClawCode VSCode 扩展实现）：
- 用户在 webview 输入框点发送 -> 自动注入 `activeFile` / `languageId` / `selection`
- 用户消息含 `@file:path` -> 解析为绝对路径填 `referencedFiles`（不读文件内容）
- 当前文件有诊断 -> 收集最多 10 条（errors 优先）填 `diagnostics`
- `clawcode.sendSelection` 命令（Ctrl+Alt+Enter / macOS Cmd+Alt+Enter）-> 把当前选区作为 `message`，自动注入 `context`

### 3.3 cancel

取消当前正在进行的 `send` 或 `approve`。取消语义详见 §7。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"cancel"` |

JSON 示例：
```json
{"id":"req-cancel-001","type":"cancel"}
```

### 3.4 reset

清空当前会话历史，开新一轮。对应 TUI 的 `/reset` 与 `/new` 命令。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"reset"` |

JSON 示例：
```json
{"id":"req-reset-001","type":"reset"}
```

### 3.5 approve

对当前挂起的 InputRequest（来自 `chunk` `kind:"input_request"`）给出审批决定。`request_id` 必须与最近一次 `input_request` 的 `requestId` 一致，否则 CLI 回 `error` `unknown_request_id`。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID（本次 approve 操作本身的 ID） |
| `type` | string | 是 | 固定 `"approve"` |
| `request_id` | string | 是 | 关联的 InputRequest 的 RequestId（即 `chunk` 事件里的 `requestId`） |
| `decision` | string | 是 | 取值见下表 |
| `reason` | string | 否 | 用户给出的理由（deny 时建议填），CLI 会透传给 `source.CreateResponse(reason)` |
| `scope` | string | 是 | `"once"` 或 `"standing"`；与 `decision` 的语义对齐（见下表） |

`decision` 取值表（与 MAF 扩展方法一一对应，见 §6）：

| `decision` | `scope` | 对应 MAF 调用 | 含义 |
|------|------|------|------|
| `"approve"` | `"once"` | `source.CreateResponse(true, reason)` | 单次放行 |
| `"deny"` | `"once"` | `source.CreateResponse(false, reason)` | 单次拒绝 |
| `"always_approve_tool"` | `"standing"` | `source.CreateAlwaysApproveToolResponse(reason)` | 永久放行该工具（任意参数） |
| `"always_approve_tool_with_args"` | `"standing"` | `source.CreateAlwaysApproveToolWithArgumentsResponse(reason)` | 永久放行该工具且参数相同 |

JSON 示例（单次放行）：
```json
{
  "id": "req-approve-001",
  "type": "approve",
  "request_id": "af-req-7f3a2b",
  "decision": "approve",
  "scope": "once"
}
```

JSON 示例（永久放行同工具同参数）：
```json
{
  "id": "req-approve-002",
  "type": "approve",
  "request_id": "af-req-7f3a2b",
  "decision": "always_approve_tool_with_args",
  "reason": "用户信任此命令",
  "scope": "standing"
}
```

### 3.6 save

把当前会话持久化到磁盘。对应 TUI 的 `/save` 命令。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"save"` |
| `name` | string | 否 | 会话名（缺省则保留原 SessionId 作默认名） |

JSON 示例：
```json
{"id":"req-save-001","type":"save","name":"ipc-doc-draft"}
```

### 3.7 resume

从已存会话恢复历史。对应 TUI 的 `/resume` 命令。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"resume"` |
| `idOrName` | string | 是 | 会话 ID 或会话名（CLI 优先 ID 精确匹配，退化 name 大小写不敏感） |

JSON 示例：
```json
{"id":"req-resume-001","type":"resume","idOrName":"ipc-doc-draft"}
```

### 3.8 list_sessions

列出所有已存会话。对应 TUI 的 `/sessions` 命令。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"list_sessions"` |

JSON 示例：
```json
{"id":"req-list-001","type":"list_sessions"}
```

### 3.9 checkpoint

把当前会话的决策记录快照到磁盘。对应 TUI 的 `/checkpoint` 命令。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"checkpoint"` |

JSON 示例：
```json
{"id":"req-checkpoint-001","type":"checkpoint"}
```

### 3.10 compact

手动触发当前会话历史压缩。对应 TUI 的 `/compact` 命令。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"compact"` |

JSON 示例：
```json
{"id":"req-compact-001","type":"compact"}
```

### 3.11 shutdown

请求 CLI 优雅退出。对应 TUI 的 `/exit`。CLI 收到后走 §8 的退出流程。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 请求 ID |
| `type` | string | 是 | 固定 `"shutdown"` |

JSON 示例：
```json
{"id":"req-shutdown-001","type":"shutdown"}
```

---

## 4. 事件类 schema（CLI -> 插件，stdout）

事件分三类：
- **请求回执**（`result` / `error`）：带 `id` 字段，关联某个请求
- **流式事件**（`chunk` / `trace` / `session_saved` / ...）：不带 `id`，CLI 主动推
- **调度通知**（`wakeup_event`，§4.10）：不带 `id`，由 CLI 调度子系统按 cron / wakeup 到期主动推；fire-and-forget 语义，详见 §9

### 4.1 hello_ack

见 §2.3。

### 4.2 chunk

agent 流式输出的一帧。`kind` 字段决定其余字段语义。chunk 子类对齐 `ClawCode.Core.Models.AgentStreamChunk` 的 8 个子类。

#### 4.2.1 chunk / text

模型吐出的文本片段。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"chunk"` |
| `kind` | string | 是 | 固定 `"text"` |
| `content` | string | 是 | 文本片段（可能是单字/单词/token） |

JSON 示例：
```json
{"type":"chunk","kind":"text","content":"hello"}
```

#### 4.2.2 chunk / reasoning

模型推理/思考内容（chain-of-thought）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"chunk"` |
| `kind` | string | 是 | 固定 `"reasoning"` |
| `content` | string | 是 | 推理片段 |

JSON 示例：
```json
{"type":"chunk","kind":"reasoning","content":"先看看现有结构..."}
```

#### 4.2.3 chunk / usage

Token 用量（增量或汇总，由 provider 决定）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"chunk"` |
| `kind` | string | 是 | 固定 `"usage"` |
| `inputTokens` | int | 是 | 输入 token 数 |
| `outputTokens` | int | 是 | 输出 token 数 |
| `totalTokens` | int | 是 | 总 token 数 |

JSON 示例：
```json
{"type":"chunk","kind":"usage","inputTokens":120,"outputTokens":35,"totalTokens":155}
```

> 注：`AgentStreamChunk.Usage` 类的字段名为 `total_tokens`（保持与 MAF 一致），但 IPC wire 字段命名为 `totalTokens`（驼峰，与协议其余字段一致）。CLI 侧负责映射。

#### 4.2.4 chunk / tool_call

模型决定调用某个工具（执行前）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"chunk"` |
| `kind` | string | 是 | 固定 `"tool_call"` |
| `toolName` | string | 是 | 工具名 |
| `argumentsJson` | string | 是 | 工具参数的 JSON 字符串（原样透传，不二次解析） |

JSON 示例：
```json
{"type":"chunk","kind":"tool_call","toolName":"BashTool","argumentsJson":"{\"command\":\"git status\"}"}
```

#### 4.2.5 chunk / tool_result

工具执行完成，结果回来。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"chunk"` |
| `kind` | string | 是 | 固定 `"tool_result"` |
| `toolName` | string | 是 | 工具名 |
| `resultText` | string | 是 | 工具输出文本（CLI 内部已做截断，避免单帧过大） |
| `isSuccess` | bool | 是 | `true` 表示成功，`false` 表示工具抛错 |

JSON 示例：
```json
{"type":"chunk","kind":"tool_result","toolName":"BashTool","resultText":"On branch master\n...","isSuccess":true}
```

#### 4.2.6 chunk / turn_complete

本轮（一次 user 输入）结束，流终止。后续若插件再发 `send`，开启下一轮。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"chunk"` |
| `kind` | string | 是 | 固定 `"turn_complete"` |

JSON 示例：
```json
{"type":"chunk","kind":"turn_complete"}
```

#### 4.2.7 chunk / auto_retry

模型把工具调用泄漏成 native XML，运行时合成失败 ToolResult 后正通知 LLM 重试。插件可显示"[Auto-Retry]"状态条。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"chunk"` |
| `kind` | string | 是 | 固定 `"auto_retry"` |
| `reason` | string | 是 | 简述原因（如 `"first-round leakage"` / `"second-round still leaked"`），不携带 LLM 原始内容 |

JSON 示例：
```json
{"type":"chunk","kind":"auto_retry","reason":"first-round leakage"}
```

#### 4.2.8 chunk / input_request

agent 中途向用户请求审批。**协议 wire 上不发 `Source` 字段**（见 §6）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"chunk"` |
| `kind` | string | 是 | 固定 `"input_request"` |
| `requestId` | string | 是 | 关联键，对应 `approve.request_id`（来自 MAF `ToolApprovalRequestContent.RequestId`） |
| `toolName` | string | 是 | 要审批的工具名 |
| `argsJson` | string | 是 | 工具参数 JSON 字符串（原样透传） |
| `promptText` | string\|null | 否 | 额外人类可读提示，可空（预留给 MCP elicitation / 结构化输入） |
| `options` | string[] | 是 | 固定为 `["approve","deny","always_approve_tool","always_approve_tool_with_args"]`，告诉插件可选项 |

JSON 示例：
```json
{
  "type": "chunk",
  "kind": "input_request",
  "requestId": "af-req-7f3a2b",
  "toolName": "BashTool",
  "argsJson": "{\"command\":\"rm -rf node_modules\"}",
  "promptText": null,
  "options": ["approve","deny","always_approve_tool","always_approve_tool_with_args"]
}
```

### 4.3 trace

框架运行期主动发出的事件，对齐 `ClawCode.Core.Observability.FrameworkEvent` 子类。插件可用于驱动 trace 面板或做调试视图。

> 注：FrameworkEvent 实际有 14 个子类，本协议仅规范最核心的 9 个（与 TUI TracePanel 已展示的对齐）。其余 5 个（`BackgroundTaskLaunched` / `BackgroundTaskCompleted` / `PlanModeEntered` / `PlanModeApprovalRequested` / `PlanModeExited`）后续按需补字段表。

`event` 字段取值与对应字段：

#### 4.3.1 trace / session_started

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"session_started"` |
| `agentId` | string | 是 | Agent ID |
| `sessionId` | string | 是 | Session ID |

JSON 示例：
```json
{"type":"trace","event":"session_started","agentId":"agent-1","sessionId":"sess-abc123"}
```

#### 4.3.2 trace / text_emitted

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"text_emitted"` |
| `content` | string | 是 | 文本片段（用于 trace，不阻塞主输出） |

JSON 示例：
```json
{"type":"trace","event":"text_emitted","content":"hello"}
```

#### 4.3.3 trace / tool_invoking

即将调用某个工具（审批前触发）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"tool_invoking"` |
| `toolName` | string | 是 | 工具名 |
| `argumentsJson` | string | 是 | 参数 JSON 字符串 |

JSON 示例：
```json
{"type":"trace","event":"tool_invoking","toolName":"BashTool","argumentsJson":"{\"command\":\"ls\"}"}
```

#### 4.3.4 trace / tool_completed

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"tool_completed"` |
| `toolName` | string | 是 | 工具名 |
| `isError` | bool | 是 | 是否出错 |
| `elapsedMs` | long | 是 | 耗时（毫秒） |

JSON 示例：
```json
{"type":"trace","event":"tool_completed","toolName":"BashTool","isError":false,"elapsedMs":42}
```

#### 4.3.5 trace / awaiting_approval

工具调用进入同步审批环节（`IFrameworkApprovalCallback`，区别于流式 `input_request_emitted`）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"awaiting_approval"` |
| `toolName` | string | 是 | 工具名 |
| `argumentsJson` | string | 是 | 参数 JSON 字符串 |

JSON 示例：
```json
{"type":"trace","event":"awaiting_approval","toolName":"EditFileTool","argumentsJson":"{\"path\":\"/etc/hosts\"}"}
```

#### 4.3.6 trace / approval_resolved

同步审批结果。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"approval_resolved"` |
| `toolName` | string | 是 | 工具名 |
| `approved` | bool | 是 | 是否放行 |

JSON 示例：
```json
{"type":"trace","event":"approval_resolved","toolName":"EditFileTool","approved":false}
```

#### 4.3.7 trace / input_request_emitted

agent 流出 InputRequest chunk，挂起等待用户响应（流式挂起-恢复模型的信号）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"input_request_emitted"` |
| `requestId` | string | 是 | 关联键，与 `chunk` `input_request` 的 `requestId` 一致 |
| `toolName` | string | 是 | 工具名 |

JSON 示例：
```json
{"type":"trace","event":"input_request_emitted","requestId":"af-req-7f3a2b","toolName":"BashTool"}
```

#### 4.3.8 trace / input_request_resolved

用户对 InputRequest 的响应已收到，agent 恢复执行。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"input_request_resolved"` |
| `requestId` | string | 是 | 关联键 |
| `outcome` | string | 是 | 取值 `"approved"` / `"rejected"` / `"auto-denied"`（policy.Deny 自动拒绝） |

JSON 示例：
```json
{"type":"trace","event":"input_request_resolved","requestId":"af-req-7f3a2b","outcome":"approved"}
```

#### 4.3.9 trace / decision_recorded

框架内部决策记录（policy 评估 / 审批放行 / 工具执行结果等），粒度比工具事件更细。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"trace"` |
| `event` | string | 是 | 固定 `"decision_recorded"` |
| `decision` | string | 是 | 决策点标识（点分路径，如 `"policy.evaluate"` / `"approval.outside-workspace"` / `"tool.execute"`） |
| `context` | string | 是 | 上下文（工具名 + 关键参数） |
| `outcome` | string | 是 | 结果（`allowed` / `denied` / `approved` / `rejected` / `success` / `error` 等，自由字符串） |
| `durationMs` | int | 是 | 耗时（毫秒），0 表示不计 |

JSON 示例：
```json
{"type":"trace","event":"decision_recorded","decision":"approval.outside-workspace","context":"read -> /etc/hosts","outcome":"rejected","durationMs":0}
```

### 4.4 session_saved

`save` 请求成功后的回执事件，附带新写入的会话 ID 与名字。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"session_saved"` |
| `sessionId` | string | 是 | 会话 ID（对齐 `SessionFile.Id`） |
| `name` | string\|null | 否 | 会话名（缺省时为 null 或空串） |

JSON 示例：
```json
{"type":"session_saved","sessionId":"sess-abc123","name":"ipc-doc-draft"}
```

### 4.5 sessions_listed

`list_sessions` 请求成功后的回执事件，附带会话列表（对齐 `SessionListItem` 字段，按 `updatedAt` 倒序）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"sessions_listed"` |
| `sessions` | object[] | 是 | 会话列表，元素结构见下 |

`sessions` 元素字段表：

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 会话 ID |
| `name` | string | 是 | 会话名（可空串） |
| `createdAt` | string | 是 | 创建时间，ISO-8601 UTC |
| `updatedAt` | string | 是 | 更新时间，ISO-8601 UTC |
| `model` | string | 是 | 模型名 |
| `sizeBytes` | long | 是 | 文件字节数 |

JSON 示例：
```json
{
  "type": "sessions_listed",
  "sessions": [
    {"id":"sess-abc123","name":"ipc-doc-draft","createdAt":"2026-07-15T08:30:00Z","updatedAt":"2026-07-15T09:12:34Z","model":"gpt-4o","sizeBytes":45678},
    {"id":"sess-def456","name":"","createdAt":"2026-07-14T10:00:00Z","updatedAt":"2026-07-14T11:00:00Z","model":"gpt-4o","sizeBytes":12345}
  ]
}
```

### 4.6 checkpoint_written

`checkpoint` 请求成功后的回执事件，附带给定的 markdown 文件路径（对齐 `DecisionLogStore.Write` 返回值）。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"checkpoint_written"` |
| `path` | string | 是 | 落盘的 markdown 文件绝对路径 |

JSON 示例：
```json
{"type":"checkpoint_written","path":"C:\\Users\\user\\.clawcode\\checkpoints\\sess-abc1-20260715-091234.md"}
```

### 4.7 compacted

`compact` 请求成功后的回执事件，对齐 `IClawAgent.CompactAsync` 返回的 `CompactResult`。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"compacted"` |
| `before` | int | 是 | 压缩前消息数 |
| `after` | int | 是 | 压缩后消息数 |
| `strategy` | string | 是 | 策略名，取值 `"truncate"` / `"llm"` / `"off"` / `"no session"` / `"no in-memory history"` / `"error"` |

JSON 示例：
```json
{"type":"compacted","before":42,"after":10,"strategy":"llm"}
```

### 4.8 result

每个请求的最终回执（除 `hello` 走 `hello_ack` 外）。成功与失败两种形态。

#### 4.8.1 成功

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 关联的请求 ID |
| `type` | string | 是 | 固定 `"result"` |
| `ok` | bool | 是 | 固定 `true` |

JSON 示例：
```json
{"id":"req-save-001","type":"result","ok":true}
```

#### 4.8.2 失败

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `id` | string | 是 | 关联的请求 ID |
| `type` | string | 是 | 固定 `"result"` |
| `ok` | bool | 是 | 固定 `false` |
| `error` | object | 是 | 错误对象 |
| `error.code` | string | 是 | 错误码（见 §5） |
| `error.message` | string | 是 | 人类可读说明 |
| `error.fatal` | bool | 是 | 是否致命（见 §5） |

JSON 示例：
```json
{
  "id": "req-resume-001",
  "type": "result",
  "ok": false,
  "error": {
    "code": "agent_error",
    "message": "session data corrupted",
    "fatal": false
  }
}
```

### 4.9 error

无对应请求 ID 的异常事件，例如 CLI 即将崩溃前奏、协议级错误等。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"error"` |
| `code` | string | 是 | 错误码（见 §5） |
| `message` | string | 是 | 人类可读说明 |
| `fatal` | bool | 是 | 是否致命 |

JSON 示例：
```json
{"type":"error","code":"io_error","message":"stdin pipe closed unexpectedly","fatal":true}
```

### 4.10 wakeup_event

调度子系统（cron / wakeup）到期时主动推的 fire-and-forget 通知。**不带 `id`**，CLI 不会等待插件 ack，也不自动 enqueue 对应 `send` —— 插件层需主动决定是否把 `prompt` 作为新消息发送。详细触发路径与 fire-and-forget 语义见 §9。

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `type` | string | 是 | 固定 `"wakeup_event"` |
| `prompt` | string | 是 | 任务到期的 prompt 文本（可能较长，插件侧自行截断显示） |
| `sourceId` | string | 是 | 任务 ID（`"cron-xxxxxx"` / `"wakeup-xxxxxx"`），用于插件去重或关联已展示条目 |
| `kind` | string | 是 | 取值 `"cron"` 或 `"wakeup"`，让插件用不同图标 / 颜色区分 |

JSON 示例（cron 到期）：
```json
{"type":"wakeup_event","prompt":"每周一早 9 点拉一下上周末的 git log 摘要","sourceId":"cron-a1b2c3","kind":"cron"}
```

JSON 示例（wakeup 到期）：
```json
{"type":"wakeup_event","prompt":"5 分钟后提醒我去看 PR #123","sourceId":"wakeup-d4e5f6","kind":"wakeup"}
```

---

## 5. 错误分级

### 5.1 fatal 语义

| `fatal` | 含义 | 插件建议行为 |
|---------|------|--------------|
| `true` | CLI 不可恢复（如协议不匹配 / stdin 关闭 / 关键资源初始化失败） | 提示用户，尝试重启 CLI（指数退避，最多 3 次，见 §8.3） |
| `false` | 本轮失败但 CLI 仍可用（如 session 解析失败 / MCP 单点出错） | 提示用户，继续接受输入 |

### 5.2 错误码表

| `code` | 典型场景 | `fatal` |
|--------|----------|---------|
| `protocol_mismatch` | `hello.protocolVersion` 与 CLI 支持版本不一致 | `true` |
| `unknown_request` | 请求 `type` 不在已知列表内 | `false`（CLI 容错继续） |
| `bad_json` | stdin 单行 JSON 解析失败 | `false`（CLI 跳过该行继续） |
| `unknown_request_id` | `approve.request_id` 在 CLI 内存缓存中找不到（如已被取消 / 已超时 / 不存在） | `false` |
| `agent_error` | agent 内部异常（LLM 401 / 429 / 5xx / 网络异常 / session 损坏等） | 视异常而定，多数 `false` |
| `io_error` | stdin/stdout 管道异常、磁盘读写失败 | `true` |
| `mcp_error` | MCP server 连接/调用异常 | `false`（单点失败不影响整体） |
| `not_ready` | 握手前发了非 `hello` 请求 | `false` |
| `invalid_state` | 请求与当前 agent 状态不匹配（如无活跃 session 时 `compact`） | `false` |
| `internal_error` | 兜底未分类异常 | 视情况而定 |

### 5.3 错误事件示例

握手前发 send：
```json
{"type":"error","code":"not_ready","message":"hello handshake required before any other request","fatal":false}
```

approve 时 request_id 已失效：
```json
{
  "id": "req-approve-001",
  "type": "result",
  "ok": false,
  "error": {
    "code": "unknown_request_id",
    "message": "request_id 'af-req-7f3a2b' not found (canceled or expired)",
    "fatal": false
  }
}
```

---

## 6. Source 关联策略（关键章节）

### 6.1 核心原则

**CLI 持有 `ToolApprovalRequestContent.Source` 对象，插件只发 `requestId + decision`。**

Source 是 MAF 的进程内对象（`Microsoft.Agents.AI.ToolApprovalRequestContent`），携带原始 FunctionCallContent、ToolName、Arguments 等上下文。它**不跨进程序列化**——协议 wire 上的 `chunk` `input_request` 事件**不含 Source 字段**，只发 `requestId`。

插件收到 `input_request` 后展示审批 UI；用户决定后，插件发 `approve` 请求，仅带 `request_id` 与 `decision`。CLI 用 `request_id` 在内存缓存中查回 Source 对象，调用对应 MAF 扩展方法构造 `InputResponseContent`，恢复挂起的 agent。

### 6.2 CLI 内存缓存：单槽即可

MAF 的 `ToolApprovalAgent` 一次只 yield 一个 InputRequest 给调用方。多余的请求存到 `state.QueuedApprovalRequests` 队列里，等当前请求被响应后才出队下一个。

源码证据 — `D:\code\mafsource\agent-framework\dotnet\src\Microsoft.Agents.AI\Harness\ToolApproval\ToolApprovalAgent.cs:255-263`：

```csharp
// 5. Queue excess unapproved requests and yield only the first to the caller.
if (unapproved.Count > 1)
{
    state.QueuedApprovalRequests.AddRange(unapproved.GetRange(1, unapproved.Count - 1));
}

this._sessionState.SaveState(session, state);
yield return new AgentResponseUpdate(ChatRole.Assistant, [unapproved[0]]);
yield break;
```

证明：
- `unapproved[0]` 是当前 yield 给调用方的唯一一个 InputRequest
- 其余的 `unapproved[1..]` 被加到 `state.QueuedApprovalRequests` 队列
- `yield break` 立即结束本轮流，等调用方调 `ContinueAsync` 恢复

下一轮 `ContinueAsync` 时，MAF 从队列头取出下一个：

源码证据 — `D:\code\mafsource\agent-framework\dotnet\src\Microsoft.Agents.AI\Harness\ToolApproval\ToolApprovalAgent.cs:371-388`：

```csharp
if (state.QueuedApprovalRequests.Count > 0)
{
    CollectApprovalResponsesFromMessages(callerMessages, state);
    await this.DrainAutoApprovableFromQueueAsync(state).ConfigureAwait(false);

    if (state.QueuedApprovalRequests.Count > 0)
    {
        var next = state.QueuedApprovalRequests[0];
        state.QueuedApprovalRequests.RemoveAt(0);
        this._sessionState.SaveState(session, state);
        return (state, callerMessages, next);
    }
}
```

因此：**任意时刻，CLI 进程内最多只有一个 InputRequest 处于"已 yield 但未响应"状态**。IPC 侧只需单槽缓存即可（一个字段 `_pendingSource`，存最近一次的 `ToolApprovalRequestContent`）。

### 6.3 decision -> MAF 扩展方法映射

CLI 收到 `approve` 请求后，用 `request_id` 查到缓存的 Source，按 `decision` 调用对应扩展方法构造 `InputResponseContent`，再调 `IClawAgent.ContinueAsync(response, ct)` 恢复 agent：

| `decision` | MAF 扩展方法调用 | 返回类型 |
|------|------|------|
| `"approve"` | `source.CreateResponse(approved: true, reason)` | `ToolApprovalResponseContent` |
| `"deny"` | `source.CreateResponse(approved: false, reason)` | `ToolApprovalResponseContent` |
| `"always_approve_tool"` | `source.CreateAlwaysApproveToolResponse(reason)` | `AlwaysApproveToolApprovalResponseContent` |
| `"always_approve_tool_with_args"` | `source.CreateAlwaysApproveToolWithArgumentsResponse(reason)` | `AlwaysApproveToolApprovalResponseContent` |

扩展方法签名（已验证）：

- `D:\code\mafsource\agent-framework\dotnet\src\Microsoft.Agents.AI\Harness\ToolApproval\ToolApprovalRequestContentExtensions.cs:30` — `CreateAlwaysApproveToolResponse(this ToolApprovalRequestContent request, string? reason = null)`
- 同文件 `:54` — `CreateAlwaysApproveToolWithArgumentsResponse(this ToolApprovalRequestContent request, string? reason = null)`
- `CreateResponse(approved, reason)` 是 MAF 在 `ToolApprovalRequestContent` 本身定义的实例方法（不是扩展），见 `Microsoft.Agents.AI` 命名空间

CLI 现有 TUI 实现已用同一套映射（`d:\code\ClawCode\src\ClawCode.TUI\Rendering\ChatDisplay.cs:311-317`）：

```csharp
return choice[0] switch
{
    'y' => req.Source.CreateResponse(approved: true, reason: null),
    'a' => req.Source.CreateAlwaysApproveToolResponse(),
    'A' => req.Source.CreateAlwaysApproveToolWithArgumentsResponse(),
    _ => req.Source.CreateResponse(approved: false, reason: "user denied"),
};
```

IPC 侧实现等价于把这 4 条分支按 `decision` 字段重新路由，逻辑不变。

### 6.4 为何不跨进程重建 Source

参考反例 — MAF Foundry Hosting 的 `InputConverter`：

`D:\code\mafsource\agent-framework\dotnet\src\Microsoft.Agents.AI.Foundry.Hosting\InputConverter.cs:226-258`：

```csharp
private static ChatMessage ConvertMcpApprovalRequest(string id, string name, string? arguments)
{
    var functionCall = new FunctionCallContent(id, name, ParseFunctionArgumentsObject(arguments));
    return new ChatMessage(
        ChatRole.Assistant,
        [new ToolApprovalRequestContent(id, functionCall)]);
}

private static ChatMessage ConvertMcpApprovalResponse(string approvalRequestId, bool approve, AgentSessionStateBag? stateBag)
{
    var entry = ToolApprovalIdMap.ResolveEntry(stateBag, approvalRequestId)
        ?? throw new InvalidOperationException(
            $"No approval mapping recorded for wire id '{approvalRequestId}'.");

    var functionCall = new FunctionCallContent(
        entry.CallId,
        entry.Name,
        ParseFunctionArgumentsObject(entry.Arguments));

    return new ChatMessage(
        ChatRole.User,
        [new ToolApprovalResponseContent(entry.AfRequestId, approve, functionCall)]);
}
```

**Foundry 必须重建 Source 是因为它从网络协议（wire item）拿到的是字符串 `id` / `name` / `arguments`，进程内根本没有 Source 对象**。所以它需要：
1. `ToolApprovalIdMap` 把 wire id 映射回 `AfRequestId` / `CallId` / `Name` / `Arguments`
2. 重新构造 `FunctionCallContent`
3. 再构造 `ToolApprovalRequestContent`

这套机制是 Foundry 这种"无状态网关"模型的代价。**ClawCode CLI 持有进程内的 Source 对象，不需要重建**——直接缓存指针、按 `request_id` 查回即可。重建不仅多此一举，还可能丢失 Source 上的额外字段（如 MAF 内部状态）。

### 6.5 /resume 跨进程重启场景的边界

MAF 的 `QueuedApprovalRequests` 存在 `ToolApprovalState` 里，会随 session state bag 持久化（`_sessionState.SaveState(session, state)`）。`/save` 后 `/resume` 时，已入队但未 dequeue 的请求会被恢复，可以继续审批。

**但已 dequeue 但未响应的 Source 对象不会持久化** —— MAF 把它 yield 给调用方后就从队列移除了，调用方（ClawCode CLI）拿到的是进程内引用。如果 CLI 在用户响应前崩溃，这个 Source 就丢了。

这是 MAF 的固有行为，**IPC 协议不解决**：

- `/resume` 场景下，若上次崩溃前有未响应的 InputRequest，恢复后 agent 会卡在"等待一个永远不来的响应"状态
- 用户视角：插件看到 agent 不再产出 chunk，需要发 `cancel` 或 `reset`
- 后续若要支持跨重启恢复，需 ClawCode 侧自己持久化 Source（额外存储 request_id -> 序列化 FunctionCallContent 的映射），但这超出本协议范围

---

## 7. 取消语义

### 7.1 cancel 触发链路

插件发 `cancel` 请求后，CLI 内部按以下顺序处理：

1. CLI 触发当前轮的 `CancellationTokenSource.Cancel()`
2. 取消信号透传到 `IClawAgent.SendAsync(userMessage, ct)` / `ContinueAsync(response, ct)` 的 `ct` 参数
3. MAF 内部的 LLM 流立即中断（HTTP 请求 aborted）
4. 中断后 CLI 发 `result` 回执：

```json
{"id":"req-cancel-001","type":"result","ok":true}
```

**被取消不算错误**，`ok` 为 `true`，不带 `error` 字段。

### 7.2 取消时正处于 InputRequest 挂起状态

如果 cancel 时 agent 处于 `HasPendingInputRequest == true`（即已 yield 一个 InputRequest 但用户未审批）：

1. CLI 丢弃内存中的 Source 缓存（单槽置空）
2. CLI 不调 `ContinueAsync`（不响应该 InputRequest）
3. CLI 发 `result` 回执 `ok:true`
4. 此时 agent 处于"已挂起但无 Source 可恢复"的状态——MAF 内部 `QueuedApprovalRequests` 仍可能有积压

**插件侧建议**：cancel 后紧接着发 `reset`，避免 agent 卡在半挂起状态。或者用户视角提示"已取消，建议 /reset 开新会话"。

### 7.3 cancel 与正在进行的 chunk 流

如果 cancel 时正在推 `chunk` 事件（流式输出中途）：

1. MAF 流立即抛 `OperationCanceledException`
2. CLI 捕获异常，**不**当作 error 处理
3. CLI 不再推任何 `chunk` 事件
4. CLI 推一个 `chunk` `kind:"turn_complete"`（让插件 UI 知道本轮结束）—— **可选**，由 CLI 实现决定
5. CLI 推 `result` `ok:true`

> 实现注记：是否在 cancel 后补一个 `turn_complete` 由 CLI 实现决定。插件侧应当容错处理"cancel 后无 turn_complete 直接 result"的情况。

### 7.4 cancel 不会取消已发出的请求回执

cancel 只针对当前正在进行的 `send` / `approve`。已发出 `result` 的请求（如已成功的 `save`）不受影响。

---

## 8. 生命周期

### 8.1 CLI 启动流程

```
插件 spawn clawcode CLI
    |
    v
CLI 启动 (load config / init agent / start trace pump)
    |
    v
插件发 hello
    |
    v
CLI 回 hello_ack
    |
    v
协议进入正常工作状态
```

### 8.2 优雅退出顺序

CLI 收到 stdin EOF 或 `shutdown` 请求时，按以下顺序退出（参考 `ChatLoop.DisposeAsync`）：

1. **停止接收新请求**：忽略 stdin 后续输入
2. **dispose agent**：`IClawAgent.DisposeAsync()` —— 内部 cancel 当前流，释放 MAF session
3. **停 trace pump**：独立 `CancellationTokenSource`（不与主循环共用 ct），cancel + await 后台 pump 任务
4. **dispose mcpSession**：关闭所有 MCP server 连接
5. **dispose webHttp**：释放 HTTP 客户端资源
6. **进程退出**：exit code 0

> 顺序原则：先停业务层（agent），再停观测层（trace pump），最后停基础设施（mcp / http）。trace pump 独立 cts 是为了让 agent dispose 时还能推最后几条事件，避免丢失尾部 trace。

### 8.3 插件关闭流程

插件自身关闭（用户关闭 VSCode / 插件禁用）时：

1. 发 `shutdown` 请求给 CLI
2. 等待 CLI 进程退出，**超时 5 秒**
3. 5 秒未退出则发送 SIGTERM（Windows 下等同 `taskkill`，等价于关闭主窗口）
4. 再等 **2 秒**，仍未退出则发送 SIGKILL（`taskkill /F`）
5. 最终仍存活则放弃，记录错误日志

```
shutdown -> 5s -> SIGTERM -> 2s -> SIGKILL
```

### 8.4 CLI 崩溃检测与自动重启

插件通过子进程 exit 事件检测 CLI 崩溃（非正常 shutdown 引发的退出）。崩溃后：

1. **指数退避重启**：间隔 1s -> 2s -> 4s，最多 3 次
2. 每次重启后重新走 `hello` 握手
3. 握手失败或 3 次重启均失败，提示用户"CLI 异常退出，请检查日志"
4. 重启后**不**自动恢复之前的会话（用户需手动 `/resume`）—— 避免崩溃会话再次崩溃

### 8.5 stdin EOF 处理

CLI 监听 stdin EOF（管道关闭）作为隐式 shutdown 信号：

- 触发与 §8.2 相同的优雅退出流程
- 不发 `result` 回执（因为没有任何请求 ID 关联）
- 进程正常 exit 0

插件侧主动关闭 stdin 也会触发此路径——比 `shutdown` 请求更直接，但**不推荐**（无法触发 agent auto-save 等尾部动作）。

### 8.6 状态转换图

```
              spawn
                |
                v
        [STARTING] --- hello --> [READY]
                                  /  |  \
                            send /   |   \ shutdown
                                v    v    v
                          [STREAMING] [IDLE] [SHUTTING_DOWN]
                                |    ^           |
                        input_req|   |result     |
                                v    |           v
                          [AWAITING_APPROVAL]    |
                                |                 |
                            approve               |
                                |                 v
                                --------> [READY] -> exit
```

---

## 9. 调度子系统（Scheduling Subsystem）

调度子系统负责托管 cron jobs / wakeups / monitors 三类后台任务，由 `SchedulingRegistry` 中心注册表统一管理。本节聚焦它在 IPC 协议层暴露的契约 —— 即 `wakeup_event` 事件（§4.10）的触发路径与语义。

### 9.1 触发路径

`SchedulingRegistry.TickAsync` 每秒（`PeriodicTimer`）扫描三类任务，对到期的 cron / wakeup 调用注入器发 fire 通知。IPC 宿主用 `IpcAgentInjector`（实现 `IAgentInjector`）把 `(prompt, sourceId, kind)` 包成 `WakeupEventMessage`，经 `IpcProtocolWriter.Write` 同步重载推到 stdout（writer 内部加锁 + flush）。

```
SchedulingRegistry.TickAsync (1Hz loop)
  ├─ wakeup 到期 -> IAgentInjector.InjectAsync(prompt, "wakeup", id)
  └─ cron   到期 -> IAgentInjector.InjectAsync(prompt, "cron",   id)
                              |
                              v
                  IpcAgentInjector.InjectAsync
                              |
                              v
                  IpcProtocolWriter.Write(new WakeupEventMessage(...))
                              |
                              v
                  stdout: {"type":"wakeup_event","prompt":...,"sourceId":...,"kind":...}
```

源码定位：

- `src/ClawCode.Agents/Scheduling/SchedulingRegistry.cs:423-498` —— `TickAsync` 三段循环（wakeup → cron → monitor cleanup）
- `src/ClawCode.Host/Ipc/IpcAgentInjector.cs:30-44` —— `InjectAsync` 把 (prompt, kind, sourceId) 包成 `WakeupEventMessage` 推 stdout
- `src/ClawCode.Host/Ipc/IpcMessageTypes.cs:289` —— `WakeupEventMessage(Prompt, SourceId, Kind)` record 定义
- `src/ClawCode.Host/Ipc/IpcMessageTypes.cs:161` —— `[JsonDerivedType(typeof(WakeupEventMessage), "wakeup_event")]` 多态注册

> `monitors` **不**走 `wakeup_event` 协议——它由 `MonitorTool` 自己 background poll 拉取 `SchedulingRegistry.TryGetMonitorSnapshot`（`src/ClawCode.Agents/Scheduling/SchedulingRegistry.cs:295-313`），是 tool-internal 路径，不暴露在 IPC 协议层。

### 9.2 fire-and-forget 语义

`wakeup_event` 是**单向通知**，CLI 不会等待插件 ack，也不会自动把 `prompt` 包装成 `send` 推入 agent 流。具体边界：

| 行为 | 是否在协议层 | 说明 |
|------|--------------|------|
| CLI 推 `wakeup_event` | 是 | fire 时刻立即推 stdout（一行 NDJSON） |
| 等待插件 ack | 否 | 没有 `wakeup_event_ack` / `result` 回执 |
| 自动 enqueue 对应 `send` | 否 | CLI 不会替用户决定是否把 prompt 喂给 agent |
| 重发 / 重试 | 否 | 推送失败（管道断 / 进程退出中）由 `IpcAgentInjector` try/catch 兜底，仅写 stderr 诊断，不影响后续 tick |
| 一对一关联 | 否 | 插件可以忽略 / 弹窗 / 主动 send，由插件自己负责；CLI 不维护 wakeup_event 与 send 的对应关系 |

**为什么不做自动注入**：cron / wakeup 任务在 `Phase 6 调度子系统` 之前是同步等待用户后续操作的；自动 enqueue 会越过用户对 `ToolApprovalAgent` 的审批流（见 §6），与现有权限模型冲突。设计原则是"通知 + 用户主动选择"。

### 9.3 插件层决策契约

插件收到 `wakeup_event` 后，应自行决定如何呈现与是否触发 `send`。常见做法（**协议层不强制**，由插件实现选择）：

1. **忽略**：cron 任务用户不希望被打扰时，插件记录 `sourceId` 后直接丢弃。
2. **弹窗 + 等待用户确认**：VSCode 弹 notification，用户点"查看"才发 `send`。
3. **自动 send（用户配置允许时）**：插件 settings 里开"auto-resume scheduled prompts"，收到即发 `send`。
4. **去重**：同一 `sourceId` 重复 fire（如重连后 tick 补发）时，插件按 `sourceId` 去重。

> 协议层**不**假设插件一定会对 `wakeup_event` 做任何反应。插件决策细节参见各插件实现文档（VSCode / TUI）。

### 9.4 协议层不变性

下列边界由协议层保证，**插件可以信赖**：

- `wakeup_event` 顶层 `type` 字段固定为 `"wakeup_event"`，与 `chunk` 流的 `kind` 字段不混淆（见 §4.10 字段表）。
- `prompt` / `sourceId` / `kind` 三个字段必填；`sourceId` 由 CLI `SchedulingRegistry.GenerateId` 生成（`"cron-xxxxxx"` / `"wakeup-xxxxxx"` 6 位 base36 后缀），插件可作为去重 key。
- `kind` 取值集合固定为 `{"cron", "wakeup"}`，由 `IpcAgentInjector.InjectAsync` 第二个参数约束。
- 推 `wakeup_event` 时若 stdout 管道已断，写入会失败但**不**抛（`IpcAgentInjector` 兜底 catch），tick loop 不会因 IO 异常挂掉。

---

## 实现约束

### CLI 侧

1. **stdout 必须加锁**：多线程并发推 chunk / trace 事件时，用 `lock` 或 `SemaphoreSlim` 串行化每行写入。半行交错会让 NDJSON 解析失败。
2. **stdin 按行读**：用 `Console.In.ReadLineAsync()` 或 `StreamReader.ReadLineAsync()`，逐行解析。**不要**用缓冲区读字节再切分——容易在边界丢数据。
3. **JSON 序列化必须不带缩进**：每行单对象，紧凑输出（`JsonSerializerOptions { WriteIndented = false }`）。
4. **UTF-8 不带 BOM**：`new UTF8Encoding(false)`，避免首字节 `﻿` 让插件 JSON 解析器报错。
5. **行尾用 `\n`**：`Console.Out.NewLine = "\n"`，或写完对象后显式写 `\n`。**不**用 `Environment.NewLine`（Windows 上是 `\r\n`）。
6. **请求处理串行化**：同一时刻只处理一个请求；新请求到达时若上一个未完成，要么排队要么回 `error` `invalid_state`。**禁止**并发执行两个 `send`。
7. **result 回执必发**：除 `hello` 外，每个请求必须有且仅有一次 `result`（成功或失败）。插件靠 `result` 知道请求已处理完。
8. **超时**：CLI 不主动超时请求——LLM 调用可能很慢（分钟级）。插件侧若要超时，自己发 `cancel`。
9. **agent 异常包装**：`IClawAgent.SendAsync` 抛异常时，CLI 必须捕获并包装成 `result` `ok:false` + `error` 对象，**不**让异常冒泡到进程级（否则 CLI 崩溃）。
10. **trace pump 独立 cts**：与主循环的 ct 解耦，dispose 时按 §8.2 顺序清理。

### 插件侧

1. **stdin 写入加锁**：同 CLI 侧，多线程并发写时串行化。
2. **stdout 按行读**：用 `childProcess.stdout.readline()` 逐行读，**不要**缓冲整个输出再解析。
3. **请求 ID 全局唯一**：用 UUID 或递增序号，避免与并发请求撞 ID。
4. **请求-回执配对**：维护 `id -> Promise` 映射，收到 `result` 时 resolve 对应 Promise。超时（默认 60s）后 reject。
5. **streaming chunk 顺序保证**：stdout 是单流顺序的，插件按到达顺序处理 chunk，不并发。
6. **InputRequest 挂起态**：收到 `chunk` `input_request` 后，标记当前为"等待审批"状态，UI 上禁用 send 输入框（或允许 send 但排队）。
7. **退出流程**：按 §8.3 严格执行 shutdown -> 5s -> SIGTERM -> 2s -> SIGKILL。**不**直接 kill。
8. **崩溃恢复**：监听子进程 exit 事件，按 §8.4 指数退避重启。
9. **stderr 单独通道**：把 stderr 重定向到独立的输出通道（如 VSCode OutputChannel "ClawCode Logs"），**不**混入 stdout 解析。
10. **不支持 LSP**：**不**用 `vscode-languageclient`（D8），LSP 是请求-响应模型，不适合 NDJSON 流式。直接用 `child_process.spawn`。

---

## 反模式

下列做法**明确禁止**，写实现时务必避免：

1. **跨行 JSON**：单 JSON 对象必须在一行内完整。**禁止**把一个 chunk 拆成多行，或用 `Content-Length: NNN\r\n\r\n` 之类的分帧——这不是 LSP。
2. **stdout 混人类日志**：**禁止** `Console.WriteLine("加载配置...")` 直接到 stdout。日志走 stderr 或独立 trace 通道。
3. **协议 wire 上传 Source**：**禁止**把 `ToolApprovalRequestContent` 对象序列化到 `chunk` `input_request` 事件里。wire 上只有 `requestId` + 元信息（toolName / argsJson）。
4. **跨进程重建 Source**：**禁止**插件侧构造 `ToolApprovalRequestContent` 再传给 CLI。CLI 持有 Source，插件只发 decision。
5. **agentConfigSnapshot 含 ApiKey 明文**：**禁止**回传 API Key 字符串。`hasApiKey: bool` 是布尔标志，**不**是 Key 本身。
6. **使用 vscode-languageclient**：**禁止**用 LSP client 框架。NDJSON 不是 LSP，LSP 的请求-响应模型不匹配流式 chunk。
7. **取消算错误**：**禁止** cancel 后回 `result` `ok:false`。被取消是正常状态，`ok:true`。
8. **并发 send**：**禁止**同时发两个 `send` 请求。CLI 单 agent 实例不支持并发流。
9. **不发 result 回执**：**禁止**请求处理完不发 `result`。插件靠 `result` 释放 Promise。
10. **跳过 hello 直接 send**：**禁止**握手前发其他请求。CLI 会回 `error` `not_ready`，且状态机不变。
11. **跨重启假设 Source 持久化**：**禁止**假设 `/resume` 后未响应的 InputRequest 还能继续审批（见 §6.5）。这是 MAF 固有限制，IPC 协议不解决。
12. **stderr 当协议解析**：**禁止**把 stderr 内容当 NDJSON 解析。stderr 是自由文本日志。
13. **CRLF 行尾**：**禁止**用 `\r\n`。统一 `\n`。
14. **BOM 头**：**禁止**输出带 BOM 的 UTF-8。前导 `﻿` 会让 JSON 解析失败。
15. **超大单行**：单行 JSON 建议 < 1 MB。工具结果过大时由 CLI 截断 `resultText`，**不**拆成多行（NDJSON 不支持跨行）。
16. **取消时调 ContinueAsync**：**禁止** cancel 触发 `ContinueAsync`。cancel 是"放弃当前流"，**不**是"用 deny 响应"。丢弃 Source 缓存即可。
17. **用 exit code 区分错误类型**：**禁止**依赖 exit code 区分协议错误 / 崩溃 / 正常退出。exit 0 = 正常，非 0 = 异常（细节看 stderr）。
18. **重试握手**：**禁止**握手失败后自动重试 hello。`protocol_mismatch` 是 fatal，重试无意义——直接提示用户升级。

---

## 附录 A：chunk kind 与 AgentStreamChunk 子类映射

| `chunk.kind` | `AgentStreamChunk` 子类 | 字段 |
|------|------|------|
| `text` | `Text` | `Content` |
| `reasoning` | `Reasoning` | `Content` |
| `usage` | `Usage` | `InputTokens`, `OutputTokens`, `total_tokens` |
| `tool_call` | `ToolCall` | `ToolName`, `ArgumentsJson` |
| `tool_result` | `ToolResult` | `ToolName`, `ResultText`, `IsSuccess` |
| `turn_complete` | `TurnComplete` | (无) |
| `auto_retry` | `AutoRetry` | `Reason` |
| `input_request` | `InputRequest` | `RequestId`, `ToolName`, `ArgsJson`, `Source`(不传 wire), `PromptText` |

> CLI 侧负责把 `AgentStreamChunk` 子类映射到 wire 字段，并**剥除** `Source` 字段（见 §6）。

## 附录 B：trace event 与 FrameworkEvent 子类映射

| `trace.event` | `FrameworkEvent` 子类 | 字段 |
|------|------|------|
| `session_started` | `SessionStarted` | `AgentId`, `SessionId` |
| `text_emitted` | `TextEmitted` | `Content` |
| `tool_invoking` | `ToolInvoking` | `ToolName`, `ArgumentsJson` |
| `tool_completed` | `ToolCompleted` | `ToolName`, `IsError`, `ElapsedMs` |
| `awaiting_approval` | `AwaitingApproval` | `ToolName`, `ArgumentsJson` |
| `approval_resolved` | `ApprovalResolved` | `ToolName`, `Approved` |
| `input_request_emitted` | `InputRequestEmitted` | `RequestId`, `ToolName` |
| `input_request_resolved` | `InputRequestResolved` | `RequestId`, `Outcome` |
| `decision_recorded` | `DecisionRecorded` | `Decision`, `Context`, `Outcome`, `DurationMs` |

> `FrameworkEvent` 实际还有 5 个子类（`BackgroundTaskLaunched` / `BackgroundTaskCompleted` / `PlanModeEntered` / `PlanModeApprovalRequested` / `PlanModeExited`），本协议暂不规范化其 wire 字段，后续按需补充。

## 附录 C：协议版本演进策略

- `protocolVersion` 当前为 `1`
- 后续增加字段时保持向后兼容：新字段必须可空或有默认值
- breaking change 时升 `protocolVersion`，CLI 与插件各自支持多版本协商
- 字段删除视为 breaking change，必须升版本
