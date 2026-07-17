/**
 * Phase 5:审批 UI 卡片数据结构 + 工具参数摘要提取。
 *
 * 职责:
 *   1. 从 chunk 事件(input_request / tool_call)提取审批卡片需要的展示数据
 *   2. 为不同工具(EditFile / WriteFile / Bash / PowerShell 等)提取关键参数摘要
 *   3. 解析 argsJson 字符串,容错处理(JSON 解析失败时退化为字符串预览)
 *
 * 反模式(避免):
 *   - 不要硬编码工具名做特例(对未知工具用通用 fallback)
 *   - 不要在 webview 里解析 argsJson(host 端解析后传结构化数据,webview 只渲染)
 *   - 不要把 argsJson 原文展示给用户(可能很长 + 含敏感信息,只展示摘要)
 *
 * 不在本文件职责:
 *   - diff 内容准备(交给 diffPreview.ts)
 *   - webview DOM 渲染(交给 media/chat.js)
 */

import { ApproveDecision, ChunkEvent } from './protocol';

// ============================================================
// 数据结构 -- 给 webview 用的纯 JSON 数据
// ============================================================

/**
 * 工具参数摘要 -- 提取关键参数后的人可读表示。
 *
 * primary:   工具名 + 简短关键参数(展示在卡片标题位置)
 * secondary: 次要详情(展示在卡片正文,可选 -- 如 EditFile 的 oldString 预览)
 * argsJson:  原始 JSON 字符串(diff preview 用,不直接展示给用户)
 * parsedArgs: 解析后的参数对象(EditFile/WriteFile 等已知工具的字段提取结果)
 */
export interface ToolArgsSummary {
    /** 主标签:如 "EditFile: src/foo.ts" / "Bash: git status" / "UnknownTool" */
    primary: string;
    /** 次要详情:如 EditFile 的 oldString 前 80 字符预览 */
    secondary?: string;
    /** 工具参数原始 JSON 字符串(diff preview + 透传用) */
    argsJson: string;
    /** 解析后的工具参数对象(若 argsJson 不是合法 JSON 则为 undefined) */
    parsedArgs?: Record<string, unknown>;
}

/**
 * 审批卡片数据 -- 由 chunk input_request 事件构造,推给 webview 渲染。
 *
 * 卡片状态机:
 *   pending -> 用户点按钮 -> resolved(approved/denied)
 *   pending -> CLI 推 result ok:false -> error
 *   pending -> CLI 推 trace input_request_resolved -> resolved(auto)
 *
 * id 用 chunk.requestId(对应 ApproveRequest.requestId),保证 host 能找到对应的卡片。
 */
export interface ApprovalCardData {
    /** 卡片唯一 id,等于 chunk.requestId */
    requestId: string;
    /** 工具名,如 "EditFileTool" */
    toolName: string;
    /** 额外提示文本(可空,来自 chunk.promptText) */
    promptText: string | null;
    /** 工具参数摘要 */
    summary: ToolArgsSummary;
    /** 可选项(固定 4 个:approve / deny / always_approve_tool / always_approve_tool_with_args) */
    options: ApproveDecision[];
    /** 是否支持 diff 预览(EditFile / WriteFile 工具支持) */
    supportsDiff: boolean;
}

/**
 * 工具调用卡片数据 -- 由 chunk tool_call 事件构造(非审批场景,只是展示)。
 * 比 ApprovalCardData 简单:无 requestId / options / supportsDiff。
 */
export interface ToolCallCardData {
    /** 工具名 */
    toolName: string;
    /** 工具参数摘要 */
    summary: ToolArgsSummary;
    /** 是否支持 diff 预览 */
    supportsDiff: boolean;
}

// ============================================================
// 工具识别 + 参数提取
// ============================================================

/** 已知的支持 diff 预览的工具名(EditFile / WriteFile)。 */
const DIFF_CAPABLE_TOOLS = new Set<string>([
    'EditFileTool',
    'EditFile',
    'WriteFileTool',
    'WriteFile',
]);

/** 安全地把 argsJson 解析成对象 -- 失败时返回 undefined。 */
export function tryParseArgsJson(argsJson: string | undefined | null): Record<string, unknown> | undefined {
    if (!argsJson || typeof argsJson !== 'string') return undefined;
    try {
        const parsed = JSON.parse(argsJson);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
            return parsed as Record<string, unknown>;
        }
        return undefined;
    } catch {
        return undefined;
    }
}

/** 判断工具是否支持 diff 预览(按工具名 + 参数是否有 path 字段)。 */
export function isDiffCapable(toolName: string, argsJson: string): boolean {
    if (DIFF_CAPABLE_TOOLS.has(toolName)) return true;
    // 兜底:未知工具但 argsJson 里有 path 字段也认为支持
    const args = tryParseArgsJson(argsJson);
    return !!args && typeof args.path === 'string';
}

/** 截取前 N 个字符,过长尾部加省略号。 */
function truncate(text: string, max: number): string {
    if (text.length <= max) return text;
    return text.slice(0, max) + '...';
}

/** 把任意值转成字符串表示(用于参数摘要展示)。 */
function valueToPreview(v: unknown): string {
    if (v === null || v === undefined) return '';
    if (typeof v === 'string') return v;
    if (typeof v === 'number' || typeof v === 'boolean') return String(v);
    try {
        return JSON.stringify(v);
    } catch {
        return String(v);
    }
}

/**
 * 提取工具参数摘要 -- 根据工具名走不同分支,未知工具走通用 fallback。
 *
 * 已知工具的字段映射(对齐 ClawCode.Tools 里的工具名):
 *   - EditFileTool / EditFile: { path, oldString, newString } -> primary=path, secondary=oldString 前 80 字符
 *   - WriteFileTool / WriteFile: { path, content }            -> primary=path, secondary=content 前 80 字符
 *   - BashTool / Bash:        { command, ... }                -> primary=command 前 100 字符
 *   - PowerShellTool:         { script, ... }                 -> primary=script 前 100 字符
 *   - RunScriptTool:          { script, language, ... }       -> primary=script 前 100 字符
 *   - 其他:                                                   -> primary=JSON 前 200 字符
 */
export function summarizeToolCall(toolName: string, argsJson: string): ToolArgsSummary {
    const parsedArgs = tryParseArgsJson(argsJson);
    const fallback: ToolArgsSummary = {
        primary: `${toolName}: ${truncate(argsJson || '', 200)}`,
        argsJson: argsJson || '',
        parsedArgs,
    };
    if (!parsedArgs) {
        // argsJson 解析失败 -- 兜底用原文展示
        return fallback;
    }
    switch (toolName) {
        case 'EditFileTool':
        case 'EditFile': {
            const path = valueToPreview(parsedArgs.path);
            const oldStr = valueToPreview(parsedArgs.oldString);
            return {
                primary: `${toolName}: ${path || '(no path)'}`,
                secondary: oldStr ? `替换前: ${truncate(oldStr, 80)}` : undefined,
                argsJson,
                parsedArgs,
            };
        }
        case 'WriteFileTool':
        case 'WriteFile': {
            const path = valueToPreview(parsedArgs.path);
            const content = valueToPreview(parsedArgs.content);
            return {
                primary: `${toolName}: ${path || '(no path)'}`,
                secondary: content ? `写入内容预览: ${truncate(content, 80)}` : undefined,
                argsJson,
                parsedArgs,
            };
        }
        case 'BashTool':
        case 'Bash': {
            const cmd = valueToPreview(parsedArgs.command);
            return {
                primary: `${toolName}: ${truncate(cmd, 100) || '(no command)'}`,
                argsJson,
                parsedArgs,
            };
        }
        case 'PowerShellTool':
        case 'PowerShell': {
            const script = valueToPreview(parsedArgs.script);
            return {
                primary: `${toolName}: ${truncate(script, 100) || '(no script)'}`,
                argsJson,
                parsedArgs,
            };
        }
        case 'RunScriptTool':
        case 'RunScript': {
            const script = valueToPreview(parsedArgs.script);
            const lang = valueToPreview(parsedArgs.language);
            return {
                primary: `${toolName} [${lang || 'unknown'}]: ${truncate(script, 100) || '(no script)'}`,
                argsJson,
                parsedArgs,
            };
        }
        default: {
            // 未知工具 -- 走通用 fallback
            return fallback;
        }
    }
}

/**
 * 从 chunk input_request 事件提取 ApprovalCardData。
 * 若 chunk 不是 input_request 或缺关键字段,返回 null。
 */
export function extractApprovalCardData(chunk: ChunkEvent): ApprovalCardData | null {
    if (chunk.kind !== 'input_request') return null;
    const requestId = chunk.requestId;
    const toolName = chunk.toolName;
    if (!requestId || !toolName) return null;
    const argsJson = chunk.argsJson || '';
    const summary = summarizeToolCall(toolName, argsJson);
    const options = chunk.options && chunk.options.length > 0
        ? chunk.options
        : (['approve', 'deny', 'always_approve_tool', 'always_approve_tool_with_args'] as ApproveDecision[]);
    return {
        requestId,
        toolName,
        promptText: chunk.promptText ?? null,
        summary,
        options,
        supportsDiff: isDiffCapable(toolName, argsJson),
    };
}

/**
 * 从 chunk tool_call 事件提取 ToolCallCardData(非审批场景)。
 * 若 chunk 不是 tool_call 或缺关键字段,返回 null。
 */
export function extractToolCallCardData(chunk: ChunkEvent): ToolCallCardData | null {
    if (chunk.kind !== 'tool_call') return null;
    const toolName = chunk.toolName;
    if (!toolName) return null;
    const argsJson = chunk.argumentsJson || '';
    const summary = summarizeToolCall(toolName, argsJson);
    return {
        toolName,
        summary,
        supportsDiff: isDiffCapable(toolName, argsJson),
    };
}

// ============================================================
// ApproveRequest 构造 -- 把 UI 决策转成协议请求
// ============================================================

/** 用户在 UI 上点的按钮 -- 对应 4 种 decision 选项。 */
export type UiDecision = 'approve' | 'deny' | 'always';

/** UI 选项 -> ApproveDecision 映射。 */
export function uiDecisionToApproveDecision(ui: UiDecision): ApproveDecision {
    switch (ui) {
        case 'approve': return 'approve';
        case 'deny':    return 'deny';
        case 'always':  return 'always_approve_tool';
        default: {
            // 穷举守卫,防止后续新增 UiDecision 时漏处理
            const _exhaustive: never = ui;
            return _exhaustive;
        }
    }
}

/** ApproveDecision -> ApproveScope 映射(对齐 docs/ipc-protocol.md §3.5 decision/scope 表)。 */
export function decisionToScope(decision: ApproveDecision): 'once' | 'standing' {
    // approve / deny -> once
    // always_approve_tool / always_approve_tool_with_args -> standing
    if (decision === 'always_approve_tool' || decision === 'always_approve_tool_with_args') {
        return 'standing';
    }
    return 'once';
}

/**
 * 构造 ApproveRequest 的 payload(不含 id,id 由 chatViewProvider 注入,因为要保持唯一)。
 *
 * 反模式(避免):
 *   - 不要带 Source 字段(D2 决策,CLI 持有)
 *   - 不要在 reason 里塞原始 argsJson(可能含敏感信息)
 */
export interface ApproveRequestPayload {
    type: 'approve';
    requestId: string;
    decision: ApproveDecision;
    scope: 'once' | 'standing';
    reason?: string;
}

export function buildApprovePayload(
    requestId: string,
    ui: UiDecision,
    reason?: string,
): ApproveRequestPayload {
    const decision = uiDecisionToApproveDecision(ui);
    const scope = decisionToScope(decision);
    const payload: ApproveRequestPayload = {
        type: 'approve',
        requestId,
        decision,
        scope,
    };
    // reason 可选 -- deny 时建议填,其他场景省略
    if (reason && reason.trim().length > 0) {
        payload.reason = reason.trim();
    }
    return payload;
}
