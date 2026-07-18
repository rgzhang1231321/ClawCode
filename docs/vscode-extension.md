# ClawCode VSCode 插件使用指南

> 本文档面向 **用户**:从 0 起步,在 VSCode 里安装、配置并跑通 ClawCode AI agent。

---

## 1. 插件能做什么

ClawCode VSCode 插件把 ClawCode CLI 嵌进 VSCode,你在侧边栏的 **Chat 视图** 里跟它对话,让它帮你读代码、改 bug、写脚本、跑命令——跟 Claude Code / Cursor Agent 是同一种 UX,但跑的是你本地的 ClawCode CLI(同一份 Rust/C# TUI,但走 IPC 协议托管)。

**核心功能**(对齐 `vscode-extension/src/extension.ts`):

| 功能 | 说明 |
|------|------|
| Chat 视图 | 侧边栏打开 webview,在输入框里跟 ClawCode 对话 |
| 流式输出 | LLM 生成时实时打印 chunk(text / reasoning) |
| 工具审批 | Bash / WriteFile 等工具调用前弹审批对话框(approve / deny / always) |
| 选区发送 | `Ctrl+Alt+Enter`(macOS `Cmd+Alt+Enter`)把当前选区当 message 发 |
| 上下文自动注入 | 自动带 `activeFile` / `languageId` / `selection` / `diagnostics` / `@file:path` 引用 |
| 进程崩溃恢复 | CLI 崩了自动重启 3 次(指数退避 1s / 2s / 4s) |
| 会话持久化 | `/save` / `/resume` / `/sessions` 在 VSCode 里也能用(Phase 7 起) |

**它 *不* 做的事**:

- 索引整个工作区(只对当前打开的文件 + 用户主动 `@file:path` 引用感兴趣)
- 编辑器内联补全(只做 Chat 视图对话,不抢 InlineSuggest 通道)
- Telemetry / 上传代码到第三方(全本地,你的 LLM key 走 env var,不写盘)

---

## 2. 安装 ClawCode CLI

插件只是个壳子,真正的"AI agent 内核"是 **ClawCode CLI**(`clawcode` / `clawcode.exe`),插件会 spawn 它做 NDJSON IPC。

### 2.1 方式 A:下载预编译的二进制(推荐)

从 [GitHub Releases](https://github.com/clawcode/clawcode/releases) 下载对应平台的压缩包:

| OS | 压缩包 |
|----|--------|
| Windows x64 | `clawcode-win-x64.zip` |
| Linux x64 | `clawcode-linux-x64.zip` |
| macOS Intel | `clawcode-osx-x64.zip` |
| macOS Apple Silicon | `clawcode-osx-arm64.zip` |

解压后任意目录,然后把目录加到 `PATH`,或记下 `clawcode.exe` / `clawcode` 的绝对路径(下一步填进插件配置)。

### 2.2 方式 B:从源码编译

需要 .NET 10 SDK。

```bash
# 1) clone
git clone https://github.com/clawcode/clawcode.git
cd clawcode

# 2) 编译当前平台
./build/publish.sh         # Linux/macOS
powershell -File ./build/publish.ps1 -Rids win-x64   # Windows
```

产物在 `build/publish/<rid>/` 下,跟方式 A 一样加 PATH。

### 2.3 配置 LLM

ClawCode CLI 启动时会读以下两个源(优先级 env var > 配置文件):

1. **`$env:LLM_API_KEY`** 或 `export LLM_API_KEY=sk-...` — 环境变量,**最安全,推荐**
2. **`~/.clawcode/appsettings.json`** — 配置文件(首次启动 CLI 会自动创建最小配置,你手动填 `LLM.ApiKey`)

最小 `appsettings.json` 示例:

```json
{
  "LLM": {
    "Model": "MiniMax-M3",
    "Endpoint": "https://api.minimaxi.com/v1",
    "ApiKey": "sk-..."
  }
}
```

> **反模式**:不要把 ApiKey 写在 `vscode-extension/src/` 里或 VSCode `settings.json` 里,只走 env var / 用户 home 配置。VSCode 插件设计上有意避开 ApiKey 字符串进 settings。

---

## 3. 安装 VSCode 插件

### 3.1 方式 A:从 Marketplace(发布后才有)

1. 打开 VSCode
2. Extensions 面板 → 搜索 **"ClawCode"** → Install
3. 重启 VSCode

### 3.2 方式 B:从 .vsix 本地装

仓库根或 CI artifact 里会有 `clawcode-<version>.vsix`,直接:

```bash
# 命令行
code --install-extension clawcode-0.1.0.vsix

# 或 VSCode 里
# Extensions → ... → Install from VSIX... → 选 clawcode-*.vsix
```

装完后重启 VSCode。

---

## 4. 插件配置

VSCode Settings → 搜 "ClawCode",三个可调项:

| 配置 | 默认 | 说明 |
|------|------|------|
| `clawcode.executablePath` | `clawcode` | CLI 路径。默认依赖 PATH;若没装到 PATH,填绝对路径如 `d:\\code\\ClawCode\\build\\publish\\win-x64\\clawcode.exe` |
| `clawcode.requestTimeoutMs` | 60000 | 单次 IPC 请求超时(毫秒)。LLM 调用可能慢,别设太小 |
| `clawcode.restartMaxAttempts` | 3 | CLI 崩溃后最大重启次数。0 = 不重启,10 = 最多 10 次 |

示例 `settings.json`:

```json
{
  "clawcode.executablePath": "d:\\code\\ClawCode\\build\\publish\\win-x64\\clawcode.exe",
  "clawcode.requestTimeoutMs": 120000,
  "clawcode.restartMaxAttempts": 3
}
```

---

## 5. 跑通 Hello World

### 5.1 验证 CLI 单独能跑

先确保 CLI 本身可用(绕开 VSCode):

```powershell
# Windows
clawcode --version

# 或显式路径
& "d:\code\ClawCode\build\publish\win-x64\clawcode.exe" --version
```

预期:打印版本号(类似 `0.1.0`)并退出。

### 5.2 验证 IPC 链路

手动跑一次 NDJSON IPC 握手(确认 CLI 真能用 `--ipc stdio` 模式):

```bash
# Linux/macOS
./e2e/scripts/run-cli-ipc.sh

# Windows
powershell -File ./e2e/scripts/run-cli-ipc.ps1
```

预期输出:`[PASS] 完整 IPC 链路通过`,并且 stdout 里有 `hello_ack` / `chunk` / `turn_complete` / `result`。详见 `e2e/scripts/` 注释。

### 5.3 跑端到端 .NET 集成测试(可选,推荐在发布流水线里跑)

Phase 8 加了 `tests/ClawCode.Tests/Host/Ipc/IpcLoopEndToEndTests.cs`,会在 .NET test 里 spawn 真实发布的 `clawcode.exe` 走完整流程。

```powershell
# 1) 先发布(任何 RID,本机 OS 对应的就行)
./build/publish.ps1 -Rids win-x64

# 2) 设环境变量启用 E2E 测试
$env:CLAWCODE_E2E_PATH = "d:\code\ClawCode\build\publish\win-x64\clawcode.exe"
$env:LLM_API_KEY       = "sk-你的真实 key"

# 3) 跑 .NET test,过滤 E2E 测试
dotnet test tests/ClawCode.Tests/ClawCode.Tests.csproj `
    --filter "FullyQualifiedName~IpcLoopEndToEndTests" `
    --logger "console;verbosity=detailed"
```

**默认 skip**:没设 `CLAWCODE_E2E_PATH` 时,这两个测试会自动 skip,不会让 CI 误失败。CI 默认流程是:build-and-test → publish → e2e(可选),顺序见 `.github/workflows/build-cli.yml`。

---

## 6. 在 VSCode 里第一次聊天

1. 打开一个项目文件夹(File → Open Folder)
2. 左侧 Activity Bar 找到 **ClawCode** 图标(🦀),点开 Chat 视图
3. 在底部输入框里敲 "你好" → 按 Enter
4. 几秒后,顶部状态条会出现流式输出(text chunk 逐字显示)
5. 第一次消息走完整握手 + 首次 LLM 调用,可能稍慢;第二次起快很多(agent 进程常驻)

**快捷键**:

- `Ctrl+Alt+Enter` / `Cmd+Alt+Enter`:把当前编辑器选区作为消息发出(自动注入 context)

**Chat 视图右上角按钮**:

- 🔄 `ClawCode: Restart CLI`:手动重启子进程(修了配置 / 卡死时用)

---

## 7. 常见问题

### Q1:点击 Chat 视图后一直在转圈,什么都没出

**A**:99% 是 CLI 启动失败。打开 VSCode Output 面板,选 "ClawCode" channel 看 stderr:

```
[fatal] LLM.ApiKey 未配置。请编辑 ~/.clawcode/appsettings.json 或设置 $env:LLM_API_KEY
```

或 CLI 路径找不到:

```
spawn ENOENT clawcode
```

→ 在 `clawcode.executablePath` 填绝对路径。

### Q2:工具审批对话框不弹

**A**:打开 Settings → 搜 "ClawCode" → 检查 `clawcode.requestTimeoutMs` 是否设太大(超过 10 分钟审批容易超时)。同时确认 Tools 工具未配置成"全部 allow"。

### Q3:每次问同样问题,得到的回复不一样

**A**:默认 **不带** conversation history 持久化(除非显式 `/save` 后 `/resume`)。要让 Chat 视图记住上下文,需要先发一次 `/save <name>`,下次开新窗口时 `/resume <name>`。

### Q4:进程一直 restart loop,Chat 视图顶部红色横幅

**A**:CliCode 崩了超过 3 次都没恢复。常见原因:
- ApiKey 过期 / 余额不足
- LLM endpoint 不通
- 配置改了导致启动抛异常

→ 点右上 🔄 手动 Restart CLI;或重启 VSCode。

---

## 8. 开发者向(自定义 vsce package)

本地打包 .vsix:

```bash
cd vscode-extension
npm ci
npm run compile
npx --yes @vscode/vsce package --no-git-tag-version --no-update-package-json
# 产物: clawcode-0.1.0.vsix
```

发布到 Marketplace:

```bash
# 需要 VSCE_PAT 环境变量(VSCode Marketplace 个人 access token)
export VSCE_PAT=<your-token>
npx --yes @vscode/vsce publish --no-git-tag-version
```

CI 流程见 `.github/workflows/build-extension.yml`(tag `ext-v*` 触发)。

---

## 9. 协议参考

插件 ↔ CLI 之间用 NDJSON over stdio 通信,完整协议见 [`docs/ipc-protocol.md`](ipc-protocol.md)。13 个请求类型 + 9 类事件,协议版本号当前 `1`,不匹配会 fatal error。