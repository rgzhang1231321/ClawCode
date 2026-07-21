# 调度子系统 E2E 验证手册 (Phase 9)

本手册覆盖 Phase 1-9 落地的 5 个调度工具的端到端手动验证流程:CronCreate / CronDelete / CronList / ScheduleWakeup / Monitor。
跑之前先确认环境就绪:已发布单文件 CLI,北京时间默认,SchedulingConfig.DefaultTimezone="Asia/Shanghai"。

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

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 2.1 | 输入"30 秒后提醒我提交代码" | LLM 调 ScheduleWakeup(when="in 30s") |
| 2.2 | 等 30-35 秒 | TUI 顶部弹 "⏰ wakeup-fired: 提交代码" 横幅 |
| 2.3 | 输入"用 natural language 排个明天早上 9 点的提醒" | LLM 调 ScheduleWakeup(when="tomorrow at 9am"),fireAt 是明天 09:00 Beijing(= 01:00 UTC) |
| 2.4 | 输入"用 ISO 时间排个 2026-12-31T23:59:00+08:00 的提醒" | LLM 调 ScheduleWakeup(when 含 ISO),fireAt 正确 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 3. Monitor (block 模式)

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 3.1 | 输入"运行 cmd /c echo hello-world,等结果" | LLM 调 Monitor(command="cmd /c echo hello-world", background=false) |
| 3.2 | (审批面板出现,因为 Monitor 默认需审批) | 选 y(单次批准) |
| 3.3 | 等 2-5 秒 | 返回结果含 "hello-world" |
| 3.4 | 输入"跑一个 30 秒 sleep 的命令,timeout 设 5 秒,应该超时" | LLM 调 Monitor(command="ping -n 30 127.0.0.1", durationMs=5000) |
| 3.5 | 等 6-8 秒 | 返回结果含 "timeout" 或 status=timeout |

✅ 通过 / ❌ 失败 + 备注: ____________

## 4. Monitor (background 模式 + 轮询)

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 4.1 | 输入"后台跑一个 ping,持续 30 秒" | LLM 调 Monitor(command="ping -n 30 127.0.0.1", background=true) |
| 4.2 | (审批面板,选 y) | 立即返回 mon-xxxxxx id |
| 4.3 | 输入"查那个 monitor 的状态" | LLM 调 Monitor(command="mon-xxxxxx"),返回 status=running + 部分输出 |
| 4.4 | 等 30 秒,再次查询 | status=exited,exit code=0,完整输出 |
| 4.5 | 输入"取消那个 monitor" | LLM 调 Monitor(command="mon-xxxxxx")(cancel 路径)或 SubagentStop 类似 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 5. 子分钟 cron (Phase 9 新增)

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 5.1 | 输入"每 15 秒触发一次的 cron,提示 'ping'" | LLM 调 CronCreate(cron="*/15 * * * * *") |
| 5.2 | 等 16-20 秒 | 看到 1 次 cron-fired 横幅 |
| 5.3 | 再等 15 秒 | 看到第 2 次 cron-fired 横幅 |
| 5.4 | 输入"列出 cron" | 看到 NextFireAt 是下个 15 秒倍数 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 6. 北京时间验证 (Phase 9 新增)

| 步骤 | 操作 | 期望结果 |
|------|------|----------|
| 6.1 | 输入"创建一个 cron 每天 9 点触发,不指定 timezone" | LLM 调 CronCreate(cron="0 9 * * *") |
| 6.2 | 输入"列出 cron" | NextFireAt 是明天 01:00 UTC(= 明天 09:00 Beijing),**不是**明天 09:00 UTC |
| 6.3 | 删除此 cron | 清理 |

✅ 通过 / ❌ 失败 + 备注: ____________

## 7. 持久化 (重启保留)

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