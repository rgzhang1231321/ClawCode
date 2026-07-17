# Changelog

## [Unreleased]

### Phase 4-7 -- 初版可用

- 脚手架:TypeScript + VSCode WebviewView + CSP nonce
- IPC 协议层:NDJSON 编解码 + 请求-响应 id 匹配 + 超时 + cancel
- CLI 进程管理:spawn + readline + 7 态状态机 + 指数退避重启 + shutdown
- 聊天 UI:流式渲染 text / reasoning / usage / tool_call / tool_result / turn_complete / input_request
- 审批 UI:Approve / Always / Deny 三按钮 + 防重复点击 + 乐观更新
- Diff 视图:EditFile / WriteFile 支持 `View Diff` 按钮,通过 `clawcode-diff:` scheme + TextDocumentContentProvider 实现,不写磁盘
- 编辑器上下文:自动注入 activeFile / languageId / selection / diagnostics / referencedFiles
- `@file:path` 引用语法:3 种引号形式 + 去重保序
- `clawcode.sendSelection` 命令 + `Ctrl+Alt+Enter` keybinding(macOS: `Cmd+Alt+Enter`)
- 路径发现:workspace config > `CLAWCODE_PATH` env > `PATH` 查找
- 三平台 dotnet publish 脚本(win-x64 / linux-x64 / osx-x64 / osx-arm64)
- GitHub Actions CI:CLI 三平台构建 + 扩展 vsce 打包
