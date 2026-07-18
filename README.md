# ClawCode

## 🔧 编译

在项目根目录执行：

```cmd
build-release.bat
```

编译完成后，会在 `build\` 下生成分发文件夹（名称会在控制台输出）。

---

## 👤 安装

1. **进入编译生成的分发文件夹**
2. **执行安装脚本**：

   ```cmd
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```

3. **重启 CMD**（关闭当前窗口，打开新窗口）
4. **使用**：

   ```cmd
   clawcode
   ```

---

## 🗑️ 卸载

1. **进入之前安装时使用的文件夹**（包含 `uninstall.ps1`）
2. **执行卸载脚本**：

   ```cmd
   powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
   ```

3. **重启 CMD**，`clawcode` 命令将不再可用。

---

## 📄 分发包内容

| 文件            | 说明     |
| --------------- | -------- |
| `clawcode.exe`  | 主程序   |
| `install.ps1`   | 安装脚本 |
| `uninstall.ps1` | 卸载脚本 |

---

## 🧪 开发者：编译 + 测试 + 打包

提交前跑一遍 `verify-all.ps1`(Windows)或 `verify-all.sh`(Linux/macOS),一次跑完:

| 步骤 | 命令 | 说明 |
|------|------|------|
| 1 | `dotnet restore + build` | .NET 全套编译 |
| 2 | `dotnet test` | 单元测试 + 集成测试(E2E 默认 skip) |
| 3 | `npm ci + npm run compile + npm test` | vscode-extension TS 编译 + 单测 |
| 4 | `dotnet publish` | 跨平台单文件发布 |
| 5 | `vsce package` | 生成 `.vsix` |

```powershell
# Windows:跑全链路(默认 win-x64 publish)
.\build\verify-all.ps1

# 只跑 build + test,跳过 publish / vsce(快速本地验证)
.\build\verify-all.ps1 -SkipPublish
```

```bash
# Linux/macOS
./build/verify-all.sh
./build/verify-all.sh --skip-publish
./build/verify-all.sh --rid osx-arm64
```

任意一步失败立即 abort(exit code 非 0)。脚本跟 `.github/workflows/build-cli.yml` 同步,避免 CI / 本地漂移。

---

## 🧪 开发者：E2E 集成测试(可选)

Phase 8 加了 `tests/ClawCode.Tests/Host/Ipc/IpcLoopEndToEndTests.cs`,会在 .NET test 里 spawn 真实发布的 `clawcode.exe` 走完整链路(hello + send + turn_complete + shutdown)。

**默认 skip**:没设 `CLAWCODE_E2E_PATH` 时,测试自动 skip,不会让 CI 误失败。

**启用步骤**:

```powershell
# 1) 先发布(任何 RID,本机 OS 对应的就行)
.\build\publish.ps1 -Rids win-x64

# 2) 设环境变量启用 E2E 测试
$env:CLAWCODE_E2E_PATH = "d:\code\ClawCode\build\publish\win-x64\clawcode.exe"
$env:LLM_API_KEY       = "sk-你的真实 key"

# 3) 跑 .NET test,过滤 E2E 测试
dotnet test tests\ClawCode.Tests\ClawCode.Tests.csproj `
    --filter "FullyQualifiedName~IpcLoopEndToEndTests" `
    --logger "console;verbosity=detailed"
```

或者用 `verify-all.ps1 -RunE2E` 一键搞定(它会自动设 `CLAWCODE_E2E_PATH`):

```powershell
$env:LLM_API_KEY = "sk-..."
.\build\verify-all.ps1 -RunE2E
```

E2E 测试用临时 `USERPROFILE` 目录隔离 ~/.clawcode,不会污染真实配置;LLM API key 也 *不会* 写到磁盘。

---

## 🧪 开发者：手动跑 IPC 链路

不用启 VSCode,直接用脚本 spawn clawcode 跑一遍完整 IPC 链路:

```powershell
# Windows
.\e2e\scripts\run-cli-ipc.ps1

# 或 Linux/macOS
./e2e/scripts/run-cli-ipc.sh
```

期望输出:`[PASS] 完整 IPC 链路通过`。stdout 里有 `hello_ack` / `chunk` / `turn_complete` / `result` 三种事件。

这个脚本默认 `LLM_API_KEY=dummy-key`,真实跑通需要:

```powershell
$env:LLM_API_KEY = "sk-你的真实 key"
```

或者在 `~/.clawcode/appsettings.json` 配 `LLM.ApiKey`。

---

## 🔌 VSCode 插件

完整使用文档见 [`docs/vscode-extension.md`](docs/vscode-extension.md),包括安装 / 配置 / 跑通 hello world / 故障排查。

协议参考见 [`docs/ipc-protocol.md`](docs/ipc-protocol.md)。
