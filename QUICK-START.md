# ClawCode 快速参考卡片

## 🚀 一句话快速开始

```cmd
REM 在项目目录运行
deploy-install.bat

REM 重启 CMD，然后在任意目录运行
clawcode
```

---

## 📋 常用命令速查

### 安装和卸载
```cmd
deploy-install.bat              # 一键安装
deploy-update.bat               # 更新版本
deploy-uninstall.bat            # 完全卸载
```

### 全局命令（安装后可用）
```cmd
clawcode                         # 启动程序
cc                               # 简写别名（PS）
cconfig                          # 打开配置目录
cversion                         # 查看版本
```

### 服务相关（可选）
```powershell
.\deploy-service-install.ps1    # 安装为后台服务
deploy-service-uninstall.bat    # 卸载服务
net start ClawCodeService       # 启动服务
net stop ClawCodeService        # 停止服务
```

### 便携版本
```powershell
.\deploy-portable.ps1            # 生成便携版本
```

### 环境检查
```powershell
.\scripts\check-environment.ps1  # 检查环境
```

---

## 📂 重要文件位置

| 用途 | 位置 |
|------|------|
| 主程序 | `%LOCALAPPDATA%\ClawCode\clawcode.exe` |
| 配置文件 | `%USERPROFILE%\.clawcode\appsettings.json` |
| 会话保存 | `%USERPROFILE%\.clawcode\sessions\` |
| 全局命令 | `%LOCALAPPDATA%\ClawCode\bin\clawcode.bat` |
| 服务日志 | `%LOCALAPPDATA%\ClawCode\service.log` |

---

## ⚡ 常见任务

### 任务 1: 从零开始使用
```
1. deploy-install.bat
2. 重启 CMD
3. clawcode
```

### 任务 2: 更新程序
```
deploy-update.bat
```

### 任务 3: 设置 API Key
```
notepad %USERPROFILE%\.clawcode\appsettings.json
# 找到 LLM.ApiKey，填入你的 API 密钥
```

### 任务 4: 在后台运行
```
.\deploy-service-install.ps1
net start ClawCodeService
# 查看日志
Get-Content %LOCALAPPDATA%\ClawCode\service.log
```

### 任务 5: 卸载程序
```
deploy-uninstall.bat
```

### 任务 6: 生成便携版本
```
.\deploy-portable.ps1
# 结果在 dist\ClawCode-portable
```

---

## 🔍 故障排查

### "clawcode 未找到"
```
→ 重启 CMD / PowerShell
→ 检查 %PATH% 是否包含 %LOCALAPPDATA%\ClawCode\bin
```

### 程序无法启动
```
→ 运行 .\scripts\check-environment.ps1 检查环境
→ 检查 %USERPROFILE%\.clawcode\appsettings.json
→ 确保 LLM.ApiKey 已配置
```

### 服务无响应
```
→ net stop ClawCodeService
→ net start ClawCodeService
→ Get-Content %LOCALAPPDATA%\ClawCode\service.log -Tail 50
```

---

## 🛠️ Makefile 命令（可选）

如果已安装 make：

```make
make help               # 显示帮助
make build             # 编译（调试）
make release           # 编译（发布）
make test              # 运行测试
make install           # 安装
make uninstall         # 卸载
make update            # 更新
make portable          # 生成便携版本
make service           # 安装服务
make service-uninstall # 卸载服务
make check             # 检查环境
make clean             # 清理编译文件
```

---

## 📝 配置文件示例

编辑 `%USERPROFILE%\.clawcode\appsettings.json`:

```json
{
  "LLM": {
    "Endpoint": "https://api.openai.com/v1",
    "ApiKey": "sk-...",
    "Model": "gpt-4",
    "FastModel": "gpt-4-turbo"
  },
  "Workspace": {
    "Root": "D:\\MyProjects",
    "StrictMode": false
  },
  "Web": {
    "TimeoutMs": 15000,
    "MaxContentLength": 5000000,
    "SearchProvider": "bing",
    "SearchApiKey": ""
  },
  "Tools": {
    "Allow": ["npm install", "dotnet build"],
    "Deny": ["rm -rf", "del /s"]
  }
}
```

---

## 🔐 权限说明

| 操作 | 权限 |
|------|------|
| 使用 clawcode | 普通用户 |
| 安装程序 | 普通用户 |
| 安装服务 | 管理员 |
| 修改 PATH | 普通用户 |

---

## 💡 提示

- **首次运行**: 会自动创建配置文件，需要设置 API Key
- **更新版本**: `deploy-update.bat` 会自动停止旧进程
- **卸载干净**: `deploy-uninstall.bat` 仅删除程序，配置保留
- **完全删除**: 手动删除 `%USERPROFILE%\.clawcode` 目录
- **便携版本**: 可复制到 U 盘，在任何地方使用

---

## 📚 更多文档

- 详细指南: `DEPLOY.md`
- 脚本索引: `DEPLOY-SCRIPTS.md`
- 项目文档: `README.md`

---

**快速命令汇总:**

```cmd
REM 安装
deploy-install.bat

REM 使用
clawcode

REM 更新
deploy-update.bat

REM 卸载
deploy-uninstall.bat
```

---

最后更新: 2026-07-02
