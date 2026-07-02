# ClawCode 架构演进计划

## 1. 当前状态速览

| 功能 | 状态 | 备注 |
|------|------|------|
| 技能系统(SKILL.md) | ✅ **已有** | SkillScanner / SkillRuntime / SkillTriggerMatcher, 3 个扫描目录, ChatLoop 已接 `/skills` 和自动触发 |
| 会话持久化 | ✅ **已有** | SessionStore + auto-save + `/save /sessions /resume` |
| 权限策略 | ✅ **已有** | ConfigurablePermissionPolicy (Allow/Deny/Ask), 但**未持久化**到文件 |
| 配置系统 | ✅ **已有** | 三层加载(env var > appsettings.json > defaults), 6 个 section |
| Trace 事件 | ✅ **已有** | 6 种 FrameworkEvent, Channel 异步发布 |
| 决策历史/检查点 | ❌ **缺失** | 无决策事件模型, 无 /checkpoint |
| 记忆系统(长期/每日) | ❌ **缺失** | 只有会话回放(SerializeSession), 无"学到的东西"记录 |
| 身份系统 | ❌ **缺失** | AgentConfig.Name 只是个字符串, 无 agent persona / workspace identity |
| 个性化 System Prompt | ❌ **缺失** | AgentSystemPrompt.Default 是硬编码 const string |
| 权限文件持久化 | ❌ **缺失** | 重启后 grant 和 Allow/Deny 规则全丢 |
| 反馈收集 | ❌ **缺失** | 无点赞/点踩机制 |
| 宏命令 | ❌ **缺失** | 无用户自定义工作流 |
| 诊断面板 | ❌ **缺失** | 无 `/status` 无 `/diagnose` |

---

## 2. 分阶段演进计划

### Phase A: 身份 + 个性化 Prompt

**为什么先做**: 这是后续所有系统的基础。身份数据决定 session 名称、记忆署名人、system prompt 注入。

**改动量**: 2 个文件新增, 1 个文件修改

- **A1** — `src/ClawCode.Core/Models/AgentIdentity.cs`
  ```csharp
  public sealed record AgentIdentity
  {
      public string DisplayName { get; init; } = "ClawCode";
      public string Style { get; init; } = "professional";  // professional | casual | terse
      public IReadOnlyList<string> Specialties { get; init; } = Array.Empty<string>();
      public string PreferredLanguage { get; init; } = "en";
  }
  ```
- **A2** — `src/ClawCode.Core/Models/WorkspaceContext.cs`
  ```csharp
  public sealed record WorkspaceContext
  {
      public string Owner { get; init; } = "";         // "开发者名字"
      public string ProjectName { get; init; } = "";   // 从 workspace 目录名自动检测
      public string[] Tags { get; init; } = Array.Empty<string>();
  }
  ```
- **A3** — `src/ClawCode.Agents/PromptEngineering/SystemPromptBuilder.cs`
  - 把 `AgentSystemPrompt.Default` 从 const string 改成动态拼接
  - 注入 display name / specialties / workspace context
  - 保持跟当前 prompt 语义一致,只是变温
- **A4** — 改 `Program.cs` + `AgentConfig`
  - AgentConfig 加 `Identity` 和 `WorkspaceContext` 字段
  - Program.cs 装配时填充(从 identity.json 读或自动识别)

**验证**: `dotnet build` + 启动 TUI 看 system prompt 是否包含 "My name is ClawCode" etc.

**不做的**: 不引入 identity.json 文件,先用程序内默认值 + env var 覆盖

---

### Phase B: 记忆系统

**为什么先做**: 决策追踪和权限学习都需要"持久化存储", 记忆系统是它们的基础设施。

**改动量**: 3-4 个文件新增

- **B1** — `src/ClawCode.Core/Memory/IMemoryStore.cs`
  ```csharp
  public interface IMemoryStore
  {
      Task WriteAsync(string category, string topic, string content, CancellationToken ct);
      Task<IReadOnlyList<MemoryEntry>> QueryAsync(string category, string query, int maxResults = 5, CancellationToken ct);
      Task CleanupAsync(int olderThanDays, CancellationToken ct);
  }
  public sealed record MemoryEntry(string Category, string Topic, string Content, DateTime CreatedAt, IReadOnlyList<string> Tags);
  ```
- **B2** — `src/ClawCode.Agents/Memory/FileSystemMemoryStore.cs`
  - 存到 `~/.clawcode/memory/` 目录
  - 每个 category 一个子目录, 每个 topic 一个 .md 文件
  - 追加模式 + 幂等写入
- **B3** — 改 `ChatLoop.cs`
  - 每个 session 结束/检查点时自动写一条 memory
  - 新 session 启动时 Query 最近的 3-5 条注入到 user message

**验证**: 聊完一个 session → 检查 `~/.clawcode/memory/` 下有没有文件 → 启动新/恢复会话看 memory 是否注入

**不做的**: 不引入 embedding/向量搜索。Phase B 用关键词 + 文件修改时间排序, 够用。

---

### Phase C: 决策追踪 + 检查点

**改动量**: 2 个文件新增, 1 个文件修改

- **C1** — `FrameworkEvent.DecisionRecorded` (加到现有 FrameworkEvent 层级)
  ```csharp
  public sealed record DecisionRecorded(string Decision, string Context, string Outcome, int DurationMs) : FrameworkEvent(DateTimeOffset.UtcNow);
  ```
- **C2** — `src/ClawCode.TUI/Commands/CheckpointCommand.cs`
  - `/checkpoint` 命令: 手动触发一次完整决策链快照
  - 显示最近 N 条决策记录
- **C3** — 改 `ChatLoop` 或 `ClawCode.cs`
  - 在 `HandleCommandAsync` 加 `/checkpoint` route
  - 工具调用前后 publish `DecisionRecorded`

**为什么跟 Phase B 绑定**: 检查点的"快照"数据存到 `~/.clawcode/checkpoints/`, 复用 Phase B 的 IMemoryStore 模式。

**验证**: 调几个工具 → `/checkpoint` → 看到决策链

---

### Phase D: 权限持久化 + 权限学习

**改动量**: 2 个文件新增, 1-2 个修改

- **D1** — `src/ClawCode.Agents/Tools/PermissionStore.cs`
  - 读/写 `~/.clawcode/permissions.json`
  - 格式: `{ "policies": {"ToolName(pattern)": "allow|deny|ask"}, "grants": [...], "auditLog": [...] }`
- **D2** — 改 `ConfigurablePermissionPolicy`
  - 启动时从 PermissionStore 加载文件规则
  - 运行时新增规则写入文件
  - audit log 追加
- **D3** — `src/ClawCode.Agents/Tools/PermissionLearner.cs` (可选, 低优先级)
  - 统计 auditLog: 用户一直允许的 `ask` 操作 → 建议升成 `allow`
  - 输出建议, 不自动修改(防隐私泄露)

**验证**: 启动时权限规则从文件加载 → 运行时批准一个新 grant → 检查文件是否写入 → 重启后 grant 仍在

---

### Phase E: 诊断面板

**改动量**: 1 个文件新增, 1 个修改

- **E1** — `src/ClawCode.TUI/Diagnostics/StatusPanel.cs`
  - 用 Spectre.Console Panel + Table 画一个系统状态仪表盘
  - 展示: agent info / 技能数 / 权限规则数 / 记忆条目数 / 最近活动
- **E2** — 改 `ChatLoop.HandleCommandAsync` 加 `/status` 命令

**验证**: 启动 TUI → `/status` → 看到状态面板渲染

---

### Phase F: 宏命令

**改动量**: 2 个文件新增, 1 个修改

- **F1** — `src/ClawCode.TUI/Commands/MacroRegistry.cs`
  - 读/写 `~/.clawcode/macros.json`
  - 宏定义: `{ "name": "build-test", "description": "...", "steps": ["dotnet build", "dotnet test"] }`
- **F2** — 改 `ChatLoop.HandleCommandAsync`
  - `/macro list`, `/macro save`, `/macro run`, `/macro delete`

---

### Phase G: 反馈系统

**改动量**: 1 个文件新增, 1 个修改

- **G1** — `src/ClawCode.TUI/Feedback/FeedbackCapture.cs`
  - 在 ChatDisplay 回应结束后显示 `👍 👎`
  - 收集反馈写到 `~/.clawcode/feedback.jsonl`
- **G2** — 改 `ChatLoop` 或 `ChatDisplay`
  - 调用的时机: 每次 LLM 回复完成(`RenderStreamingAsync` 结束时)

---

## 3. 构建顺序

```
Phase A (身份 + 个性化 Prompt)
     ↓
Phase B (记忆系统) ←── Phase C (决策追踪)  这两个可以并行
     ↓
Phase D (权限持久化 + 学习)
     ↓
Phase E (诊断面板) ── 依赖 A + B + D 的数据
     ↓
Phase F (宏命令) ── 独立, 跟其他 phases 无耦合
Phase G (反馈系统) ── 独立
```

## 4. 每 Phase 的边界规则

每个 Phase 都是 "可以单独合并的 PR":

| Phase | 不做什么 |
|-------|---------|
| A | 不改现有 prompt 语义, 只在尾部加动态段。不引入外部配置文件, 先用 env var + DI |
| B | 不做向量搜索, 不做 embedding。不做自动清理(删旧文件), 靠用户手动或 Cleanup 命令 |
| C | 不改 IClawAgent 接口契约。DecisionRecorded 只 publish 不存(存的事是 Phase B) |
| D | 不自动修改策略。PermissionLearner 只出建议(提示用户"这个操作经常被批准, 建议加入 allowlist 吗?") |
| E | 不做实时刷新。/status 是拍快照, 不启动定时轮询 |
| F | 不做参数插值。steps 是纯字符串数组, 不支持 `{var}` 模板 |
| G | 不自动调整行为。反馈只收集, 不加权到 routing 或 prompt |

## 5. 关键 API 不变

```
   IClawAgent        → 不变 (SerializeSessionAsync/RestoreSessionAsync 已有)
   IFrameworkTrace   → 只加一个 event 类型 (DecisionRecorded)
   IFrameworkApprovalCallback → 不变
   AgentConfig       → 只加两个属性 (Identity, WorkspaceContext)
   AppConfig         → 只加一个 section (Skills 已有, 不加新的 section)
   ChatLoop          → 每一步只加 1-2 个 case
```

每个 Phase 对现有 71 个单元测试的影响最小, 新增测试跟 Phase 一起提。

## 6. 讨论点

1. **Phase A identity 数据源**: 文件 vs env var vs DI? 建议先用 env var + DI 默认值, 做好为文件做扩展准备
2. **Phase B 记忆格式**: .md 文件 + YAML frontmatter(跟 SKILL.md 风格一致) vs JSON Lines? 建议跟 SKILL.md 一致
3. **Phase D 策略 auto-learn**: 要不要？建议先只做"策略持久化", auto-learn 作为可选后置
4. **Phase G 反馈粒度**: turndown 整体回复 vs 逐段? 建议先做整体 turndown

---

*这份计划不是定稿, 而是探讨起点。标★的条目代表我认为应该先做的。*