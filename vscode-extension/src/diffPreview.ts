/**
 * Phase 5:diff 视图预览 -- 为 EditFile/WriteFile 工具准备左右内容。
 *
 * 职责:
 *   1. 从 chunk tool_call 的 argsJson 提取要操作的文件路径
 *   2. 读原文件内容(左边 = before)
 *   3. 从 chunk 参数提取要写入的内容(右边 = after)
 *   4. 构造 DiffPreviewContent 给 host 调 vscode.diff 用
 *
 * 反模式(避免):
 *   - 不要把 diff 左右内容写文件(用 Untitled 文档或 in-memory Uri,详见 host 端实现)
 *   - 不要对原文件不存在的情况抛异常(EditFile 创建新文件时左边为空串)
 *   - 不要在 webview 里读文件(host 端有 fs 访问权,webview 没有)
 *
 * 不在本文件职责:
 *   - 实际调 vscode.diff 命令(host 端在 chatViewProvider 里调)
 *   - UI 渲染(交给 media/chat.js)
 */

import { tryParseArgsJson } from './approvalTypes';

// ============================================================
// 数据结构
// ============================================================

/**
 * diff 预览内容 -- 左右两侧的文本 + 标题 + 文件路径。
 *
 * host 拿到后构造 Untitled Uri 给 vscode.diff 命令:
 *   vscode.commands.executeCommand('vscode.diff', leftUri, rightUri, title)
 */
export interface DiffPreviewContent {
    /** 左边内容(before),原文件内容。文件不存在时为空串。 */
    leftContent: string;
    /** 右边内容(after),要写入的新内容。 */
    rightContent: string;
    /** 左边标题(展示在 diff 视图 tab 上) */
    leftTitle: string;
    /** 右边标题(展示在 diff 视图 tab 上) */
    rightTitle: string;
    /** 目标文件路径(用于 Uri 构造 + 标题) */
    filePath: string;
    /** 操作类型:edit / write / unknown */
    operation: 'edit' | 'write' | 'unknown';
}

// ============================================================
// 文件路径提取 -- 按工具名走不同分支
// ============================================================

/** 已知的 EditFile 系工具名。 */
const EDIT_FILE_TOOLS = new Set<string>([
    'EditFileTool',
    'EditFile',
]);

/** 已知的 WriteFile 系工具名。 */
const WRITE_FILE_TOOLS = new Set<string>([
    'WriteFileTool',
    'WriteFile',
]);

/**
 * 从工具调用提取文件路径。
 * - EditFileTool / WriteFileTool:读 argsJson.path
 * - 其他工具:无文件路径,返回 null
 *
 * 返回 null 的情况:
 *   - 工具名不是 EditFile/WriteFile
 *   - argsJson 不是合法 JSON
 *   - path 字段缺失或不是字符串
 */
export function extractFilePath(toolName: string, argsJson: string): string | null {
    if (!EDIT_FILE_TOOLS.has(toolName) && !WRITE_FILE_TOOLS.has(toolName)) {
        return null;
    }
    const args = tryParseArgsJson(argsJson);
    if (!args) return null;
    const path = args.path;
    if (typeof path !== 'string' || path.length === 0) return null;
    return path;
}

/** 判断工具调用是否支持 diff 预览(对齐 approvalTypes.isDiffCapable,但这里只看工具名 + path)。 */
export function supportsDiffPreview(toolName: string, argsJson: string): boolean {
    return extractFilePath(toolName, argsJson) !== null;
}

// ============================================================
// diff 内容构造
// ============================================================

/**
 * 读文件内容的抽象接口 -- 让 chatViewProvider 注入实际实现(vscode.workspace.fs.readFile)。
 *
 * 用 Uint8Array 而非 string 是为了对齐 vscode.workspace.fs.readFile 的返回类型,
 * 调用方负责 UTF-8 decode。
 */
export type ReadFileFn = (filePath: string) => Promise<Uint8Array>;

/** 把 Uint8Array 解码成 UTF-8 字符串(用 Node.js TextDecoder)。 */
export function decodeUtf8(bytes: Uint8Array): string {
    // Node 18+ 全局有 TextDecoder
    const td = new TextDecoder('utf-8', { fatal: false });
    return td.decode(bytes);
}

/**
 * 构造 EditFile 的 diff 右侧内容。
 *
 * EditFile 的 argsJson 里有 oldString + newString,表示用 newString 替换 oldString。
 * 所以右侧内容 = 原文件内容 + 把 oldString 替换成 newString。
 *
 * 若 oldString 在原文件里不存在(可能是 CLI 端约定不同),退化为:右侧直接用 newString。
 */
function applyEditReplace(original: string, oldString: string | undefined, newString: string | undefined): string {
    if (oldString === undefined || oldString === null || oldString.length === 0) {
        // 没有 oldString -- 直接用 newString(可能是追加场景)
        return newString ?? '';
    }
    // 把第一个匹配的 oldString 替换成 newString
    const idx = original.indexOf(oldString);
    if (idx === -1) {
        // oldString 在原文件里找不到 -- 退化为 newString
        // 注:这里不抛错,因为 CLI 可能传的是规范化后的字符串(空白差异等)
        return newString ?? '';
    }
    return original.slice(0, idx) + (newString ?? '') + original.slice(idx + oldString.length);
}

/**
 * 准备 diff 预览内容。
 *
 * 调用方(host)注入 readFile 函数:
 *   - 生产环境:vscode.workspace.fs.readFile
 *   - 测试环境:mock 实现
 *
 * 返回 null 的情况:
 *   - 工具名不是 EditFile/WriteFile
 *   - argsJson 不是合法 JSON
 *   - path 字段缺失
 *
 * 不抛异常 -- 文件读取失败时把 leftContent 置空串(展示为"新文件")。
 */
export async function prepareDiffPreview(
    toolName: string,
    argsJson: string,
    readFile: ReadFileFn,
): Promise<DiffPreviewContent | null> {
    const filePath = extractFilePath(toolName, argsJson);
    if (!filePath) return null;
    const args = tryParseArgsJson(argsJson);
    if (!args) return null;

    const isEdit = EDIT_FILE_TOOLS.has(toolName);
    const isWrite = WRITE_FILE_TOOLS.has(toolName);
    if (!isEdit && !isWrite) return null;

    // 读原文件 -- 失败时把 leftContent 置空串(文件不存在/权限不足等)
    let leftContent = '';
    try {
        const bytes = await readFile(filePath);
        leftContent = decodeUtf8(bytes);
    } catch {
        // 文件不存在 / 读取失败 -- 左边为空(展示为"新文件" diff)
        leftContent = '';
    }

    // 构造右边内容
    let rightContent: string;
    let operation: 'edit' | 'write';
    if (isEdit) {
        const oldString = typeof args.oldString === 'string' ? args.oldString : undefined;
        const newString = typeof args.newString === 'string' ? args.newString : undefined;
        rightContent = applyEditReplace(leftContent, oldString, newString);
        operation = 'edit';
    } else {
        // WriteFile -- 右边直接用 content
        rightContent = typeof args.content === 'string' ? args.content : '';
        operation = 'write';
    }

    // 标题:用 basename 避免太长
    const baseName = extractBaseName(filePath);
    return {
        leftContent,
        rightContent,
        leftTitle: `${baseName} (before)`,
        rightTitle: `${baseName} (after)`,
        filePath,
        operation,
    };
}

/** 从文件路径提取 basename(不依赖 path 模块,跨平台)。 */
function extractBaseName(filePath: string): string {
    // 同时处理 / 和 \(Windows 路径)
    const normalized = filePath.replace(/\\/g, '/');
    const parts = normalized.split('/');
    return parts[parts.length - 1] || filePath;
}

// ============================================================
// Untitled Uri 构造 -- 给 host 调 vscode.diff 用
// ============================================================

/**
 * 构造 Untitled 文档的 Uri(用于 vscode.diff 的左右两侧)。
 *
 * Untitled 文档由 VSCode 内部管理,内容通过 vscode.workspace.openTextDocument(uri) +
 * TextEditor.edit 写入。
 *
 * 简化方案:用 'untitled:' scheme,内容通过 vscode.commands.executeCommand
 * 'vscode.diff' 后由用户手动查看(host 端实现会改用更可靠的 TextContentProvider)。
 *
 * 注:host 端实际不直接用这个函数 -- 这里只是给测试验证 Uri 字符串构造。
 * host 端用 registerTextDocumentContentProvider 注册 'clawcode:' scheme 的 provider,
 * 把 DiffPreviewContent 直接映射到内容。
 */
export function buildDiffUri(side: 'left' | 'right', filePath: string, content: string): {
    scheme: string;
    authority: string;
    path: string;
    query: string;
    fragment: string;
} {
    // 用 clawcode-diff scheme -- host 端 registerTextDocumentContentProvider 注册
    // path 用 base64 编码避免特殊字符问题(如 query string 里的 ? & 等)
    const sideMark = side === 'left' ? 'L' : 'R';
    const encodedPath = Buffer.from(filePath, 'utf-8').toString('base64');
    const encodedContent = Buffer.from(content, 'utf-8').toString('base64');
    return {
        scheme: 'clawcode-diff',
        authority: sideMark,
        path: `/${encodedPath}`,
        query: `c=${encodedContent}`,
        fragment: '',
    };
}

/**
 * 从 Uri 的 query 里提取 content(给 TextDocumentContentProvider 用)。
 * 反向操作 buildDiffUri。
 */
export function decodeDiffUriContent(query: string): string {
    // query 形如 "c=<base64>"
    const match = /^c=([^&]+)$/.exec(query);
    if (!match) return '';
    try {
        return Buffer.from(match[1], 'base64').toString('utf-8');
    } catch {
        return '';
    }
}

/**
 * 从 Uri 的 path 里提取原始文件路径(给 TextDocumentContentProvider 用)。
 */
export function decodeDiffUriPath(uriPath: string): string {
    // path 形如 "/<base64>"
    const trimmed = uriPath.startsWith('/') ? uriPath.slice(1) : uriPath;
    try {
        return Buffer.from(trimmed, 'base64').toString('utf-8');
    } catch {
        return '';
    }
}
