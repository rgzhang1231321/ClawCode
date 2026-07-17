/**
 * Phase 6:编辑器上下文提取的纯逻辑核心(不依赖 vscode API)。
 *
 * 设计意图:把这些函数拆出来,是为了让单测能在纯 Node 环境跑(vscode 模块在 Node 不可用)。
 * vscode 包装层(editorContext.ts)只做 enum 映射 + 调 vscode.languages.getDiagnostics 等 API,
 * 核心裁剪/解析/排序/归一化逻辑都在这里。
 *
 * 反模式(避免):
 *   - 不要把整个文件内容塞进 context(只塞 path + selection,文件读取交给 CLI 工具)
 *   - 不要主动读 .env / .secret 文件(@file 引用只解析路径,不读文件内容)
 *   - 不要让 diagnostics 阻塞 send(纯逻辑层不抛异常,失败兜底空数组)
 */

import * as path from 'node:path';
import { DiagnosticItem, SelectionContext } from './protocol';

/** diagnostics 收集上限(对齐验收标准 §5:不超过 10 条)。 */
export const MAX_DIAGNOSTICS = 10;

/**
 * @file:path 引用解析正则。
 *
 * 支持 3 种形式:
 *   - @file:"path with spaces.ts"  (双引号包裹,允许空格)
 *   - @file:'path with spaces.ts'  (单引号包裹,允许空格)
 *   - @file:src/foo.ts            (无引号,直到下一个空白字符)
 *
 * 不支持:
 *   - @file:~/foo.ts (不展开 ~ -- 路径明确性优先,留给 CLI 端 shell 解释)
 *   - @file 路径中包含 unicode 空白(用引号包裹即可)
 *
 * 注意:正则用 /g 全局匹配,exec 循环取所有 match。
 */
const FILE_REF_REGEX = /@file:(?:"([^"]+)"|'([^']+)'|(\S+))/g;

/**
 * 解析消息里的 @file:path 引用,返回绝对路径列表。
 *
 * 路径解析规则(优先级从高到低):
 *   1. 绝对路径(Win: C:\\... 或 \\\\server\\share;Unix: /...)-- 直接使用
 *   2. 相对 workspaceRoot(若提供)
 *   3. workspaceRoot 不存在时,相对 activeFilePath(若提供)
 *
 * 去重:同一绝对路径多次出现只保留第一次(用 Set 去重保序)。
 *
 * 纯逻辑函数 -- 不依赖 vscode API,可单测。
 *
 * @param message 用户原始消息
 * @param workspaceRoot workspace 根目录绝对路径(可选)
 * @param activeFilePath 当前活动文件绝对路径(用于相对路径兜底),可选
 * @returns 绝对路径数组(可能为空)
 */
export function parseFileReferences(
    message: string,
    workspaceRoot?: string,
    activeFilePath?: string,
): string[] {
    if (!message || typeof message !== 'string') return [];
    const result: string[] = [];
    const seen = new Set<string>();
    // 重置 regex lastIndex(FILE_REF_REGEX 带 /g 是有状态的全局正则)
    FILE_REF_REGEX.lastIndex = 0;
    let match: RegExpExecArray | null;
    while ((match = FILE_REF_REGEX.exec(message)) !== null) {
        // 三种捕获组互斥(双引号 / 单引号 / 无引号)
        const raw = match[1] ?? match[2] ?? match[3];
        if (!raw) continue;
        const resolved = resolveReferencePath(raw, workspaceRoot, activeFilePath);
        if (resolved && !seen.has(resolved)) {
            seen.add(resolved);
            result.push(resolved);
        }
    }
    return result;
}

/**
 * 把 @file 引用的原始路径解析为绝对路径。
 *
 * 非反模式:不读文件内容,只做路径规范化(path.resolve / path.normalize)。
 * 即使文件不存在也返回路径(让 CLI 决定怎么处理 -- 可能是用户即将创建的文件)。
 *
 * 跨平台:
 *   - Windows 上 path.isAbsolute 同时识别 C:\ 和 \\server\share
 *   - Unix 上 path.isAbsolute 识别 /
 *   - 不要假设分隔符 -- path.resolve 会自己处理
 */
function resolveReferencePath(
    raw: string,
    workspaceRoot: string | undefined,
    activeFilePath: string | undefined,
): string | undefined {
    if (!raw) return undefined;
    // 绝对路径 -- 直接 normalize
    if (path.isAbsolute(raw)) {
        return path.resolve(raw);
    }
    // 相对 workspaceRoot
    if (workspaceRoot) {
        return path.resolve(workspaceRoot, raw);
    }
    // 兜底:相对 active file 的目录
    if (activeFilePath) {
        return path.resolve(path.dirname(activeFilePath), raw);
    }
    // 退化:直接 normalize(可能仍是相对路径)
    return path.resolve(raw);
}

/**
 * 诊断 severity 排序值(error 最小,最先出)。
 * 接收字符串 severity(对齐协议 DiagnosticItem.severity)或 vscode.DiagnosticSeverity number。
 *
 * vscode.DiagnosticSeverity enum 的 number 值:
 *   0 = Error, 1 = Warning, 2 = Information, 3 = Hint
 */
export function severityRank(severity: string | number): number {
    if (typeof severity === 'number') {
        return severity;
    }
    switch (severity) {
        case 'error': return 0;
        case 'warning': return 1;
        case 'info': return 2;
        case 'hint': return 3;
        default: return 4;
    }
}

/**
 * 把原始诊断列表裁剪 + 排序为协议 DiagnosticItem 数组。
 *
 * 排序规则:
 *   1. errors 优先(severity=error)
 *   2. warnings 次之
 *   3. info/hint 最后
 *   4. 同 severity 内按行号升序
 *
 * 限制:最多 MAX_DIAGNOSTICS 条。
 *
 * 纯逻辑函数 -- 不依赖 vscode API,可单测。
 *
 * @param items 原始诊断项(severity 已转字符串,line 1-indexed)
 * @returns 裁剪后的 DiagnosticItem 数组(可能为空)
 */
export function collectDiagnosticItems(items: ReadonlyArray<{
    severity: string;
    message: string;
    source?: string;
    startLine?: number;
    startColumn?: number;
    code?: string;
}>): DiagnosticItem[] {
    if (!items || items.length === 0) return [];
    const sorted = [...items].sort((a, b) => {
        const sa = severityRank(a.severity);
        const sb = severityRank(b.severity);
        if (sa !== sb) return sa - sb;
        // 同 severity 内按行号升序(行号已 1-indexed)
        const la = a.startLine ?? 0;
        const lb = b.startLine ?? 0;
        return la - lb;
    });
    return sorted.slice(0, MAX_DIAGNOSTICS).map((d) => {
        // 用条件展开避免输出 undefined 字段
        const item: DiagnosticItem = {
            severity: d.severity as DiagnosticItem['severity'],
            message: d.message ?? '',
            ...(d.source ? { source: d.source } : {}),
            ...(d.startLine !== undefined ? { startLine: d.startLine } : {}),
            ...(d.startColumn !== undefined ? { startColumn: d.startColumn } : {}),
            ...(d.code !== undefined ? { code: d.code } : {}),
        };
        return item;
    });
}

/**
 * 从原始选区字段构造 SelectionContext(纯逻辑函数,可单测)。
 *
 * 入参用 0-indexed 行号(对齐 VSCode Selection.start.line/end.line),
 * 出参 startLine/endLine 是 1-indexed(对齐协议)。
 *
 * 处理 isReversed 情况(从下往上选):用 Math.min/max 归一化。
 *
 * @param startLine0 0-indexed 起始行
 * @param endLine0 0-indexed 结束行
 * @param text 选区文本(已由 editor.document.getText 提取)
 */
export function buildSelectionFromRange(
    startLine0: number,
    endLine0: number,
    text: string,
): SelectionContext {
    const startLine = Math.min(startLine0, endLine0);
    const endLine = Math.max(startLine0, endLine0);
    return {
        text,
        startLine: startLine + 1,   // 转 1-indexed
        endLine: endLine + 1,
    };
}

/**
 * 纯逻辑版的状态条文本格式化(不依赖 vscode API,可单测)。
 *
 * 格式:
 *   - 无 file:           '(无活动文件)'
 *   - 有 file 无选区:    '<basename>:L<startLine>'
 *   - 有 file 有选区:    '<basename>:L<startLine>-L<endLine>'
 *
 * @param filePath 文件绝对路径(若为空字符串 -> '(无活动文件)')
 * @param startLine 1-indexed 起始行
 * @param endLine 1-indexed 结束行
 * @param isEmpty 是否为空选区(光标位置)
 */
export function formatContextStatusFromRange(
    filePath: string | undefined,
    startLine: number,
    endLine: number,
    isEmpty: boolean,
): string {
    if (!filePath) return '(无活动文件)';
    const basename = path.basename(filePath);
    if (isEmpty || startLine === endLine) {
        return `${basename}:L${startLine}`;
    }
    return `${basename}:L${startLine}-L${endLine}`;
}

/**
 * 验证选区是否可发送(纯逻辑函数,可单测)。
 *
 * 用于 sendSelection 命令(clawcode.sendSelection)的前置检查:
 *   - selection.isEmpty=true -> { ok:false, reason:'no_selection' }
 *   - selection 文本为空白   -> { ok:false, reason:'empty_text' }
 *   - 否则                    -> { ok:true }
 *
 * @param text 选区文本(editor.document.getText(selection) 的结果)
 * @param isEmpty selection.isEmpty 字段值
 * @returns ok=true 可发送 / ok=false + reason 不可发送(由 host 弹 warning)
 */
export function validateSelectionForSend(
    text: string | undefined,
    isEmpty: boolean,
): { ok: true } | { ok: false; reason: 'no_selection' | 'empty_text' } {
    if (isEmpty) {
        return { ok: false, reason: 'no_selection' };
    }
    if (!text || !text.trim()) {
        return { ok: false, reason: 'empty_text' };
    }
    return { ok: true };
}

/** Re-export 类型,方便上层统一 import。 */
export type { DiagnosticItem, SelectionContext };
