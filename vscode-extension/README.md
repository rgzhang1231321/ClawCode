# ClawCode VSCode 扩展

在 VSCode 中直接驱动 [ClawCode](https://github.com/clawcode/clawcode) AI agent CLI 完成 coding 任务。

## 功能

- **侧边栏聊天面板**:在活动栏点 ClawCode 图标打开聊天 webview,跟 CLI 流式交互
- **审批 UI**:工具调用(EditFile / WriteFile / Bash 等)走审批卡片,Approve / Always / Deny 三按钮
- **Diff 视图**:EditFile / WriteFile 支持 `View Diff` 按钮,直接打开 VSCode 原生 diff 视图,不写磁盘
- **编辑器上下文集成**:每次 send 自动注入 `activeFile` / `languageId` / `selection` / `diagnostics` / `referencedFiles`
- **`@file:path` 引用**:在用户消息里用 `@file:src/foo.ts` 引用文件路径,自动解析为绝对路径
- **`Ctrl+Alt+Enter` 发送选区**:把当前编辑器选区作为消息发给 CLI(macOS: `Cmd+Alt+Enter`)
- **CLI 崩溃自动恢复**:指数退避重启(1s -> 2s -> 4s,最多 3 次),用户可见状态栏
- **stderr 诊断日志**:CLI 的 stderr 输出到 `ClawCode Logs` OutputChannel,跟协议流隔离

## 前置条件

1. **安装 ClawCode CLI** -- 单文件自包含二进制,见 [build/publish.ps1](../build/publish.ps1) 或 [build/publish.sh](../build/publish.sh) 三平台发布脚本
2. **配置 API Key** -- 通过环境变量 `LLM_API_KEY`(或项目支持的其它变量名)透传给 CLI,不在 VSCode settings 暴露
3. **路径发现**:ClawCode 扩展按以下顺序查找 CLI 可执行文件:
   - VSCode 配置 `clawcode.executablePath`(最高优先级)
   - 环境变量 `CLAWCODE_PATH`
   - `PATH` 中查找 `clawcode` / `clawcode.exe`

## 配置项

| 配置项 | 默认值 | 说明 |
|---|---|---|
| `clawcode.executablePath` | `clawcode` | CLI 可执行文件路径。默认走 PATH 查找。 |
| `clawcode.requestTimeoutMs` | `60000` | 单次 IPC 请求超时(毫秒)。LLM 调用可能慢,不建议设太小。 |
| `clawcode.restartMaxAttempts` | `3` | CLI 崩溃后最大重启次数(指数退避 1s -> 2s -> 4s)。 |

## 开发

```bash
cd vscode-extension
npm install
npm run compile
npm test        # mocha 跑全部测试
```

打包 .vsix:

```bash
npx @vscode/vsce package
```

## IPC 协议

CLI 与扩展之间走 NDJSON over stdio,完整规范见 [docs/ipc-protocol.md](../docs/ipc-protocol.md)。

- **stdout**:CLI -> 扩展,严格只走 NDJSON(每行一个 JSON 对象)
- **stdin**:扩展 -> CLI,NDJSON 请求
- **stderr**:CLI 诊断日志(扩展只读不解析)

## 许可证

AGPL-3.0-only
