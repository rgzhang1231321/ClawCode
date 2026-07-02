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
