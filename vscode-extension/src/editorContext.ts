/**
 * Phase 6:编辑器上下文提取 -- vscode API 包装层。
 *
 * 职责(对齐验收标准 §1/§5/§6):
 *   1. extractEditorContext -- 从 active TextEditor 拼出 SendContext(activeFile / languageId / selection)
 *   2. collectDiagnostics -- 从 vscode.languages.getDiagnostics 拉当前文件诊断,裁剪委托给 core
 *   3. extractSelection -- 从 vscode.Selection 提取选区
 *   4. formatContextStatus -- 给 webview 状态条用的简短文本
 *
 * 反模式(避免):
 *   - 不要把整个文件内容塞进 context(只塞 path + selection,文件读取交给 CLI 工具)
 *   - 不要每次 selection 变化都发请求(只在用户主动 send 时才调用 extractEditorContext)
 *   - 不要让 diagnostics 阻塞 send(用 try/catch 兜底空数组)
 *
 * 不在本文件职责:
 *   - send 请求构造 / IPC 发送(交给 chatViewProvider / extension)
 *   - 状态条 DOM 渲染(交给 media/chat.js)
 *   - 纯逻辑裁剪 / 排序 / 解析(交给 editorContextCore.ts,可单测)
 *
 * 测试约束:
 *   - 单测只测 editorContextCore 的纯逻辑函数(无需 vscode API)
 *   - vscode 包装函数(extractEditorContext / collectDiagnostics)由集成测试覆盖
 */

import * as vscode from 'vscode';
import { DiagnosticItem, SendContext, SelectionContext } from './protocol';
import {
    buildSelectionFromRange,
    collectDiagnosticItems,
    formatContextStatusFromRange,
    MAX_DIAGNOSTICS,
    parseFileReferences,
    severityRank,
    validateSelectionForSend,
} from './editorContextCore';

// Re-export 所有纯逻辑函数,让 chatViewProvider / extension / 测试统一从本文件 import
export {
    buildSelectionFromRange,
    collectDiagnosticItems,
    formatContextStatusFromRange,
    MAX_DIAGNOSTICS,
    parseFileReferences,
    severityRank,
    validateSelectionForSend,
};
export type { DiagnosticItem, SelectionContext };

/**
 * 把 vscode.DiagnosticSeverity 映射到协议字符串。
 *
 * vscode.DiagnosticSeverity enum 的 number 值:
 *   0 = Error, 1 = Warning, 2 = Information, 3 = Hint
 */
function severityToString(severity: vscode.DiagnosticSeverity): DiagnosticItem['severity'] {
    switch (severity) {
        case vscode.DiagnosticSeverity.Error: return 'error';
        case vscode.DiagnosticSeverity.Warning: return 'warning';
        case vscode.DiagnosticSeverity.Information: return 'info';
        case vscode.DiagnosticSeverity.Hint: return 'hint';
        default: return 'info';
    }
}

/**
 * 收集指定文件的诊断(最多 MAX_DIAGNOSTICS 条,errors 优先)。
 *
 * 这是 vscode 包装函数:内部调 vscode.languages.getDiagnostics,转字符串 severity,
 * 然后委托给纯逻辑 collectDiagnosticItems。
 *
 * 失败兜底:任何异常返回空数组(对齐反模式 "不要让 diagnostics 阻塞 send")。
 *
 * @param uri 文件 Uri(传 undefined 则返回空数组)
 * @returns 裁剪后的 DiagnosticItem 数组(可能为空)
 */
export function collectDiagnostics(uri: vscode.Uri | undefined): DiagnosticItem[] {
    if (!uri) return [];
    try {
        const all = vscode.languages.getDiagnostics(uri);
        if (!all || all.length === 0) return [];
        // 转 string severity + 1-indexed 行号,再走纯逻辑裁剪
        const mapped = all.map((d) => ({
            severity: severityToString(d.severity),
            message: d.message ?? '',
            ...(d.source ? { source: d.source } : {}),
            ...(d.range?.start ? {
                startLine: d.range.start.line + 1,
                startColumn: d.range.start.character + 1,
            } : {}),
            ...(d.code !== undefined && d.code !== null ? {
                code: typeof d.code === 'string' ? d.code : String(d.code),
            } : {}),
        }));
        return collectDiagnosticItems(mapped);
    } catch {
        // 兜底:返回空数组,不让 send 失败
        return [];
    }
}

/**
 * 从 active TextEditor 提取选区上下文(SelectionContext)。
 *
 * 行号统一 1-indexed(VSCode Selection 用 0-indexed,这里 +1)。
 * 空选区(isEmpty=true)时 text='' 且 startLine==endLine(光标位置)。
 *
 * 反模式:不读整个文件内容,只拿 selection 范围内的文本。
 *
 * @returns SelectionContext 或 undefined(editor 缺失时)
 */
export function extractSelection(editor: vscode.TextEditor): SelectionContext | undefined {
    const sel = editor.selection;
    let text = '';
    try {
        text = editor.document.getText(sel);
    } catch {
        // 兜底:getText 失败时置空
        text = '';
    }
    return buildSelectionFromRange(sel.start.line, sel.end.line, text);
}

/**
 * 从 active TextEditor 拼出完整的 SendContext。
 *
 * 注入顺序(对齐验收标准 §1/§5/§6):
 *   1. activeFile / languageId / selection -- 始终注入(editor 存在时)
 *   2. diagnostics -- 始终注入(editor 存在时,可能为空数组)
 *   3. referencedFiles -- 仅当 message 含 @file: 引用时注入
 *
 * @param editor 当前 active TextEditor(可能为 undefined -- 此时返回 undefined)
 * @param message 用户原始消息(用于 @file 解析)
 * @returns SendContext 或 undefined(editor 不存在时)
 */
export function extractEditorContext(
    editor: vscode.TextEditor | undefined,
    message: string,
): SendContext | undefined {
    if (!editor) return undefined;
    const doc = editor.document;
    const activeFile = doc.uri.fsPath;
    const languageId = doc.languageId;
    const selection = extractSelection(editor);
    const diagnostics = collectDiagnostics(doc.uri);
    const workspaceRoot = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
    const referencedFiles = parseFileReferences(message, workspaceRoot, activeFile);
    // 用条件展开避免输出 undefined 字段
    const ctx: SendContext = {
        activeFile,
        languageId,
        ...(selection ? { selection } : {}),
        ...(diagnostics.length > 0 ? { diagnostics } : {}),
        ...(referencedFiles.length > 0 ? { referencedFiles } : {}),
    };
    return ctx;
}

/**
 * 给 webview 状态条用的简短上下文文本(vscode 包装函数)。
 *
 * 委托给纯逻辑 formatContextStatusFromRange。
 */
export function formatContextStatus(editor: vscode.TextEditor | undefined): string {
    if (!editor) return formatContextStatusFromRange(undefined, 0, 0, true);
    const sel = editor.selection;
    const startLine = Math.min(sel.start.line, sel.end.line) + 1;
    const endLine = Math.max(sel.start.line, sel.end.line) + 1;
    return formatContextStatusFromRange(
        editor.document.uri.fsPath,
        startLine,
        endLine,
        sel.isEmpty,
    );
}
