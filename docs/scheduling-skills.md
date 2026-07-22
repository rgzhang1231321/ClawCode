# ClawCode 调度子系统 + Skill 调用集成

> 适用范围：解释 ClawCode 调度子系统（cron / wakeup / monitor）如何与 Skill 子系统协同。
> 核心结论：**方案 B** — 调度任务的 prompt 里写 `Load skill <name> then <what to do>`，LLM 收到 prompt 后自然调 `LoadSkill` 工具加载并执行 skill 正文，**零接口改动**。

---

## 0. 设计决策摘要

| 编号 | 决策 | 理由 |
|------|------|------|
| S1 | 调度任务不直接"调用 skill" | Skill 是被动 markdown 文档，注入器只负责把 prompt 灌进对话；LLM 自行决定如何调 LoadSkill |
| S2 | prompt 文本里编码 skill 引用 | `Load skill <name> then <do X>` 是自然语言指令，LLM 遵循度高 |
| S3 | 不在 cron/wakeup 记录里加 skill 字段 | prompt 已经是自由文本，再加结构化字段冗余 |
| S4 | 调度子系统只发 `scheduling.skill.reference` trace，不校验 skill 是否存在 | LLM 调 LoadSkill 工具时拿到 "skill not found" 错误即可，调度侧提前校验意义不大 |

### 为什么不走其他方案

| 方案 | 评估 |
|------|------|
| A. 扩展 `IAgentInjector` 接口加 `InjectSkillAsync(skillName, args, sourceId)` | 接口改动大，TUI/IPC 两端都要改；injector 注入 skill markdown 跟"LLM 调工具加载 skill"语义混乱 |
| **B. prompt 编码 skill 调用** ✅ | 零接口改动，跟现有 skill 模型一致；LLM 对"Load skill X"指令遵循度高 |
| C. 引入 `SkillExecutor` 跑 frontmatter entry script | 跟现有"LLM 调工具体系"模型冲突；工程量大 |

---

## 1. 调度工具的 prompt 写法

### 1.1 cron 任务

LLM 调 `CronCreate` 工具时，**prompt** 参数支持自然语言指令：

```text
Load skill git-commit then review my staged changes and suggest a commit message
```

```text
Load skill code-review then run a security audit on src/
```

```text
Load skill daily-standup then summarize my git activity since yesterday
```

**LLM 收到 fire 的 prompt 后：**
1. 看到 `Load skill <name>` → 调 `LoadSkill` 工具加载 skill 正文（markdown + 资产 + 工具校验）
2. 按 skill 正文里的指令继续执行（往往再调 Bash / PowerShell / MCP 等工具）

### 1.2 wakeup 任务

```text
Load skill pomodoro then notify me to take a break
```

```text
in 30m, Load skill daily-summary then email me a status update
```

LLM 收到 wakeup 触发时同样按"先 LoadSkill，再按 skill 正文执行"流程。

### 1.3 monitor 任务

monitor 不直接接 prompt（其触发的是 `monitor_match` / `monitor_done` 事件），但事件文本里也支持 skill 引用：

```text
[Monitor match] id=mon-aaaaaa pattern=build-failed
[Monitor done] id=mon-aaaaaa status=exited exit=1
```

LLM 收到这些事件时，可以自主决定要不要 `Load skill incident-response` 之类 — 跟 cron/wakeup 同源，行为一致。

---

## 2. trace 可观测性

调度子系统在加任务时会扫 prompt，找 `Load skill <name>` 引用并发 trace 事件 `scheduling.skill.reference`：

```text
decision: scheduling.skill.reference
context:  kind=cron id=cron-abc123 skillName=git-commit
outcome:  referenced
```

### 2.1 匹配规则

- 大小写不敏感：`load skill foo` / `LOAD SKILL FOO` / `Load Skill Foo` 都匹配
- 允许英文/数字/连字符/下划线/点：`Load skill my-skill_v1.0`
- 单词边界：`Load` 前后是词边界，避免误匹配 `Unloaded skill` 之类
- 多次出现 → 多个 trace 事件
- 不校验 skill 是否存在：避免调度子系统耦合 SkillToolRegistry；LLM 调 LoadSkill 失败时拿到错误即可

### 2.2 没匹配到时

不发送 `scheduling.skill.reference` 事件。TracePanel / debug 日志里看不到 ≠ 调度出 bug，只是 prompt 里没引用 skill。

### 2.3 手工验证 trace

打开 `~/.clawcode/logs/framework.log`（或 TracePanel UI），看 `scheduling.skill.reference` 行：

```text
[trace] decision_recorded decision=scheduling.skill.reference context="kind=cron id=cron-abc123 skillName=git-commit" outcome=referenced
```

---

## 3. 工具描述更新

Phase 17 同步更新了 `CronCreate` / `ScheduleWakeup` 工具的 description，把"prompt 可写 'Load skill X then Y'"的用法写进 LLM 可见的系统提示词。这样 LLM 第一次见到这两个工具时就自然知道可以这样用。

完整描述见：
- [src/ClawCode.Agents/Tools/CronCreateTool.cs](../src/ClawCode.Agents/Tools/CronCreateTool.cs)
- [src/ClawCode.Agents/Tools/ScheduleWakeupTool.cs](../src/ClawCode.Agents/Tools/ScheduleWakeupTool.cs)

---

## 4. 端到端验证

详见 [tests/E2E/SCHEDULING_E2E_CHECKLIST.md §10](../tests/E2E/SCHEDULING_E2E_CHECKLIST.md) 的"Skill 调用 via prompt"手工验证步骤。

核心场景：
1. 创建测试 skill `hello-skill`（一个简单 markdown 文档）
2. LLM 调 `CronCreate`，prompt 写 `Load skill hello-skill then greet me`
3. 等 cron 到点 fire
4. LLM 收到 prompt → 调 `LoadSkill("hello-skill")` → 加载 skill 正文 → 按 skill 正文执行
5. 验证 trace 里能看到 `scheduling.skill.reference` 事件

---

## 5. 反模式防护

不要做以下事情：

- ❌ 在 cron job record 里加 `SkillName` 字段 — prompt 已经是自由文本，加结构化字段冗余
- ❌ 扩展 `IAgentInjector` 接口加 `InjectSkillAsync` — 改动面太大
- ❌ 引入 `SkillExecutor` 跑 frontmatter entry script — 跟 LLM 调工具体系冲突
- ❌ 在调度子系统里校验 skill 名字是否存在 — 耦合 SkillToolRegistry，调度应保持中立
- ❌ 写 `Load skill <name>` 之外的引用格式（`Use skill`、`@skill` 之类） — 工具描述里只教一种格式，LLM 跟得住
