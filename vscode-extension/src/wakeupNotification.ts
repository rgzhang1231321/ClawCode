/**
 * Phase 11:wakeup_event 通知的纯逻辑辅助函数(无 vscode 依赖)。
 *
 * 这个文件从 chatViewProvider.ts 拆出来,目的是让单测能在纯 Node 环境下覆盖
 * 截断逻辑 + 超时常量,避免 import 'vscode' 失败(Node 无 vscode 模块)。
 *
 * 不在本文件职责:
 *   - vscode.window.showInformationMessage 弹窗(在 chatViewProvider 里)
 *   - webview postMessage(在 chatViewProvider 里)
 */

/**
 * wakeup_event 通知默认 30s 超时 -- 超时后视为用户忽略(不 enqueue)。
 * 防通知被快速 fire 淹没,与"非侵入 + 用户主动决策"原则对齐。
 */
export const WAKEUP_NOTIFICATION_TIMEOUT_MS = 30_000;

/**
 * 截断 prompt 文本用于系统通知(>100 字截断 + … 省略号)。
 * 反模式:不要硬编码 prompt 模板(走 ev.prompt 原值),不在通知里显示完整 prompt。
 *
 * 边界处理:
 *   - 空字符串原样返回
 *   - 长度 <= maxLen 原样返回
 *   - 长度 > maxLen 截断到 maxLen + 追加 …
 *   - CJK 字符按 Unicode 码点数(非字节)截断(用 [..str].length)
 */
export function truncateForNotification(prompt: string, maxLen = 100): string {
    if (!prompt) return '';
    if (prompt.length <= maxLen) return prompt;
    return prompt.slice(0, maxLen) + '…';
}
