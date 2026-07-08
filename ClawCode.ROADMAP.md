# ClawCode 实施路线图

> 学习项目 — 完整复刻 ClawAgent 的 TUI 路径,Gateway 留扩展点。
> 技术栈:.NET 10 + Microsoft.Agents.AI (MAF) 1.11.1 + Microsoft.Extensions.AI 10.7.0 + Spectre.Console 0.57.1。
> 所有代码手敲,逐步推进。

ClawAgent 项目路径 D:\code\ClawAgent

---

## 进度总览

| Phase | 状态 | 描述                                                 |
| ----- | ---- | ---------------------------------------------------- |
| 0     | ✅   | 解决方案骨架(4 项目 + Tests + Gateway 占位)          |
| 1     | ✅   | Core 接口与模型(11 个文件,build 通过)                |
| 2     | ✅   | Hello World Agent(端到端跑通,能跟 DeepSeek 真实对话) |
| 3     | ✅   | 多轮对话 + `/reset` + `/exit` + Ctrl+C 优雅退出(端到端验证通过) |
| 4     | ✅   | 第一个工具 EchoTool(端到端跑通,LLM 自动调工具并返回结果) |
| 5     | ✅   | 文件工具集(Read/Write/Edit/Glob/Grep + DefaultTools 收口) |
| 6     | ✅   | Shell 工具 + CommandPermissionPolicy(端到端跑通)    |
| 7     | ✅   | 工作区访问控制 + approval 接入(端到端跑通)         |
| 8     | ✅   | 可观测性:trace 真正接通(端到端跑通)              |
| 9     | ✅   | TUI 最小版(Spectre.Console)                          |
| 10    | ✅   | TUI 主循环 + TracePanel                              |
| 11    | ✅   | MCP 集成(stdio transport,aliyun-oss server 验证通过)|
| 12    | ⬇️   | Gateway 占位 —— 已放弃(CLI 工具,不需要 Gateway)      |
| 13    | ✅   | TUI 路径测试(57 tests / 0 fail)                     |
| 14    | ✅   | 产品缺陷修复轮次(12 项 + FormatException,71 tests)  |
| 15    | ✅   | AgentFactory 重构 + SkillCatalog 接线 + 调试代码清理(354 tests) |
| 16    | ✅   | IgnoreFilter 扩展到 4 工具(Write/Edit/Bash/PowerShell) + BashTool git-bash PATH 注入(362 tests) |

---

## 当前阻塞(无)

Phase 11-15 全部收尾。ClawCode 作为 C 端 CLI 开发工具的核心路径已通:

- **Phase 11** MCP 集成 + 加固(字段锁定 / 工具名冲突检测 / 启动超时)
- **Phase 12** 砍掉 —— 工具定位是 C 端 CLI,不需要 HTTP Gateway,`ClawCode.Gateway` 项目从解决方案保留为 Library 占位,真要做时再启
- **Phase 13** 单元测试网建立(57 tests 覆盖 Core 模型 / 安全契约 / AgentFactory 工具传递)
- **Phase 14** 产品就绪度 audit(12 项真实缺陷 + 1 项 FormatException 诊断,71 tests 全过)
- **Phase 15** AgentFactory 加 `IMemoryStore?` 重载 + `AgentConfig.SkillCatalog` 接线 + 顺手清掉 2 个老 bug(`SystemPromptBuilder` 的 `if (hasProject)` 被误注释 + `ChatLoop` 调试写 `D:\tmp\claw-crash.log`),测试 57 → 354

后续可能的方向(未排期,等需求驱动):
- 更多 MCP server 验证(filesystem / everything / github 等)
- TUI 路径的端到端集成测试(需要 FakeChatClient + 流式 chunk 序列断言)
- 真做 Gateway 时从 Phase 12 占位启(如果有的话)
- ✅ Glob/Grep 扫 `bin/obj` 的问题（Phase 16 已修）
- ✅ git-bash PATH 覆盖问题（Phase 16 已修）
- ⚠️ **Subagent 泄漏 XML 兜底校验**(触发条件后再做,不预防性优化)-- 子 agent 走 `SubagentHandle.RunAsync` 直接调 MAF `RunAsync`,不经 `ClawCode.SendAsync`,无 `LeakedToolCallParser` 兜底。子 agent LLM 泄漏 `<invoke>` 到 text 时,MAF 当普通文本返回,Digest 可能含幻觉内容(没真调工具但假装调了)。主 agent 的 `MaxAttempts=2` retry 是主防线,子 agent 静默失败是次要风险。**触发条件**(任一满足再做):① 实测子 agent 泄漏率 > 15%;② 子 agent 任务变 critical(写操作/决策性摘要);③ 用户反馈主 agent 频繁基于错的 Digest 做出错误决策。**方案**(5 行校验,非 retry):在 `SubagentHandle.RunAsync` 的 `ExtractText` 之后加 `digest.Contains("<invoke", StringComparison.Ordinal) || digest.Contains("<function_call", StringComparison.Ordinal)` 检测,命中则返 `Success=false` + 占位 Digest("[Subagent output contains leaked native XML. Task may not have been completed correctly.]"),让主 agent 决定重派还是换方案。

---

## 各 Phase 文件清单

### Phase 0 — 解决方案骨架(✅)

- `ClawCode.sln`
- `src\ClawCode.Core\ClawCode.Core.csproj`
- `src\ClawCode.Agents\ClawCode.Agents.csproj`
- `src\ClawCode.TUI\ClawCode.TUI.csproj`
- `src\ClawCode.Gateway\ClawCode.Gateway.csproj`(当前 OutputType=Library,Phase 12 再改 Exe)
- `tests\ClawCode.Tests\ClawCode.Tests.csproj`
- 项目引用链:Agents→Core; TUI→Core+Agents; Tests→Core+Agents; Gateway→Core+Agents

### Phase 1 — Core 接口与模型(✅)

- `src\ClawCode.Core\Models\AgentId.cs`
- `src\ClawCode.Core\Models\SessionId.cs`
- `src\ClawCode.Core\Enums\ApprovalMode.cs`
- `src\ClawCode.Core\Observability\WorkspaceAccessSession.cs`
- `src\ClawCode.Core\Observability\IFrameworkApprovalCallback.cs`
- `src\ClawCode.Core\Models\AgentConfig.cs`
- `src\ClawCode.Core\Models\AgentStreamChunk.cs`
- `src\ClawCode.Core\Observability\FrameworkEvent.cs`
- `src\ClawCode.Core\Interfaces\IClawAgent.cs`
- `src\ClawCode.Core\Interfaces\IAgentFactory.cs`
- `src\ClawCode.Core\Observability\IFrameworkTrace.cs`

### Phase 2 — Hello World Agent(✅)

- ✅ `src\ClawCode.Agents\FrameworkTrace.cs`
- ✅ `src\ClawCode.Agents\DefaultApprovalCallback.cs`
- ✅ `src\ClawCode.Agents\ClawCode.cs` — MAF 真实 API:`MafAgent.AIAgent` / `AgentSession` / `RunStreamingAsync`
- ✅ `src\ClawCode.Agents\AgentFactory.cs` — 构造函数注入 `IChatClient` + `IFrameworkTrace` + `IFrameworkApprovalCallback`,包装 `ChatClientAgent` → `ClawCode`
- ✅ `src\ClawCode.TUI\Program.cs`(整文件覆盖) — env var → `OpenAIClient.AsIChatClient()` → `AgentFactory.Create()` → 流式打印

**关键学习点**:

- MAF 1.11.x 用 `AgentSession`(不是 `AgentThread`)、`CreateSessionAsync()`(不是 `GetNewThread()`)、`RunStreamingAsync()`(不是 `SendAsync`)。
- `ClawCode` 内部包 `MafAgent.AIAgent`,翻译流式 `AgentResponseUpdate.Contents` 为 `AgentStreamChunk`。
- session 复用模式:`if (_session is null) CreateSessionAsync(...)` —— 第一次建,之后复用,这是 Phase 3 多轮对话的基础。
- `ConfigureAwait(false)` 在所有库代码 await 后全加(`ClawCode.cs`、`AgentFactory.cs`);`Program.cs` 顶层入口不加。

**验证方法**(✅ 已验证):

```powershell
$env:LLM_API_KEY = "sk-..."
$env:LLM_ENDPOINT = "https://api.deepseek.com/v1/"
$env:LLM_MODEL = "deepseek-chat"
cd D:\code\ClawCode
dotnet run --project src\ClawCode.TUI
```

实测:`> 你好` → 流式打字输出 → 退出。能正常跟 DeepSeek 对话。

### Phase 3 — 多轮对话 + `/reset`(✅ 已验证)

**实际改动**:1 个文件,`src\ClawCode.TUI\Program.cs`。Agents 项目**零修改** —— Phase 2 写的 session 复用模式(`if (_session is null) CreateSessionAsync`)直接被利用,这就是早一点写对的红利。

**新增的能力**:
- `while (!exitRequested)` 主循环,持续接收用户输入
- 命令分发:`/reset` 调 `agent.ResetSessionAsync()` → session=null,下次 `SendAsync` 重建;`/exit` `/quit` 优雅退出;`/help` 命令列表;`/unknown` 友好提示
- `Console.CancelKeyPress` 订阅 + `e.Cancel = true` 让 Ctrl+C 走自然退出流程而不是强杀
- `try { while ... } finally { await agent.DisposeAsync() }` 兜底,任何退出路径都释放 agent
- 空输入 `continue` 跳过本轮,不浪费 LLM token

**关键代码模式**:
- **`agent` 在 while 外创建** —— 放进 while 内部 → 每次重建 → 永远失忆。这是 Phase 3 最容易踩的坑
- **`[EnumeratorCancellation]`** —— Phase 2 已经写过,流枚举器取消令牌的隐藏要求
- **命令解析最小版** —— `input.StartsWith('/')` + `IndexOf(' ')` 取命令名,`ToLowerInvariant()` 兼容大小写

**验证方法**(✅ 已验证):

```powershell
$env:LLM_API_KEY = "sk-..."
cd D:\code\ClawCode
dotnet run --project src\ClawCode.TUI
```

**实测现象**(9 步全过):
1. `> 你好` → 流式回复(多轮基础)
2. `> 我刚才说了什么?` → 模型引用上轮(session 复用生效)
3. `> /reset` → 打印 `[已重置会话]`
4. `> 我刚才说了什么?` → 模型表示不知道(失忆)
5. `> /help` → 打印命令列表
6. `> /exit` → 打印 `(再见)`,正常退出,return 0
7. 对话中按 `Ctrl+C` → 打印 `(收到 Ctrl+C,准备退出...)` 优雅退出
8. 直接回车(空) → 重新显示 `> ` 不发送请求
9. `> /unknown` → 提示未知命令 + 引导看 /help

**新概念**(本 Phase 实际学到):
- **主循环模式** —— `while (!done) { read → send → print }`
- **命令分发** —— 用户输入以 `/` 开头的视作命令,不走 LLM
- **退出语义** —— 多种退出路径(`/exit` / `Ctrl+C` / 输入流关闭)需要统一处理
- **资源释放兜底** —— `try-finally` 包住主循环,任何异常/退出都 dispose agent

**暂不验证**(留到后续 Phase):
- ❌ trace 面板(Phase 8)
- ❌ sessionId 切换显示(可选)
- ❌ 工具(Phase 4)

改 TUI `Program.cs`:加 `while` 循环 + `/reset` 命令触发 `ResetSessionAsync` + `/exit` 退出 + 空输入跳过。

**核心改动**:1 个文件,`src\ClawCode.TUI\Program.cs`。Agents 项目**无需修改** —— Phase 2 的 session 复用已经为 Phase 3 铺好路。

**新概念**(本 Phase 要学):

- **主循环模式** —— `while (!done) { read → send → print }`
- **命令分发** —— 用户输入以 `/` 开头的视作命令(而不是发给 LLM)
- **退出语义** —— 多种退出路径(`/exit`、`/quit`、`Ctrl+C`、流结束)需要统一处理

**验证**:能连续聊 3-5 轮,模型记得上文;`/reset` 后失忆;`/exit` 正常退出。

**暂不验证**:

- ❌ 不接 trace 面板(Phase 8)
- ❌ 不显示 sessionId 切换(可选,看时间)
- ❌ 不接工具(Phase 4)

### Phase 4 — 第一个工具(✅)

**实际改动**:3 个文件 —— `src\ClawCode.Agents\Tools\EchoTool.cs`(新增)、`src\ClawCode.Agents\AgentFactory.cs`(加 UseFunctionInvocation)、`src\ClawCode.TUI\Program.cs`(填 AgentConfig.Tools)。`ClawCode.cs` 加 FunctionCallContent / FunctionResultContent 翻译分支。

**新增的能力**:
- `AIFunctionFactory.Create(EchoTool.Echo, name: "echo", description: "...")` 把 C# 静态方法反射成 LLM 工具
- `ChatClientBuilder.UseFunctionInvocation()` 中间件让 MAF 自动执行工具调用 —— 没有这一步,LLM 只会"决定调工具"但不会真的跑
- `ClawCode.cs` 的 switch 用 `when` 子句做 type + 过滤合并;`callMeta` 字典用 CallId 反查 Name/Args(因为 `FunctionResultContent` 只携带 CallId)
- `Program.cs` 主循环加 ToolCall / ToolResult chunk 打印分支,验证工具真的被调了

**关键代码模式**:
- **三层包装**:静态 C# 方法 → `AIFunctionFactory.Create` → `AIFunction` → 塞进 `ChatOptions.Tools` → MAF 中间件自动执行
- **`callMeta` 字典**:FunctionCallContent 带 Name/Args,FunctionResultContent 只带 CallId —— 反查机制必须自己维护,这是 MAF 1.11.x 的设计
- **临时调试分支**:`switch` 的 default 分支打未知 content,排查"为什么 LLM 没调工具"时特别有用

**验证方法**(✅ 已验证):

```powershell
$env:LLM_API_KEY = "sk-..."
cd D:\code\ClawCode
dotnet run --project src\ClawCode.TUI
```

**实测现象**:
1. `> echo 一个 hello` → 终端显示:
   ```
   [调用工具] echo({"text":"一个 hello"})
   [工具结果] echo => 一个 hello (成功=True)
   一个 hello
   ```
2. `[调用工具]` 出现 = LLM 真的决定调工具(不是直接文字回复)
3. `[工具结果]` 出现 = MAF 中间件真的执行了工具方法
4. 最后的 `一个 hello` = 模型基于工具结果生成的最终回复

**新概念**(本 Phase 实际学到):
- **Tool calling 三层包装** —— 静态方法 → AIFunction → ChatOptions.Tools
- **`UseFunctionInvocation()` 中间件** —— 拦截 FunctionCallContent 自动执行,塞回 FunctionResultContent
- **`FunctionResultContent` 设计哲学** —— 只带 CallId 不带 Name/Args,逼你在调用方维护映射
- **工具注册 vs 自动反射** —— .NET AI 生态故意要求显式注册(安全 + 决策成本 + Schema 质量)
- **实例 vs 静态工具** —— ClawAgent 选全实例是为了统一性 + 可扩展性(即便 EchoTool 是纯函数也写实例),Phase 5 我们会改 EchoTool 向它看齐

**待验证**(留到后续 Phase):
- ❌ 实例方法 + DI 注入(`EchoTool` 当前是 static,Phase 5 改实例向 ClawAgent 看齐)
- ❌ 越界访问审批(`WorkspacePathResolver` + `IFrameworkApprovalCallback`,Phase 7)
- ❌ 多工具协调(`ReadFileTool` / `WriteFileTool` 等,Phase 5)

### Phase 5 — 文件工具集(✅ 已验证)

- ✅ `src\ClawCode.Agents\Tools\ReadFileTool.cs`
- ✅ `src\ClawCode.Agents\Tools\WriteFileTool.cs`
- ✅ `src\ClawCode.Agents\Tools\EditFileTool.cs`
- ✅ `src\ClawCode.Agents\Tools\GlobTool.cs`
- ✅ `src\ClawCode.Agents\Tools\GrepTool.cs`
- ✅ `src\ClawCode.Agents\Tools\WorkspacePathResolver.cs`
- ✅ `src\ClawCode.Agents\Tools\PathAccessResult.cs`
- ✅ `src\ClawCode.Agents\Tools\DefaultTools.cs`(收口 5 个工具)

**实际改动**:
- 5 个工具 + WorkspacePathResolver + PathAccessResult,统一走"实例 + 构造注入 workspaceRoot/approval/strictMode"模板
- Read 用 `File.ReadLines` + `L{lineNo}: {content}` 行号格式 + offset/limit 分页(避免一次几 MB)
- Write 用 `UTF8Encoding(false)` 无 BOM + 父目录自动创建(`Directory.CreateDirectory` 幂等)
- Edit 用 `IndexOf + 第二次 IndexOf(indexOfMatch+len)` 做唯一性检查 —— 0/多匹配都抛 `InvalidOperationException`
- Glob/Grep 共享"**glob→regex 三步法**"(占位符隔开转义和特殊化两轮),`EnumerationOptions.IgnoreInaccessible=true` 防 `UnauthorizedAccessException`
- Grep 有 `MaxResults=100` 硬截断 + 截断提示,防 context 撑爆
- `IFrameworkApprovalCallback` 升级:加 `RequestOutsideWorkspaceAccessAsync(operation, path, ct)`,operation 用 `"read"/"write"/"edit"/"glob"/"grep"` 区分操作类型(给 UI/审计/白名单策略用)
- `AgentStreamChunk.ToolResult.IsError` → `IsSuccess`(对齐 ClawAgent,语义正过来)
- `ClawCode.cs` 加 `JsonElement.ValueKind == String` 分支解 `FunctionResultContent.Result`
- `Program.cs` 用 `DefaultTools.CreateAll(...)` 收口

**关键学习点**:
- **三步法 glob→regex** —— `**/` 必须先于 `**` 替换(否则 `/` 会被 `Regex.Escape` 转义成 `\/`),占位符用控制字符(`\x00/\x01/\x02/\x03`)隔开两轮替换
- **唯一性是 Edit 的核心安全机制** —— 不允许"模糊替换",Read/Write 跟 Edit 的本质区别就在这
- **`Operation` 字符串作为审计/UI 分类键** —— 比 enum 更灵活(加新操作不用改签名),但不强制(LLM 拼错也只是分类错,不影响功能)
- **`EnumerationOptions.IgnoreInaccessible=true`** —— workspace 跨盘搜索必加,Windows 上撞 system volume / Linux 上撞 root-owned 都是常态

**端到端验证**(✅ 已验证):
- `列出 src/ClawCode.Agents/Tools 下所有 .cs 文件` → Glob 命中 5 个
- `搜一下哪些文件里包含 "WorkspacePathResolver"` → Grep 命中 3 处
- `读一下 ReadFileTool.cs` → Read 输出全文 + 行号
- Edit 唯一匹配 / 模糊匹配(用同内容两次) → 都正确报错
- 写新文件 + 父目录自动创建 → 都通过

**待处理**(TODO,不阻塞 Phase 5 收口):
- ✅ **Glob/Grep 扫到 bin/obj 下的 .dll**（Phase 16 已修）—— 已接入 IgnoreFilter，bin/obj/.git 等目录自动过滤，不再污染结果
  - **临时方案**:改 workspaceRoot 到 `D:\code\ClawCode`(仓库根),前提是仓库根有 `.gitignore` 罩住 `bin/obj`
  - **根本方案**:自实现 `.gitignore` 解析,在 `WorkspacePathResolver` 加 `IsInIgnoredDirectory` 检查(等于自带迷你 ripgrep,工作量大,Phase 6+ 再考虑)
  - **参考**:Claude Code 的内部 Grep/Glob 是直接外包给 ripgrep,靠 `.gitignore` 一劳永逸

### Phase 6 — Shell + 权限(✅)

- ✅ `src\ClawCode.Agents\Tools\ICommandPermissionPolicy.cs`(`ICommandPermissionPolicy` + `CommandDecision` + `CommandVerdict` 三态)
- ✅ `src\ClawCode.Agents\Tools\AllowAllPolicy.cs`(默认全 Ask,ClawAgent 历史命名)
- ✅ `src\ClawCode.Agents\Tools\ConfigurablePermissionPolicy.cs`(配置驱动,"ToolName(glob)" 规则,OrdinalIgnoreCase 工具名匹配)
- ✅ `src\ClawCode.Agents\Tools\IProcessRunner.cs`(`ProcessSpec` / `ProcessResult` record)
- ✅ `src\ClawCode.Agents\Tools\SystemProcessRunner.cs`(进程树 kill + 双 TCS 异步捕获 + 超时/取消区分)
- ✅ `src\ClawCode.Agents\Tools\BashTool.cs`(`bash -c` 7 步流程,5 个错误前缀 `[Blocked]/[Access Denied]/[Exec Error]/[Cancelled]/[Killed]`)
- ✅ `src\ClawCode.Agents\Tools\PowerShellTool.cs`(Phase 6.1 加,`-NoProfile -NonInteractive -Command`,LLM 自主 fallback)
- ✅ `DefaultTools.CreateShellToolSet` 改为返回 Bash + PowerShell 两个工具
- ✅ `Program.cs` 配 `allowRules: ["Bash(*)", "PowerShell(*)"]`

**实际改动**(Phase 6 主体 + Phase 6.1 收尾):
- 三态权限决策 `Allow | Deny | Ask`(不只是 bool),优先级:deny 命中 → Deny;allow 命中 → Allow;allow 非空没命中 → Deny(白名单兜底);allow 空 → Ask
- 规则格式 `ToolName(pattern)`,只有 `*` 特殊(不支持 `?[]`),`Regex.Escape(pattern).Replace("\\*", ".*")` 编译
- `ProcessSpec.Arguments` 用 `ArgumentList.Add`(结构化),不用 `.Arguments` 字符串(避免 quoting 注入)
- `process.Kill(entireProcessTree: true)` 防子 shell 孤儿;两个 `TaskCompletionSource` 等 stdout/stderr 关闭再读,5s drain 超时兜底
- 调用方 CT → 抛 `OperationCanceledException`;内部 timeout → 返回 `TimedOut=true` 不抛(语义区分)
- 输出截断 byte-then-line:50KB + 2000 行,任一截断加 footer
- BashTool 7 步:权限 → 审批 → cwd 越界 → timeout clamp → ProcessSpec → runner → 截断+格式化
- Phase 6.1 加 `PowerShellTool`,LLM 自主选(Windows 原生命令走 PowerShell,Unix 风格走 Bash),`dotnet --version` 在 bash 找不到时 LLM 自动换 PowerShell 重试

**关键学习点**:
- **MAF 工具名派生**:方法名 `BashAsync` → 工具名 `Bash`(去 Async 后缀,PascalCase 保留),`PowerShellAsync` → `PowerShell`
- **`UseFunctionInvocation` 中间件** —— LLM 决定调工具后,中间件自动执行 `FunctionCallContent`,把结果塞回 `FunctionResultContent`
- **三态决策 vs bool** —— `Allow/Deny/Ask` 把"用户审批"显式建模,生产级策略不能只有"过/不过"
- **工具名大小写不敏感** —— `ConfigurablePermissionPolicy` 用 `OrdinalIgnoreCase` 比 toolName,用户配 `bash(*)` 或 `Bash(*)` 都能匹配 MAF 注册的 `Bash`(`BashAsync` 派生)
- **PowerShell `-NoProfile -NonInteractive`** —— 不加载用户 profile(避免慢启动 / 弹交互提示),跟 `bash -c` 语义对齐
- **ProcessStartInfo.Environment 默认继承父进程** —— 子进程默认就能看到父的 PATH/env,不需要显式注入;git-bash 例外是它启动后 `/etc/profile` **直接覆盖** PATH(不是 prepend),这是 git-bash 的特殊行为,不是 .NET 进程模型的默认行为
- **死代码不留** —— Phase 6.1 曾加"父 PATH 注入"代码,实测是 no-op(`ProcessStartInfo.Environment` 默认就继承),删除;真要绕过 git-bash 覆盖,得在 `BashTool` 用 `bash -c "export PATH=...; <cmd>"` 注入(留作 TODO,LLM fallback 已够用)

**端到端验证**(✅ 已验证):
- `> 跑一下 pwd` → LLM 选 Bash → 看到 `/c/code/ClawCode` 类输出
- `> 跑一下 ls` → LLM 选 Bash → 看到目录列表
- `> 跑一下 dotnet --version` → LLM 先试 Bash(exit 127,`dotnet: command not found`)→ 自主换 PowerShell → 看到 `10.0.300`(exit 0)

**待处理**(TODO,不阻塞 Phase 6 收口):
- ✅ **git-bash PATH 覆盖问题**（Phase 16 已修）—— BashTool 已在命令前注入父进程 PATH，`dotnet` 等命令无需再依赖 LLM fallback
- ✅ **Glob/Grep 扫到 bin/obj 下的 .dll**（Phase 16 已修）—— IgnoreFilter 已接入，bin/obj/.git 等目录自动过滤

### Phase 7 — 工作区访问控制 + approval 接入(✅)

- ✅ `src\ClawCode.TUI\Approval\TuiApprovalCallback.cs`(真实 y/n 询问,Phase 7.4 接入 WorkspaceAccessSession)
- ✅ `WorkspaceAccessSession` 接入 TuiApprovalCallback(构造注入,`IsGranted` 优先 → 命中跳过询问 → 命中 y 后 `Grant`)
- ✅ `Program.cs` 替换 `DefaultApprovalCallback` → `TuiApprovalCallback(workspaceAccess)`

**实际改动**:
- TuiApprovalCallback 放 `ClawCode.TUI.Approval/`(TUI 项目,不让 Agents 依赖 Console)
- `RequestOutsideWorkspaceAccessAsync` 三步走:`IsGranted` 快速通道 → 用户 y/n 询问 → y 后 `_session.Grant(operation, path)`
- `await Task.Run(() => Console.ReadLine(), ct)` 把同步的 `Console.ReadLine` 包到 task 里,接收 CancellationToken(Ctrl+C 时能取消,不是卡死的同步阻塞)
- Program.cs 加 `var workspaceAccess = new WorkspaceAccessSession();` + `new TuiApprovalCallback(workspaceAccess)`
- 7 处文件工具调用点(5 文件 + 2 shell)—— Read/Write/Edit/Glob/Grep 用 `operation="read"/"write"/...`,Bash/PowerShell 用 `operation="exec"`(因为它们是检查 cwd 越界,不是文件)

**关键学习点**:
- **TUI 跟 Agents 的边界** —— Agents 是纯库(不依赖 Console),审批 UI 是表现层的事。Gateway(Phase 12)会换 `HttpApprovalCallback`,通过 SSE 推给浏览器
- **grant 粒度 per (operation, path)** —— 同一 read 操作对同一文件只问一次;不同 operation(写同一文件)会再问(用户可能想读但不想写);不同路径也会再问
- **grant 生命周期进程内** —— TUI 退出即丢;/reset 不清(只清 LLM 会话,不清 grants);未来 Phase 9+ 可以加 `/revoke` 命令
- **stream 不需要"插队"** —— stream 是顺序的,工具 await 审批 → 用户输入 → 工具返回 → stream 推 [工具结果] chunk,审批 prompt 自然出现在 stream 中间,LLM 不会一边输出一边等审批

**端到端验证**(✅ 已验证):
- `> 读一下 C:\Windows\System32\drivers\etc\hosts`(workspace 外)
  - 第一次:看到 `[越界访问] read: ...` → 输 y → 看到 hosts 内容
  - 第二次:同一路径,**不再问**,直接放行(grant 命中)
- `> 试着写一下 C:\Windows\System32\drivers\etc\hosts`(不同 operation)
  - 仍然问(grant 是 per operation,write ≠ read)
- 重启 TUI:同路径再问(grant 进程内,重启就丢)

**发现的小 bug**(留待处理):
- ✅ [WriteFileTool.cs:52]（Phase 16 已修）—— `CancellationToken.None` 已改为传入的 `cancellationToken`，Ctrl+C 可正常响应审批调用

### Phase 8 — 可观测性:trace 真正接通(✅)

- ✅ `ClawCode.cs:SendAsync` 加 4 处 `_trace.PublishAsync(...)` —— SessionStarted(创建 session 后一次) / TextEmitted(每段 text) / ToolInvoking(每个 fc) / ToolCompleted(每个 fr,含 elapsedMs)
- ✅ `callMeta` 字典 value 从 `(Name, ArgsJson)` 扩到 `(Name, ArgsJson, Stopwatch)` —— Stopwatch 在 fc 启、fr 停,得到工具执行真实耗时
- ✅ `Program.cs` 起 `Task.Run` background subscriber,订阅 `trace.Reader.ReadAllAsync(traceCts.Token)`,打到 `Console.Error`
- ✅ `FormatAndPrintTraceEvent(FrameworkEvent)` switch 表达式分类 6 种事件,带 `[trace HH:mm:ss.fff]` 前缀
- ✅ 主循环 `finally` 里 `traceCts.Cancel()` + `await traceTask`,避免退出时订阅者 hang

**实际改动**:
- `await _trace.PublishAsync(...)` 而不是 fire-and-forget:保证事件按因果顺序到订阅者,无界 channel 写几乎不可能失败
- 审批/用户输入是 LLM 视角的"工具还在跑"状态 —— ToolInvoking 已经 publish,ToolCompleted 等用户输 y、工具真跑完才 publish(实测 elapsed 105s,包含审批时间)
- `Console.Error` 跟 `Console.Out` 在 Windows PowerShell 默认都走主控台,视觉上交错显示但 stream 独立;Linux/macOS 上 `2>file.log` 可以单独 redirect trace

**关键学习点**:
- **两套流并存**:`AgentStreamChunk`(LLM 视角)跟 `FrameworkEvent`(系统视角)各管各的,前者给 UI 简化,后者给 trace/审计完整记录
- **Stopwatch 计时边界**:fc 到 fr 中间包含 "工具 await 审批 + 用户输 y + 工具跑" 全过程,不是"纯工具执行时间"。如果将来要"纯工具时间"需要在工具内部自己启 stopwatch
- **Channel-based 异步事件总线**:`IFrameworkTrace` 用 `Channel.CreateUnbounded` —— 多个订阅者各自读各的(扇出),不会因为一个订阅者慢而阻塞 publisher
- **trace 输出格式跟 LLM 输出交错是预期的** —— Phase 10 Spectre.Console 的 TracePanel 会用单独 Panel 隔离(右侧栏或下方栏),不再交错

**端到端验证**(✅ 已验证):
- `> 你好` → 1 条 `SessionStarted` + 5-6 条 `TextEmitted`(LLM 流式吐字)
- `> 读一下 ROADMAP.md` → `ToolInvoking ReadFile` + `ToolCompleted ReadFile elapsed=Xms` + 多条 `TextEmitted`(LLM 引用文件内容)
- `> 读一下 C:\Windows\System32\drivers\etc\hosts` → `ToolInvoking` 后**没有** `ToolCompleted`(因为审批未完,工具还在等),用户输 y 后才看到 `ToolCompleted elapsed=105s` (用户审批时间 + 文件读取)
- `/exit` → finally 正常 cancel + await subscriber,return 0

**未 publish 的事件**(Phase 8 故意不接,留 Phase 9+):
- ⚠️ `AwaitingApproval` / `ApprovalResolved` —— 这两个是 MAF `ToolApprovalRequestContent` 中间件流触发的,我们 `RequestApprovalAsync` 暂时 always return true,没有真实"等审批"状态,publish 了是空操作
- Phase 9+ 真接 MAF 流(把 RequestApprovalAsync 接成真询问)再 publish

### Phase 9 — TUI 最小版(✅)

- ✅ `src\ClawCode.TUI\Configuration\AppConfig.cs`(强类型 record 三段式:LLM/Workspace/Tools,每字段有内建默认值)
- ✅ `src\ClawCode.TUI\Configuration\ConfigurationBootstrapper.cs`(定位 `~/.clawcode/`,不存在自动写最小配置,加载 + env var 合并)
- ✅ `src\ClawCode.TUI\Rendering\ChatDisplay.cs`(Spectre.Console 渲染:用户绿、LLM 默认色、工具黄、结果灰、错误红)
- ✅ `Program.cs` 改用 `ConfigurationBootstrapper.Load()` + `ChatDisplay.RenderXxx()`

**实际改动**:
- 配置加载优先级:env var(最高) > `~/.clawcode/appsettings.json` > record 默认值;`AddEnvironmentVariables()` 自动把 `LLM_API_KEY` → `LLM:ApiKey`
- 自动创建用 `System.Text.Json` 序列化(ConfigurationBuilder 只读不写),`ApiKey=""` 不落盘明文 key,打印提示让用户填或用 env var
- `ChatDisplay` 所有动态内容走 `.EscapeMarkup()` 防 LLM 输出含 `[ ]` 被解析成 markup;静态标签 `[[调用工具]]` 用 `[[` 转义字面 `[`

**关键学习点**:
- **Spectre 颜色映射设计**:用户绿(主控醒目)、LLM 默认色(不上色,避免全篇染色视觉疲劳)、工具黄(提醒 LLM 在做决定)、结果灰(信息性低权重)、错误红(需关注)
- **`.EscapeMarkup()` vs `[[ ]]` 转义**:动态内容(LLM 文本/JSON/用户输入)用 `EscapeMarkup()`;静态字符串里的字面 `[` 用 `[[`
- **配置 key 命名映射**:`AddEnvironmentVariables()` 用 `_` → `:` 自动分段,`GetSection("LLM").Bind(...)` 配 PascalCase record 字段(IgnoreCase)
- **ApiKey 不落盘**:自动创建写 `ApiKey=""`,磁盘明文 key 不安全,引导走 env var 或手动编辑

**端到端验证**(✅ 已验证):
- 删 `~/.clawcode/appsettings.json` 重跑 → 自动生成 + stderr 提示
- 填 ApiKey 重跑 → 跟 Phase 8 行为一致 + `> ` 提示符变绿(证明 Spectre markup 在终端生效)
- LLM 纯文本回复:默认色(故意不上色);工具调用:黄色 `[调用工具]`,结果灰色 `[工具结果]`

### Phase 10 — TUI 主循环(✅)

- `src\ClawCode.TUI\ChatLoop.cs`
- `src\ClawCode.TUI\Approval\TuiApprovalCallback.cs`
- `src\ClawCode.TUI\Rendering\TracePanel.cs`

### Phase 11 — MCP 集成(✅)

- `src\ClawCode.Core\Models\McpServerConfig.cs`(挪到 Core:Agents 要消费,放 TUI 会反向依赖)
- `src\ClawCode.TUI\Configuration\AppConfig.cs`(`McpServers` 用 `Dictionary<string, McpServerConfig>` 贴 Claude Desktop 标准)
- `src\ClawCode.Agents\Extensions\McpToolsExtensions.cs`(`McpSession` + `LoadMcpServersAsync`)
- `src\ClawCode.TUI\Program.cs`(启动期加载 + finally dispose)

**踩坑记录**:
- `[ConfigurationKeyName("env")]` vs `[JsonPropertyName("env")]`:`Bind()` 走 Microsoft.Extensions.Configuration,**不认** System.Text.Json 的 attribute。`Environment` 字段必须用前者,否则 env vars bind 不进去(server 起来后读不到 env vars,报 "Require accessKeyId" 之类的 SDK 错)
- `StdioClientTransportOptions.EnvironmentVariables` 默认 `null`(SDK 不初始化),用之前必须 `??= new Dictionary<string, string?>()`,ClawAgent 同款代码也踩了这个坑(他们的 `if (envVars is not null)` 实际永不执行)
- `McpClientTool : AIFunction`,`ListToolsAsync` 返回的列表直接 AddRange,不需要转换方法
- 配置形态用 dict-as-name(`"aliyun-oss": {...}`)而不是数组,跟 Claude Desktop / Cursor / VSCode MCP 配置行业标准对齐,用户可以直接拷贝

**端到端验证**(✅):
- `appsettings.json` 配 `aliyun-oss` MCP server(node + alibabacloud-oss-mcp-server)
- 启动 TUI → `[MCP] aliyun-oss: 已加载 N 个工具` stderr 提示
- `/tools` 看到 OSS 工具混在内建工具里
- env vars(`OSS_ACCESS_KEY_ID` 等 4 个)真的传进了子进程(修了 `EnvironmentVariables=null` 之后 server 不再报 "Require accessKeyId")

### Phase 12 — Gateway 占位(⬇️ 已放弃)

工具定位是 C 端 CLI,不需要 HTTP Gateway。`ClawCode.Gateway` 项目保留为 Library 占位,真要做时再启。

### Phase 13 — TUI 路径测试(✅)

- `tests\ClawCode.Tests\TestHelpers\FakeChatClient.cs` — 假 IChatClient,记录调用 + 返回预设响应
- `tests\ClawCode.Tests\TestHelpers\FakeApprovalCallback.cs` — 假审批回调,记录调用 + 预设决策
- `tests\ClawCode.Tests\TestHelpers\FakeFrameworkTrace.cs` — 假 trace,带 Published 快照
- `tests\ClawCode.Tests\Models\AgentIdTests.cs`(6 tests)— New / Parse / ToString
- `tests\ClawCode.Tests\Models\SessionIdTests.cs`(6 tests)— 同上
- `tests\ClawCode.Tests\Models\AgentStreamChunkTests.cs`(6 tests)— 4 种 case + pattern match
- `tests\ClawCode.Tests\Models\AgentConfigTests.cs`(7 tests)— 默认值 + init-only / set 区分
- `tests\ClawCode.Tests\Models\McpServerConfigTests.cs`(6 tests)— 默认值 + with 表达式
- `tests\ClawCode.Tests\Tools\WorkspaceAccessSessionTests.cs`(8 tests)— grant / 大小写不敏感 / RevokeAll
- `tests\ClawCode.Tests\Tools\ReadFileToolTests.cs`(9 tests)— 越界严格抛 / approval 批准+拒绝 / 分页 / 文件不存在
- `tests\ClawCode.Tests\Agents\AgentFactoryTests.cs`(8 tests)— 构造 null 校验 + Id/Name 透传 + 工具传到 ChatOptions

**踩坑记录**:
- `IChatClient` 在 M.E.AI 10.7.0 多了 `GetService(Type, object?)` 成员,`FakeChatClient` 必须实现(返回 null 即可)
- `IClawAgent : IAsyncDisposable` 不是 `IDisposable`,测试里用 `await using`(不是 `using`),且不用再手动 `DisposeAsync()`

**端到端验证**(✅):
- `dotnet test` → 57 tests / 0 fail / 0 skip / 1s
- 覆盖:Core 模型契约、安全契约(WorkspaceAccessSession 大小写 + 工具-路径配对)、ReadFileTool 6 种路径、AgentFactory 工具传递

### Phase 14 — 产品缺陷修复轮次(✅)

Phase 13 收尾后做了一轮产品就绪度 audit(Explore agent 全代码扫描),找出 12 项真实缺陷 + 修复过程中又发现 1 项 (FormatException),全部修复。

**修复清单**(按修复顺序):

1. **#1 工具错误恢复统一** — ReadFileTool/WriteFileTool/EditFileTool 全部改成"never throws"风格,失败返回 `[Prefix] description` 字符串。前缀表:`[File Not Found]` / `[Read Error]` / `[Write Error]` / `[Edit Error]` / `[Access Denied]` / `[Blocked]`。新增 15 个失败路径单元测试,总计 71/71 通过。

2. **#3 + #12 TracePanel 线程安全** — `AnsiConsole` 非线程安全,trace pump(后台线程)跟主循环(流式输出)并发写会错乱 escape 码。新建 `ConsoleGate` 全局锁,所有 AnsiConsole 写都进锁。顺手把 `TotalReceived` 改成 `Interlocked.Increment` + `Volatile.Read`(跨线程原子计数)。

3. **#4/#5/#6 TuiApprovalCallback 三连修**:
   - **#4**: `RequestApprovalAsync`(BashTool/PowerShellTool 在 policy=Ask 时调用)原本恒返回 true,等于 Ask 策略被完全绕过。改成真弹 y/n 审批 + 解析 argumentJson 拿 command + grant 缓存 `(toolName, command)`。
   - **#5**: 审批提示只显示"放行?(y/n)",不显示 operation/path,用户盲批。改成 `[审批] 越界访问: {operation} → {path}`。
   - **#6**: `Console.ReadLine` 不可打断,Ctrl+C 卡死。抽 `ReadLineCancellableAsync` 用 `Task.WhenAny + Task.Delay(Infinite, ct)` 让取消时 await 返回。
   - **附带 NRE 崩溃修复**: 原代码 `line.Trim()` 在 EOF/管道关闭时崩,改 `line?.Trim()`。

4. **FormatException at offset N** — 修复过程中的关键诊断案例:
   - **根因**: `AnsiConsole.Write(string)` 把参数当 `String.Format` 模板解析,LLM 输出含 `{`(JSON 片段、代码示例、`{0}`)就崩。`EscapeMarkup` 不防这个(它只转义 `[` `]`,不转义 `{` `}`)。
   - **修法**: ChatDisplay 里所有喂 LLM 内容的 `MarkupLine($"...{...}")` 改成 `MarkupLine("...{0}...", arg)` 占位语法(arg 里的 `{` 不会被二次解析);`Write(string)` 喂流式文本改成 `Write(new Text(...))` 走 `IRenderable` 路径,完全绕开 String.Format。
   - **诊断关键**: 一开始 ChatLoop 只打印 `ex.Message`(`Input string was not in a correct format`),完全无法定位。改成 `$"未处理异常: {ex}"` 打印完整 stack trace + 类型,立刻看出是 `AnsiConsole.Write(string)` 路径。**生产 bug 不打印 stack trace 等于瞎修**。

5. **#7 WorkspacePathResolver 平台感知** — 路径比较硬编码 `OrdinalIgnoreCase`,Linux 上 `/HOME/...` 被当 workspace 内(case trick 越界)。改成 `static readonly StringComparison PathComparison`,Windows/macOS 用 `OrdinalIgnoreCase`,Linux 用 `Ordinal`。`OperatingSystem.IsWindows()/IsMacOS()` 启动时算一次,后续 O(1) 字段读。

6. **#8 PromptUserInput 不可取消** — `AnsiConsole.Prompt(TextPrompt)` 同步阻塞不响应 cancel,Ctrl+C 卡死。同 `ReadLineCancellableAsync` 模式:`Task.Run` 跑阻塞 Prompt + `WhenAny` 配 `Task.Delay(Infinite, ct)`,取消时抛 `OperationCanceledException(ct)` 让 ChatLoop 现有 catch 接住 break。
   - **第一版踩坑**: 在 `Task.Run` 内 `lock(ConsoleGate.Sync)` 包 Prompt → Ctrl+C 后 leak 的 promptTask 持锁死等回车,主线程 `RenderGoodbye` 拿不到锁,死锁。修法:**Task.Run 内不持锁**,接受极小概率 trace 行插在用户输入中间(几微秒,可接受)。

7. **#9 + #10 TruncateStream 性能 + 重复 Split** — BashTool/PowerShellTool 两处同款改动:
   - 原代码 `Encoding.UTF8.GetByteCount(ch.ToString())` 每字符分配 string,50K 输出 = 50K 次分配。
   - 原代码 `Split('\n').Length` 算两次,每次 O(n) 分配 string[]。
   - 修法:静态查表 `Utf8ByteCount[char]` O(1) 查表无分配;首遍 foreach 顺便数 `\n` 个数;截断后用 `truncated.Length < content.Length` 长度比较判断是否被截,不再算 finalLines;行截断定位 `\n` 位置 `Substring` 一次,不 Split + Join。
   - **附带修复**: surrogate pair 切断风险。原代码 `foreach (char) + sb.Append(ch)` 可能切断 surrogate pair(高代理单独留下,变成无效 UTF-16)。新代码检测 high/low surrogate 配对,完整保留或跳过。

8. **#11 ListToolsAsync 吃启动超时预算** — McpToolsExtensions 里 `CreateAsync` 跟 `ListToolsAsync` 复用同一个 `linkedCts`,共享 10s 启动预算。"启动 7s + 枚举 4s" = 11s 误判为启动超时,server 被错杀。改成 ListToolsAsync 用独立 `CancellationTokenSource(5_000)` 不复用启动预算。

**关键学习点**:
- **`AnsiConsole.Write(string)` 是格式化路径** —— 不是字面量输出,LLM 内容直接喂会因 `{` 崩溃。要么用占位语法 `MarkupLine("{0}", arg)`,要么用 `Write(new Text(...))` 走 IRenderable 路径。
- **生产 bug 必须打印完整异常** —— `ex.Message` 永远是万能错误,没 stack trace 等于瞎修。
- **`lock` 不能在 `await` 上持,也不能让后台 Task.Run 持着等用户输入** —— leak 的 task 持锁 = 主线程死锁。锁严格用于"主线程同步写" + "pump 后台线程写" 这个最小集。
- **`Console.ReadLine` 不可打断** —— `Task.Run(fn, ct)` 的 ct 只能阻止任务启动,一旦开始阻塞读 stdin ct 无效。标准做法 `Task.WhenAny + Task.Delay(Infinite, ct)` 让 await 在取消时返回,后台读任务放弃(进程退出时随进程死,无害)。
- **静态查表替代 per-char 分配** —— `Encoding.UTF8.GetByteCount(ch.ToString())` 是隐性性能坑,BMP 范围内 UTF8 字节数只有 1/2/3 三种,64K 项查表 O(1) 无分配。
- **平台感知比较** —— `OperatingSystem.IsWindows()/IsMacOS()` 是 .NET 5+ 内置,比 `RuntimeInformation.IsOSPlatform(OSPlatform.Xxx)` 简洁,缓存为 `static readonly` 字段启动算一次。

**端到端验证**(✅):
- `dotnet test` → 71 tests / 0 fail / 0 skip / ~300ms
- 手动验:越界文件读 + 审批 y/n 流程通;Ctrl+C 退出不再卡;LLM 输出含 JSON `{` 不再崩;trace 实时追加不再错乱 escape 码

### Phase 15 — AgentFactory 加 IMemoryStore 重载 + 顺手清老 bug(✅)

Phase 14 收尾后补 Memory → system prompt 注入链:`AgentConfig.SkillCatalog` 字段上线,`AgentFactory.Create(AgentConfig, IMemoryStore?)` 新重载在构造时同步 `ListIndexAsync` 拼 `MemoryIndex` 段,TUI 端 `Program.cs` 不再单独调 `SystemPromptBuilder.Build` 拼。顺手清两个老 bug(`SystemPromptBuilder` 的 `if (hasProject)` 之前被误注释、`ChatLoop` 调试写 `D:\tmp\claw-crash.log`),补 5 个测试。

**实际改动**:
- ✅ `src\ClawCode.Core\Models\AgentConfig.cs` — 新增 `SkillCatalog` 属性
- ✅ `src\ClawCode.Agents\AgentFactory.cs` — 新增 `Create(AgentConfig, IMemoryStore?)` 重载;构造时同步 `await memoryStore.ListIndexAsync(ct)` → 拼 `MemoryIndex` 段
- ✅ `src\ClawCode.TUI\Program.cs` — 移除 `SystemPromptBuilder.Build` 调用 + `MemoryIndexLine` 构造,挪进 `AgentFactory` 新重载
- ✅ `src\ClawCode.TUI\ChatLoop.cs` — `factory` 字段类型从 `IAgentFactory` 改为具体 `AgentFactory`(只有具体类型能调新重载)
- ✅ `src\ClawCode.Agents\PromptEngineering\SystemPromptBuilder.cs:119` — 修 bug:`if (hasProject)` 之前被 `//` 注释掉导致项目段走默认分支,去掉 `//` 恢复
- ✅ `src\ClawCode.TUI\ChatLoop.cs:128` — 移除调试代码(硬编码 `File.AppendAllText(@"D:\tmp\claw-crash.log", ...)`)

**新增**:
- ✅ `tests\ClawCode.Tests\TestHelpers\FakeMemoryStore.cs` — `IMemoryStore` 纯内存 test double
- ✅ `tests\ClawCode.Tests\Agents\AgentFactoryTests.cs` 新增 5 个测试(覆盖 `SkillCatalog` / `IMemoryStore?` 空与非空 / `MemoryIndex` 段拼接 / 工具透传)

**关键学习点**:
- **接口降级到具体类是有意权衡** —— `IAgentFactory` 暂不动(避免破坏现有 mock),新重载只挂在 `AgentFactory` 类上,ChatLoop 因此把字段类型从接口改成具体类;出现第二个 factory 实现时再重新引入多态(在 `IAgentFactory` 加抽象或拆 `IMemoryStoreFactory` 子接口)
- **同步 `ListIndexAsync` 的取舍** —— 50 条索引 ms 级,构造时同步 `await` 可接受(简单、prompt 一定含索引);如未来记忆规模增长,考虑延后到首次 `SendAsync` 拼,避免冷启动卡顿
- **修老 bug 顺手做** —— `SystemPromptBuilder` 的 `if (hasProject)` 误注释让项目段恒走默认分支(用户感知不到项目路径),`ChatLoop` 调试写日志走生产代码,发现就收不留
- **`MaximumIterationsPerRequest` 等其他 `AgentConfig` 字段的 WIP 调整不算 Phase 15** —— 本 Phase 只锚定 memory/skill 注入 + 两个老 bug,避免 scope 蔓延

**端到端验证**(✅):
- `dotnet build ClawCode.slnx` → 0 error / 0 warning
- `dotnet test tests\ClawCode.Tests\ClawCode.Tests.csproj` → **354 pass / 0 fail / 0 skip**

**遗留 / TODO**:
- ⚠️ `ChatLoop` 字段类型从 `IAgentFactory` 降级到具体 `AgentFactory` —— 当前只此一处,有意权衡;出现第二个 factory 实现时需重新引入多态
- ⚠️ `memoryStore` 同步等 `ListIndexAsync` —— 50 条索引 ms 级,接受;规模增长考虑延后到首次 `SendAsync`
- (Phase 5+ 遗留 TODO 继续挂账:WriteFileTool 的 `CancellationToken.None` bug、Glob/Grep 扫 `bin/obj`、git-bash PATH 覆盖 —— 本 Phase 未触及)

---

## 沟通约定

1. **每写完 1-3 个文件,build 一次** —— 不要堆到最后才 build。
2. **build 报错就贴原文** —— 从第一个 `error` 到最后一个,别只贴一行。
3. **Phase 收工时更新本文件** —— 我会更新上面的状态、文件清单、验证步骤。
4. **任务执行遵循 `make-plan` + `do` skill 模式** —— 大方向已定,逐步推进,不跳级。

---

## 下一步

**Phase 0-22 全部收尾**。CLI REPL + 文件/Shell 工具 + MCP + 审批 + trace + Memory 下沉 + IgnoreFilter 全覆盖 + IOutputTruncator 抽象 + Subagent/Task 工具 + smart-explore AST + /compact LLM 摘要 + 6 条 e2e 集成测试 = 441 tests 全绿。Gateway 已放弃,不再排期。

## Phase 15 — Memory 下沉 Agent 层（✅）

AgentFactory.Create 新增 IMemoryStore? 参数；System prompt 由 AgentFactory 通过 SystemPromptBuilder 拼入 MemoryIndex 段；Program.cs 只做装配传参，不再直接调 SystemPromptBuilder。
- 430 tests / 0 fail

## Phase 16 — TODO 收口 + IgnoreFilter 全覆盖（✅）

所有 Phase 5-6 遗留 TODO 收尾：WriteFileTool CT.None bug（已修）、IgnoreFilter 已接入 WriteFile/EditFile/Bash/PowerShell、git-bash PATH prepend 已实装。

## Phase 17 — IOutputTruncator 抽象（✅）

新增 Core/Interfaces/IOutputTruncator.cs + Agents/Tools/OutputTruncator.cs（surrogate-safe 64K 查表，50KB+2000行双截）；BashTool/PowerShellTool/RunScriptTool 删除重复 TruncateStream 静态方法，改为构造注入 IOutputTruncator。10 个新测试含 surrogate pair 场景。
- 430 tests / 0 fail

## Phase 18 — Subagent/Task 工具（✅）

主 agent 调 Task 工具时通过 SubagentFactory 造隔离子 agent（独立 ChatClientAgent + session，不复用）跑短命任务；工具白名单走 DefaultTools.CreateReadOnlyToolSet（Read/Glob/Grep/Explore，不挂 Write/Edit/Bash/PowerShell/RunScript），UseFunctionInvocation.MaximumIterationsPerRequest=8。

## Phase 19 — smart-explore AST（✅）

新增 ExploreTool（基于 tree-sitter），四种 action：outline / class / function / references；限定 .cs 文件，输出 ≤5KB 自动截断。走 WorkspacePathResolver + IgnoreFilter + SensitivePathMatcher（越界不审批，sensitive 仍走 approval）。CSharpQueryCatalog/CSharpAstParser 抽象 + Parser/Language/Query 缓存。

## Phase 20 — /compact LLM 摘要（✅）

LlmSummaryChatReducer 实现 IChatReducer（MEAI 稳定 API，非 MAF Experimental SummarizationCompactionStrategy），复用主 chat pipeline 把老消息压成 Summary + 保留最近 N 条；LLM 抛异常时返原 list 不破坏流程。AgentFactory 新增 SummarizationMode（Off/Truncate/Llm），装配到 InMemoryChatHistoryProvider；ChatLoop 加 /compact 命令触发手动压缩。

## Phase 21 — ChatDisplay 测试桩 + 基础 e2e（✅）

ChatDisplay 去掉 `sealed` + 关键渲染方法改 `virtual`，派生 TestChatDisplay 拦截渲染，避开 Spectre.Console 真实 TTY。新增 ChatLoopTests + ChatLoopCommandTests + ChatLoopStreamTests + LeakedToolCallParserTests（多模型 wrapper 格式 + leaked XML 重试）。

## Phase 22 — 6 条 e2e 集成测试（✅）

新增 ChatLoopE2ETests（6 条端到端场景）：多工具串联（Read+Glob+Grep）/ 审批流 OutsideWorkspace 拒绝 / Subagent 链（主 Task 嵌套 Read）/ 流式 Cancellation 干净退出 / Leaked ToolCall 兜底 / Session 持久化 round-trip。用 FakeChatClient + 真实 AgentFactory 跑 ChatLoop.RunAsync 完整流程，断言渲染层（CapturedChunks）+ 事件流顺序（FakeFrameworkTrace.Published）+ Agent 副作用（FakeChatClient.Calls）。
- 441 tests / 0 fail（1 skip, 总 442）

## Phase 23 - 权限策略兜底语义修正（✅）

ConfigurablePermissionPolicy.Evaluate 兜底分支从 `Deny("no allow rule matches; allow-list is restrictive")` 改成 `Ask("not in allow-list; command requires approval")`。新语义:只有显式 deny 命中才静默拒绝,allow 列表未配/未命中的工具调用一律走 TuiApprovalCallback 审批面板,用户同意即继续。修正前的"白名单兜底 Deny"导致用户只配 Bash(*)/PowerShell(*) 时 WriteFile/EditFile 等工具被硬拦,无法走审批。测试 22 个断言 Deny→Ask + 4 个方法名同步 + 14 处注释更新。
- 595 tests / 0 fail（1 skip, 总 596）
