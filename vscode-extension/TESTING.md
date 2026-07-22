# ClawCode VSCode 插件本地测试指南

## 前置条件

| 项 | 状态 | 路径 |
|---|---|---|
| clawcode.exe | ✅ 已构建 | `d:\code\ClawCode\build\bin\clawcode.exe` (160 MB) |
| appsettings.json | ✅ 已配置 | `~/.clawcode/appsettings.json` (含 LLM.ApiKey + 1 MCP) |
| VSCode 插件源码 | ✅ 已编译 | `d:\code\ClawCode\vscode-extension\out\` |
| vsix 包 | ✅ 已打包 | `d:\code\ClawCode\vscode-extension\clawcode-0.1.0.vsix` (88 KB) |

## 本地测试方式

### 方式 A:F5 启动 Extension Dev Host(推荐)

1. 在 VSCode 打开 `d:\code\ClawCode\vscode-extension\` 作为工作区
2. 按 `F5` 选择 "Run ClawCode Extension" 配置
3. 弹出的新 VSCode 窗口就是 Extension Dev Host
4. 左侧 ActivityBar 会出现 ClawCode 图标(爪子图标)
5. 点击图标 → 看到 Chat 视图
6. 状态条应从 "未启动" → "启动中..." → "已就绪"
7. 输入消息,按 Enter 发送

### 方式 B:侧栏太窄时用编辑器 tab

如果侧栏宽度不够聊天:
- 命令面板(`Ctrl+Shift+P`) → `ClawCode: Open Chat in Editor Tab`
- 或侧栏 Chat 视图标题栏的 `$(link-external)` 图标
- 编辑器区会打开一个独立 tab,跟侧栏状态同步

### 方式 D:开多个独立 tab(多 session,独立进程)

- 编辑器顶部右侧 `+` 按钮 → 每次点击开一个独立 tab,每个 tab 跑独立 clawcode 进程
- 或命令面板 `ClawCode: New Chat Tab`
- 关 tab 时:先发 shutdown 等 2s 优雅退出,超时则 SIGKILL
- 状态栏显示当前活跃 tab 数:`ClawCode: <model> (N tabs)`

### 方式 C:安装 vsix 离线测试

```powershell
code --install-extension d:\code\ClawCode\vscode-extension\clawcode-0.1.0.vsix
```

重开 VSCode 后即可使用。

## 验证清单

启动后,以下三处任一显示 "已就绪 / model 名" 即代表 IPC 通路正常:

1. **状态栏(右下角)**:`ClawCode: MiniMax-M3` (model 名)
2. **Chat 视图状态条**:"已就绪"
3. **Output 面板**:`ClawCode Logs` 频道有 `[hello_ack] model=... hasApiKey=true`

## E2E 场景(多 tab + 历史)

### 场景 1:新建独立 tab(独立进程)

1. 点编辑器顶部右侧 `+` 按钮(或命令面板 `ClawCode: New Chat Tab`)
2. 新 tab 打开,标题 "ClawCode"
3. 2s 内从 "未连接" 变 "已就绪"(独立握手)
4. OutputChannel 看到 `[chatPanel:panel-xxxxxx] created` 日志
5. 状态栏文本出现 `(1 tab)`

### 场景 2:多 tab 并行,互不干扰

1. 开 3 个独立 tab(连点 3 次 `+`)
2. 状态栏显示 `(3 tabs)`
3. 在每个 tab 里发不同消息,各自走各自的 session,响应不串
4. 关掉中间那个 tab → 状态栏变 `(2 tabs)`,另 2 个不受影响

### 场景 3:关 tab 优雅 shutdown

1. 打开一个 tab,发个长任务(等 LLM 跑 5-10s)
2. 在 LLM 跑的过程中关 tab
3. OutputChannel 看到 `[chatPanel:panel-xxx] disposing` → `[chatPanel:panel-xxx] shutdown timed out, killing`(如果 2s 内 CLI 没退)
4. 进程被 kill,资源释放

### 场景 4:历史会话选择

1. 跟 CLI 聊过几次(产生 session 文件:`~/.clawcode/sessions/*.json`)
2. 在 sidebar / 任意 tab 里点 chat.html 顶部的 `📋 历史` 按钮
3. 弹 VSCode QuickPick,列出已保存会话(按时间倒序),每项显示 `name · model · size · 相对时间`
4. 顶部第一项是 `$(add) 新会话`(开始新对话)
5. 选一个历史 → webview 清空 messages,显示 "已加载会话: <name>"
6. 继续聊,对话上下文续上历史

### 场景 5:sidebar 和独立 tab 共存

- sidebar Chat 视图继续工作(老路径,绑一个 "primary" 进程)
- 独立 tab 各跑各的进程
- 两者互不干扰,关闭其中一个不影响另一个

## 故障排查

### 1. 状态卡在 "未启动" / "未连接"

**原因**:chat.js 没跑起来,或 CSP 拦截了样式/脚本。

**已修复(本次会话)**:
- `chat.js` 之前含 TypeScript 语法(`declare function` / `as HTMLxxx`),浏览器解析失败 → 已改成纯 JS
- CSP `style-src 'nonce-XXX'` 拦截了 `<link>` 加载的 chat.css → 改成 `style-src {{cspSource}} 'unsafe-inline'`

**验证**:F5 后状态条文本应从 "未连接"(HTML 初始)→ "未启动"(JS 加载后)→ "已就绪"(握手后)。如果停在 "未连接" 说明 JS 还是没跑,打开 DevTools 看 Console 报错。

### 2. CLI 异常,请重启

**原因**:clawcode.exe 路径找不到,或 3 次重启均失败。

**排查**:
- 设置 → 搜 `clawcode.executablePath` → 确认指向 `d:\code\ClawCode\build\bin\clawcode.exe`
- Output → `ClawCode Logs` 看具体错误
- 手动验证 CLI:`d:\code\ClawCode\build\bin\clawcode.exe --help` 应出 banner

### 3. MCP 启动慢导致首次 send 卡顿

`~/.clawcode/appsettings.json` 配了 1 个 MCP server(aliyun-oss),Node.js 启动 + MCP 握手可能 5-30s。
状态条会在 "启动中..." 停一段时间,然后变 "已就绪"。MCP 启动失败的会被跳过,不阻塞主流程。

### 4. Send 返回 SSL/网络错误

`Retry failed after 4 tries. (The SSL connection could not be established...)`

LLM endpoint 不可达。检查:
- `~/.clawcode/appsettings.json` 的 `LLM.Endpoint`(当前 `https://apiyun.net/v1`)
- 网络/代理是否能访问该 endpoint
- ApiKey 是否有效

### 5. 选区发送(`Ctrl+Alt+Enter`)不工作

- 必须先在编辑器选中代码(有 selection)
- 选区不能是空白
- 命令:`ClawCode: Send Selection to Chat`

## 单元测试

```powershell
cd d:\code\ClawCode\vscode-extension
npm test         # 243 个测试,验证协议层 / 审批流 / 编辑器上下文 / diff 预览 / 多 tab 管理 / session 历史
```

```powershell
cd d:\code\ClawCode
dotnet test tests/ClawCode.Tests/ClawCode.Tests.csproj --filter "FullyQualifiedName~Ipc"   # 50 个 IPC 测试
```

## E2E 测试(可选,需要真实 ApiKey)

```powershell
$env:CLAWCODE_E2E_PATH = "d:\code\ClawCode\build\bin\clawcode.exe"
$env:LLM_API_KEY = "<从 ~/.clawcode/appsettings.json 复制>"
dotnet test tests/ClawCode.Tests/ClawCode.Tests.csproj --filter "FullyQualifiedName~E2E_完整流程"
```

会真起 CLI 跑一遍 hello → send → turn_complete → shutdown。当前 LLM endpoint SSL 不通会失败,但能验证 IPC 协议层正常。

## 打包发布

```powershell
cd d:\code\ClawCode\vscode-extension
npm run package    # 生成 clawcode-0.1.0.vsix
```

```powershell
cd d:\code\ClawCode
.\build\publish.ps1                                # 重构建 win-x64 -> build/bin/clawcode.exe
.\build\publish.ps1 -Rids win-x64,linux-x64,osx-arm64 -RidSubdir   # 多平台矩阵
```
