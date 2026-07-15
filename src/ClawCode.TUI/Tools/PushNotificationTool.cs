using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClawCode.TUI.Rendering;
using Spectre.Console;

namespace ClawCode.TUI.Tools
{
    /// <remarks>
    /// LLM 可调工具:任务跑久了(长构建/长下载)或需要用户回到终端时,弹一个系统桌面通知。
    ///   不是聊天输出 —— 用户可能切走了窗口,系统通知才能把注意力拉回来。
    /// 三平台各走原生命令:Windows=WinRT toast(纯 PowerShell,不依赖 BurntToast 模块),
    ///   Linux=notify-send,macOS=osascript。任一失败降级到终端高亮行,永不抛给 LLM。
    /// 安全:message 一律通过环境变量 CLAWCODE_NOTIFY_MSG 传给子进程,绝不拼进命令行/脚本串,
    ///   杜绝 LLM 输出里的引号 / $(...) / `command` 造成命令注入。
    /// </remarks>
    public sealed class PushNotificationTool
    {
        // Windows WinRT toast 脚本:从 $env:CLAWCODE_NOTIFY_MSG 取正文,标题固定 "ClawCode"
        //   ToastText02 = 一行加粗标题 + 一行正文;Win10/11 的 Windows PowerShell 5.1 可直接跑
        private const string WindowsToastScript =
            "[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null;" +
            "[Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType=WindowsRuntime] | Out-Null;" +
            "$t=[Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent([Windows.UI.Notifications.ToastTemplateType]::ToastText02);" +
            "$x=$t.GetElementsByTagName('text');" +
            "$x.Item(0).AppendChild($t.CreateTextNode('ClawCode'))|Out-Null;" +
            "$x.Item(1).AppendChild($t.CreateTextNode($env:CLAWCODE_NOTIFY_MSG))|Out-Null;" +
            "$n=[Windows.UI.Notifications.ToastNotification]::new($t);" +
            "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('ClawCode').Show($n);";

        [Description("Send a desktop notification to pull the user's attention back to the terminal. " +
            "Use for events worth interrupting the user for: a long task finished, or you are blocked and " +
            "need their input. Do NOT use for routine progress. Keep the message short (one line).")]
        public async Task<string> PushNotificationAsync(
            [Description("The notification body. Keep it under ~120 characters, one line.")]
            string message,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return "ERROR: message is empty. Provide a short notification body.";
            }

            try
            {
                var psi = BuildStartInfo();
                // message 走环境变量,不进命令行 —— 注入防线
                psi.EnvironmentVariables["CLAWCODE_NOTIFY_MSG"] = message;

                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    return FallbackToConsole(message, "process failed to start");
                }
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                // 非 0 退出(命令缺失 / WinRT 不可用)→ 降级,不当失败抛给 LLM
                if (proc.ExitCode != 0)
                {
                    return FallbackToConsole(message, $"notifier exited with code {proc.ExitCode}");
                }
                return "Notification sent.";
            }
            catch (OperationCanceledException)
            {
                return "ERROR: notification cancelled.";
            }
            catch (Exception ex)
            {
                // 命令不存在(Win32Exception)/ 平台不支持 → 一律降级到终端
                return FallbackToConsole(message, ex.Message);
            }
        }

        // 按平台造 ProcessStartInfo。message 不出现在这里,只在 EnvironmentVariables 里
        private static ProcessStartInfo BuildStartInfo()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // PsUtf8Prefix 让 PowerShell 5.1 子进程把 stdout/stderr 改成 UTF-8(默认 OEM/GBK -> 中文乱码)
                //   message 不进命令行,只走 $env:CLAWCODE_NOTIFY_MSG,前缀对脚本安全
                const string PsUtf8Prefix = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; ";
                return new ProcessStartInfo("powershell.exe")
                {
                    // -Command 后接固定脚本(不含用户数据),脚本内部读 $env:CLAWCODE_NOTIFY_MSG
                    ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", PsUtf8Prefix + WindowsToastScript },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    // 显式 UTF-8 解码 -- 跟 SystemProcessRunner 同款
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                };
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                // ArgumentList 逐项传参(不经 shell),标题正文都是独立 argv,不存在拼接注入
                var psi = new ProcessStartInfo("notify-send")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("ClawCode");
                psi.ArgumentList.Add(Environment.GetEnvironmentVariable("CLAWCODE_NOTIFY_MSG") ?? "");
                return psi;
            }
            // macOS:osascript 里用 `system attribute` 从环境变量取正文,不把正文拼进 AppleScript 串
            var mac = new ProcessStartInfo("osascript")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            mac.ArgumentList.Add("-e");
            mac.ArgumentList.Add("display notification (system attribute \"CLAWCODE_NOTIFY_MSG\") with title \"ClawCode\"");
            return mac;
        }

        // 系统通知不可用时的兜底:终端里打一条醒目的行,至少信息不丢
        //   返回值明确告诉 LLM "降级了但送达了",别让它重试或以为失败
        private static string FallbackToConsole(string message, string reason)
        {
            lock (ConsoleGate.Sync)
            {
                AnsiConsole.MarkupLine("[yellow]🔔 通知:[/] {0}", Markup.Escape(message));
            }
            return $"Notification shown in terminal (desktop notifier unavailable: {reason}).";
        }
    }
}
