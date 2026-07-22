# 调度子系统 E2E 验证手册 (Phase 9-11)

本手册覆盖 Phase 1-11 落地的 5 个调度工具的端到端手动验证流程:CronCreate / CronDelete / CronList / ScheduleWakeup / Monitor。
跑之前先确认环境就绪:已发布单文件 CLI,北京时间默认,SchedulingConfig.DefaultTimezone="Asia/Shanghai"。

## 自动化覆盖矩阵

| Section | 主题 | TUI 路径 | IPC 路径 | 插件路径 |
|---|---|---|---|---|
| 1 | CronCreate + List + Delete | ❌ 需 LLM | ❌ 需 LLM | ❌ 需 LLM |
| 2 | ScheduleWakeup (one-shot) | ❌ 需 LLM + 自然语言解析 | ❌ 需 LLM | ❌ 需 LLM |
| 3 | Monitor (block) | ❌ 需 LLM + 真实进程 | ❌ 需 LLM | ❌ 需 LLM |
| 4 | Monitor (background + 轮询) | ❌ 需 LLM | ❌ 需 LLM | ❌ 需 LLM |
| 5 | 子分钟 cron | ❌ 需 LLM | ❌ 需 LLM | ❌ 需 LLM |
| 6 | 北京时间验证 | ❌ 需 LLM | ❌ 需 LLM | ❌ 需 LLM |
| 7 | 持久化(IPC wakeup_event) | ❌ 仍手工(TUI 横幅) | ✅ `IpcSchedulingEndToEndTests.E2E_持久化cron到期_IpcAgentInjector发wakeup_event` | ❌ 需插件 F5 手动 |
| 10 | VSCode 插件 wakeup_event UI | — | — | ❌ 需 F5 手动 |

**Section 7 IPC 路径**已被 `tests/ClawCode.Tests/Host/Ipc/IpcSchedulingEndToEndTests.cs` 覆盖:预置 `cron-jobs.json`(`*/2 * * * * *` 6-field),spawn `clawcode --ipc stdio`,等 `wakeup_event` 顶层事件(Prompt/SourceId/Kind 三字段),shutdown。手测 §7.6 的 TUI 横幅部分仍需手工(自动化只覆盖 IPC 协议层)。

**Section 10** 需 F5 启动 Extension Dev Host 验证,见 `vscode-extension/TESTING.md` 方式 A。

## 0. 前置准备

1. 跑全套验证 + 发布:
   ```powershell
   .\build\verify-all.ps1
   ```
   产物路径:`build\dist\win-x64\clawcode.exe`

2. 准备测试工作区(全新,避免污染真实项目):
   ```powershell
   mkdir C:\tmp\clawcode-sched-e2e
   cd C:\tmp\clawcode-sched-e2e
   ```

3. 备份并清空持久化文件(避免前次实验残留):
   ```powershell
   $home = "$env:USERPROFILE\.clawcode"
   if (Test-Path "$home\cron-jobs.json") { Move-Item "$home\cron-jobs.json" "$home\cron-jobs.bak.json" }
   ```

4. 确认 `~\.clawcode\appsettings.json` 的 Scheduling 段含:
   ```json
   "Scheduling": {
     "Enabled": true,
     "DefaultTimezone": "Asia/Shanghai",
     "Allow": ["CronCreate(*)", "CronDelete(*)", "CronList(*)", "ScheduleWakeup(*)"],
     "Deny": []
   }
   ```

## 1. CronCreate + CronList + CronDelete

**自动化状态:❌ 需手工**(Section 7 IPC 路径的 wakeup_event 推送已被 `IpcSchedulingEndToEndTests` 覆盖,但工具调用本身需 LLM)。

启动 TUI:
```powershell
.\build\dist\win-x64\clawcode.exe
```

(以下命令在 TUI 内执行)

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 1.1 | 输入"创建一个每分钟触发一次的定时任务,提示是 say minute tick" | LLM 调 CronCreate,返回 id 形如 cron-xxxxxx |
| 1.2 | 输入"列出所有 cron 任务" | LLM 调 CronList,看到刚创建的 cron,NextFireAt 是下一分钟整点(Beijing 时间) |
| 1.3 | 等 60-90 秒 | TUI 顶部弹 "🔥 cron-fired: say minute tick" 横幅,然后 LLM 收到 prompt 并回复 |
| 1.4 | 输入"删除刚才那个 cron" | LLM 调 CronDelete,任务列表清空 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 2. ScheduleWakeup (one-shot)

**自动化状态:❌ 需手工**(需 LLM 调 ScheduleWakeup + 自然语言时间解析)。

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 2.1 | 输入"30 秒后提醒我提交代码" | LLM 调 ScheduleWakeup(when="in 30s") |
| 2.2 | 等 30-35 秒 | TUI 顶部弹 "⏰ wakeup-fired: 提交代码" 横幅 |
| 2.3 | 输入"用 natural language 排个明天早上 9 点的提醒" | LLM 调 ScheduleWakeup(when="tomorrow at 9am"),fireAt 是明天 09:00 Beijing(= 01:00 UTC) |
| 2.4 | 输入"用 ISO 时间排个 2026-12-31T23:59:00+08:00 的提醒" | LLM 调 ScheduleWakeup(when 含 ISO),fireAt 正确 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 3. Monitor (block 模式)

**自动化状态:❌ 需手工**(需 LLM 调 Monitor + 真实子进程 + 审批面板)。

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 3.1 | 输入"运行 cmd /c echo hello-world,等结果" | LLM 调 Monitor(command="cmd /c echo hello-world", background=false) |
| 3.2 | (审批面板出现,因为 Monitor 默认需审批) | 选 y(单次批准) |
| 3.3 | 等 2-5 秒 | 返回结果含 "hello-world" |
| 3.4 | 输入"跑一个 30 秒 sleep 的命令,timeout 设 5 秒,应该超时" | LLM 调 Monitor(command="ping -n 30 127.0.0.1", durationMs=5000) |
| 3.5 | 等 6-8 秒 | 返回结果含 "timeout" 或 status=timeout |

✅ 通过 / ❌ 失败 + 备注: ____________

## 4. Monitor (background 模式 + 轮询)

**自动化状态:❌ 需手工**(需 LLM 调 Monitor + 真实子进程)。

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 4.1 | 输入"后台跑一个 ping,持续 30 秒" | LLM 调 Monitor(command="ping -n 30 127.0.0.1", background=true) |
| 4.2 | (审批面板,选 y) | 立即返回 mon-xxxxxx id |
| 4.3 | 输入"查那个 monitor 的状态" | LLM 调 Monitor(command="mon-xxxxxx"),返回 status=running + 部分输出 |
| 4.4 | 等 30 秒,再次查询 | status=exited,exit code=0,完整输出 |
| 4.5 | 输入"取消那个 monitor" | LLM 调 Monitor(command="mon-xxxxxx")(cancel 路径)或 SubagentStop 类似 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 5. 子分钟 cron (Phase 9 新增)

**自动化状态:❌ 需手工**(需 LLM 调 CronCreate)。6 字段 cron 解析已被 `CronExpressionSubMinuteTests` 单测覆盖。

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 5.1 | 输入"每 15 秒触发一次的 cron,提示 'ping'" | LLM 调 CronCreate(cron="*/15 * * * * *") |
| 5.2 | 等 16-20 秒 | 看到 1 次 cron-fired 横幅 |
| 5.3 | 再等 15 秒 | 看到第 2 次 cron-fired 横幅 |
| 5.4 | 输入"列出 cron" | 看到 NextFireAt 是下个 15 秒倍数 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 6. 北京时间验证 (Phase 9 新增)

**自动化状态:❌ 需手工**(需 LLM 调 CronCreate)。TZ 换算逻辑已被 `CronTimezoneTests` + `CronPersistenceStoreTimezoneTests` 单测覆盖。

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 6.1 | 输入"创建一个 cron 每天 9 点触发,不指定 timezone" | LLM 调 CronCreate(cron="0 9 * * *") |
| 6.2 | 输入"列出 cron" | NextFireAt 是明天 01:00 UTC(= 明天 09:00 Beijing),**不是**明天 09:00 UTC |
| 6.3 | 删除此 cron | 清理 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 7. 持久化 (重启保留)

**自动化状态**:IPC 路径 ✅ `IpcSchedulingEndToEndTests.E2E_持久化cron到期_IpcAgentInjector发wakeup_event`(预置 cron-jobs.json + spawn CLI + 等 wakeup_event);TUI 横幅渲染 ❌ 仍需手工。

**自动化已覆盖的子项**:7.1 / 7.2 / 7.3 / 7.4 的 IPC 等价路径(预置文件 + spawn + hello + wakeup_event + shutdown)。手测时可跳过这些,聚焦 7.5 的 TUI 横幅与 7.6 的北京时区可视化。

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 7.1 | 输入"创建每 5 分钟的 cron,提示是 'persist check'" | 创建成功 |
| 7.2 | 输入 /exit 退出 CLI | 正常退出 |
| 7.3 | 检查 `~\.clawcode\cron-jobs.json` | 看到刚才创建的 cron |
| 7.4 | 重启 CLI:`.\build\dist\win-x64\clawcode.exe` | 启动欢迎屏 |
| 7.5 | 输入"列出 cron" | 刚才那个 cron 还在,NextFireAt 正确(按 Beijing 时区计算) |
| 7.6 | 等到 fire 时间(或调短 duration) | 横幅出现,提示 'persist check' |

✅ 通过 / ❌ 失败 + 备注: ____________

## 8. 清理

测试结束后:
```powershell
$home = "$env:USERPROFILE\.clawcode"
if (Test-Path "$home\cron-jobs.bak.json") { Move-Item "$home\cron-jobs.bak.json" "$home\cron-jobs.json" -Force }
# 或者干脆清掉测试残留:
Remove-Item "$home\cron-jobs.json" -ErrorAction SilentlyContinue
```

## 9. 已知限制

- **DST 时区**:Phase 9.0 的 timezone 偏移换算在 DST 切换日有 ±1h 误差,固定偏移时区(Asia/Shanghai 等)不受影响
- **持久化 timezone**:Phase 9.1 修复后,重启后的首次 NextFireAt 已按 TZ 计算;若发现 UTC 漂移,提交 bug 报告
- **工具内部 TZ 解析**:Monitor 工具的 command 解析不受 TZ 影响(子进程继承 system TZ)

## 10. VSCode 插件 wakeup_event UI (Phase 11 新增)

**自动化状态:❌ 需 F5 手动**。插件层 `wakeupNotification.ts` + `wakeupEvent.test.ts` 已单测覆盖纯逻辑;UI 渲染 + vscode.window.showInformationMessage 弹窗需 Dev Host 验证。

### 10.1 准备 Extension Dev Host

1. 在 VSCode 打开 `d:\code\ClawCode\vscode-extension\` 作为工作区
2. 按 `F5` 选择 "Run ClawCode Extension" 配置
3. 弹出的新 VSCode 窗口就是 Extension Dev Host
4. 状态条应从 "未启动" -> "已就绪" + model 名

### 10.2 预置持久化 cron + 启动 IPC

在 Dev Host 背景下,主仓库已发布的 CLI 会自动启动 `--ipc stdio` 模式。预置 cron-jobs.json:

```powershell
$cronJson = @{
  items = @(
    @{
      id = "cron-plugintest"
      cron = "*/2 * * * * *"  # 6-field,每 2 秒
      description = "插件 wakeup_event UI 手测"
      prompt = "plugin test wakeup ping"
      timezone = "Asia/Shanghai"
      oneShot = $false
      createdAt = "2026-01-01T00:00:00Z"
      lastFiredAt = $null
      nextFireAt = "2026-01-01T00:00:02Z"
      fireCount = 0
    }
  )
} | ConvertTo-Json -Depth 5
$cronJson | Set-Content "$env:USERPROFILE\.clawcode\cron-jobs.json"
```

(或在主仓库 CLI TUI 里用 CronCreate 创建,然后退出 -- 持久化文件即已就位)

### 10.3 验证 wakeup_event UI

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 10.3.1 | 等 2-4 秒(cron 到期)| 右下角弹 `vscode.window.showInformationMessage` 通知:`🔥 cron-fired: plugin test wakeup ping`,按钮"发送到 Chat" / "忽略" |
| 10.3.2 | 看 Chat 视图 | `#messages` 区域出现 `.wakeup-banner` 块,kind=cron 时橙色 + 🔥 header,prompt 预览(>100 字截断) |
| 10.3.3 | 点通知"发送到 Chat" | 通知消失,Chat 视图把 prompt 作为新消息发送给 CLI |
| 10.3.4 | 看 CLI 响应 | CLI 收到 send 请求,LLM 处理 prompt,响应流回 Chat 视图 |
| 10.3.5 | 等下一次 cron 到期 | 通知再次弹出;点"忽略" | 通知消失,Chat 视图无新消息 |
| 10.3.6 | 等 30 秒不操作通知 | 通知自动超时(30s),视为忽略 |

### 10.4 验证 ScheduleWakeup kind 区分

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 10.4.1 | 用 ScheduleWakeup 工具或预置 wakeup-jobs.json,3 秒后 fire | 通知 header 是 `⏰ wakeup-fired`(蓝色),不是 🔥(橙色) |
| 10.4.2 | Chat 视图 banner 颜色 | `.wakeup-banner[data-kind="wakeup"]` 蓝色;`data-kind="cron"` 橙色 |

### 10.5 已知限制

- 通知 30s 超时,过期视为忽略(不 enqueue)
- 快速 fire 多个 cron 时,通知可能堆叠;VSCode 通知队列由系统管理
- "发送到 Chat" 走现有 `sendMessage(prompt)` 路径,会自动注入当前 editor context(跟用户手输等价)

## 11. Skill 调用 via prompt (Phase 17 新增)

**自动化状态**:❌ 需手工。`scheduling.skill.reference` trace 已被 `SchedulingRegistryTraceTests` 单测覆盖,但完整 LLM "Load skill → 加载 → 执行"流程需真实 LLM 验证。

背景:调度任务的 prompt 里可以直接写 `Load skill <name> then <do X>`,LLM 收到 fire 的 prompt 后自然调 `LoadSkill` 工具加载 skill 正文再按指令执行。详见 [docs/scheduling-skills.md](../../docs/scheduling-skills.md)。

### 11.1 准备测试 skill

在 ClawCode skill 目录下创建一个简单的 hello skill:

```powershell
# 用户 skill 目录(优先级最高)
mkdir "$env:USERPROFILE\.clawcode\skills\hello-skill" -Force
@'
---
name: hello-skill
description: 简单的 hello skill,验证 LoadSkill 加载流程
triggers: ["hello", "greet"]
---

# Hello Skill

请输出 "Hello from skill!" 然后用 echo 工具打印 "skill-loaded-ok"。
'@ | Set-Content "$env:USERPROFILE\.clawcode\skills\hello-skill\SKILL.md"
```

### 11.2 创建引用 skill 的 cron

启动 TUI:
```powershell
.\build\dist\win-x64\clawcode.exe
```

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 11.2.1 | 输入"创建一个 30 秒后触发的 wakeup,提示是 Load skill hello-skill then greet me" | LLM 调 ScheduleWakeup,返回 wakeup-xxxxxx |
| 11.2.2 | 看 `~\.clawcode\framework.log`(或 TracePanel) | 看到 `scheduling.skill.reference` 决策事件,context 含 `kind=wakeup skillName=hello-skill` |
| 11.2.3 | 等 30-35 秒 | TUI 收到 wakeup prompt,LLM 调 LoadSkill("hello-skill") 工具 |
| 11.2.4 | 观察 LLM 行为 | 加载 skill 后 LLM 按 skill 正文执行:输出 "Hello from skill!" + 调 echo 工具打印 "skill-loaded-ok" |

### 11.3 cron + skill 验证

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 11.3.1 | 输入"创建每 2 分钟的 cron,提示是 Load skill hello-skill then run it" | LLM 调 CronCreate,返回 cron-xxxxxx |
| 11.3.2 | 看 trace | 看到 `scheduling.skill.reference` 事件,context 含 `kind=cron skillName=hello-skill` |
| 11.3.3 | 等 2 分钟 | TUI 顶部弹 🔥 横幅;LLM 收到 prompt → 调 LoadSkill → 按 skill 正文执行 |

### 11.4 多个 skill 引用验证

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 11.4.1 | 创建第二个 skill `second-skill`(跟 hello-skill 类似,但输出 "Hello from second!") | OK |
| 11.4.2 | 输入"创建 30 秒后 wakeup,提示是 Load skill hello-skill then A; then Load skill second-skill then B" | LLM 调 ScheduleWakeup |
| 11.4.3 | 看 trace | 看到 2 个 `scheduling.skill.reference` 事件,skillName 分别是 hello-skill 和 second-skill |
| 11.4.4 | 等 30-35 秒 | LLM 先加载 hello-skill 执行 A,再加载 second-skill 执行 B(LLM 自己组织顺序) |

### 11.5 引用不存在的 skill(负向验证)

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 11.5.1 | 输入"创建 wakeup,提示是 Load skill nonexistent-skill then do X" | 创建成功(调度子系统不校验) |
| 11.5.2 | 等到 fire | LLM 收到 prompt,调 LoadSkill("nonexistent-skill") 拿到错误,LLM 据此决定如何处理(可能告知用户 skill 不存在) |

### 11.6 已知限制

- 调度子系统不校验 skill 名字是否存在 — 依赖 LLM 调 LoadSkill 失败时自行决定如何处理
- `Load skill` 之外的大小写变体(`load skill`、`LOAD SKILL`)都识别,但 `Use skill` / `@skill` 等替代语法不识别(工具描述只教一种格式)
- skill 正文不能反注入(注入器只塞 prompt,skill markdown 由 LoadSkill 工具返回),但 LLM 行为上等价