/**
 * Phase 5 单元测试 -- 审批卡片数据结构 + 工具参数摘要提取。
 *
 * 覆盖:
 *   - tryParseArgsJson:JSON 解析容错
 *   - summarizeToolCall:不同工具的字段提取
 *   - isDiffCapable:工具是否支持 diff 预览
 *   - extractApprovalCardData:从 chunk input_request 提取卡片数据
 *   - extractToolCallCardData:从 chunk tool_call 提取卡片数据
 *   - buildApprovePayload:UiDecision -> ApproveRequest payload
 *   - decisionToScope:decision -> scope 映射
 *
 * 不测:
 *   - 实际 postMessage 路径(交给 approvalFlow.test.ts)
 *   - diff 内容准备(交给 diffPreview.test.ts)
 */

import * as assert from 'node:assert';
import {
    buildApprovePayload,
    decisionToScope,
    extractApprovalCardData,
    extractToolCallCardData,
    isDiffCapable,
    summarizeToolCall,
    tryParseArgsJson,
    uiDecisionToApproveDecision,
} from '../src/approvalTypes';
import { ChunkEvent } from '../src/protocol';

// ============================================================
// tryParseArgsJson
// ============================================================

describe('tryParseArgsJson', () => {
    it('合法 JSON 对象 -> 返回解析结果', () => {
        const result = tryParseArgsJson('{"path":"foo.ts","content":"hello"}');
        assert.deepStrictEqual(result, { path: 'foo.ts', content: 'hello' });
    });

    it('空字符串 -> undefined', () => {
        assert.strictEqual(tryParseArgsJson(''), undefined);
        assert.strictEqual(tryParseArgsJson(undefined as unknown as string), undefined);
        assert.strictEqual(tryParseArgsJson(null as unknown as string), undefined);
    });

    it('非法 JSON -> undefined(不抛异常)', () => {
        assert.strictEqual(tryParseArgsJson('not json'), undefined);
        assert.strictEqual(tryParseArgsJson('{path:foo}'), undefined);
        assert.strictEqual(tryParseArgsJson('{"a":1'), undefined);
    });

    it('JSON 数组 -> undefined(只接受对象)', () => {
        assert.strictEqual(tryParseArgsJson('[1,2,3]'), undefined);
    });

    it('JSON 原始类型 -> undefined(只接受对象)', () => {
        assert.strictEqual(tryParseArgsJson('"string"'), undefined);
        assert.strictEqual(tryParseArgsJson('42'), undefined);
        assert.strictEqual(tryParseArgsJson('null'), undefined);
        assert.strictEqual(tryParseArgsJson('true'), undefined);
    });
});

// ============================================================
// summarizeToolCall -- 按工具名走不同分支
// ============================================================

describe('summarizeToolCall', () => {
    it('EditFileTool -- 提取 path + oldString 预览', () => {
        const args = JSON.stringify({
            path: 'src/foo.ts',
            oldString: 'const x = 1;',
            newString: 'const x = 2;',
        });
        const summary = summarizeToolCall('EditFileTool', args);
        assert.strictEqual(summary.primary, 'EditFileTool: src/foo.ts');
        assert.ok(summary.secondary?.includes('const x = 1;'));
        assert.strictEqual(summary.parsedArgs?.path, 'src/foo.ts');
    });

    it('EditFile -- 别名也生效', () => {
        const args = JSON.stringify({ path: 'a.ts', oldString: 'old', newString: 'new' });
        const summary = summarizeToolCall('EditFile', args);
        assert.strictEqual(summary.primary, 'EditFile: a.ts');
    });

    it('EditFile 无 oldString -- secondary 为 undefined', () => {
        const args = JSON.stringify({ path: 'a.ts', newString: 'new' });
        const summary = summarizeToolCall('EditFileTool', args);
        assert.strictEqual(summary.primary, 'EditFileTool: a.ts');
        assert.strictEqual(summary.secondary, undefined);
    });

    it('WriteFileTool -- 提取 path + content 预览', () => {
        const longContent = 'x'.repeat(200);
        const args = JSON.stringify({ path: 'src/new.ts', content: longContent });
        const summary = summarizeToolCall('WriteFileTool', args);
        assert.strictEqual(summary.primary, 'WriteFileTool: src/new.ts');
        assert.ok(summary.secondary?.includes('x'.repeat(80)));
        // 长内容被截断
        assert.ok(summary.secondary!.length < 200);
    });

    it('BashTool -- 提取 command', () => {
        const args = JSON.stringify({ command: 'git status' });
        const summary = summarizeToolCall('BashTool', args);
        assert.strictEqual(summary.primary, 'BashTool: git status');
        assert.strictEqual(summary.secondary, undefined);
    });

    it('BashTool 长命令 -- 截断到 100 字符', () => {
        const longCmd = 'echo ' + 'x'.repeat(200);
        const args = JSON.stringify({ command: longCmd });
        const summary = summarizeToolCall('BashTool', args);
        assert.ok(summary.primary.length < 200);
        assert.ok(summary.primary.endsWith('...'));
    });

    it('PowerShellTool -- 提取 script', () => {
        const args = JSON.stringify({ script: 'Get-ChildItem' });
        const summary = summarizeToolCall('PowerShellTool', args);
        assert.strictEqual(summary.primary, 'PowerShellTool: Get-ChildItem');
    });

    it('RunScriptTool -- 提取 language + script', () => {
        const args = JSON.stringify({ language: 'python', script: 'print(1)' });
        const summary = summarizeToolCall('RunScriptTool', args);
        assert.ok(summary.primary.includes('[python]'));
        assert.ok(summary.primary.includes('print(1)'));
    });

    it('未知工具 -- 走通用 fallback', () => {
        const args = JSON.stringify({ foo: 'bar', baz: 42 });
        const summary = summarizeToolCall('SomeUnknownTool', args);
        assert.ok(summary.primary.startsWith('SomeUnknownTool:'));
        assert.ok(summary.primary.includes('foo'));
    });

    it('argsJson 解析失败 -- 兜底用原文', () => {
        const summary = summarizeToolCall('EditFileTool', 'not valid json');
        assert.ok(summary.primary.includes('EditFileTool'));
        assert.ok(summary.primary.includes('not valid json'));
        assert.strictEqual(summary.parsedArgs, undefined);
    });

    it('空 argsJson -- primary 仍包含工具名', () => {
        const summary = summarizeToolCall('EditFileTool', '');
        assert.ok(summary.primary.startsWith('EditFileTool'));
    });

    it('EditFile 无 path 字段 -- primary 显示 (no path)', () => {
        const args = JSON.stringify({ oldString: 'a', newString: 'b' });
        const summary = summarizeToolCall('EditFileTool', args);
        assert.strictEqual(summary.primary, 'EditFileTool: (no path)');
    });
});

// ============================================================
// isDiffCapable
// ============================================================

describe('isDiffCapable', () => {
    it('EditFileTool -> true', () => {
        assert.strictEqual(isDiffCapable('EditFileTool', '{"path":"a.ts"}'), true);
    });

    it('WriteFileTool -> true', () => {
        assert.strictEqual(isDiffCapable('WriteFileTool', '{"path":"a.ts"}'), true);
    });

    it('BashTool -> false', () => {
        assert.strictEqual(isDiffCapable('BashTool', '{"command":"ls"}'), false);
    });

    it('未知工具但有 path 字段 -> true(兜底)', () => {
        assert.strictEqual(isDiffCapable('MyCustomTool', '{"path":"x.ts"}'), true);
    });

    it('未知工具且无 path 字段 -> false', () => {
        assert.strictEqual(isDiffCapable('MyCustomTool', '{"foo":"bar"}'), false);
    });
});

// ============================================================
// extractApprovalCardData
// ============================================================

describe('extractApprovalCardData', () => {
    it('从 input_request chunk 提取卡片数据', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'input_request',
            requestId: 'af-req-abc123',
            toolName: 'EditFileTool',
            argsJson: JSON.stringify({ path: 'src/foo.ts', oldString: 'a', newString: 'b' }),
            promptText: '请确认是否修改文件',
            options: ['approve', 'deny', 'always_approve_tool', 'always_approve_tool_with_args'],
        };
        const card = extractApprovalCardData(chunk);
        assert.ok(card);
        assert.strictEqual(card!.requestId, 'af-req-abc123');
        assert.strictEqual(card!.toolName, 'EditFileTool');
        assert.strictEqual(card!.promptText, '请确认是否修改文件');
        assert.strictEqual(card!.options.length, 4);
        assert.strictEqual(card!.supportsDiff, true);
        assert.ok(card!.summary.primary.includes('src/foo.ts'));
    });

    it('非 input_request chunk -> null', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'text',
            content: 'hello',
        };
        assert.strictEqual(extractApprovalCardData(chunk), null);
    });

    it('缺 requestId -> null', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'input_request',
            toolName: 'EditFileTool',
            argsJson: '{}',
        };
        assert.strictEqual(extractApprovalCardData(chunk), null);
    });

    it('缺 toolName -> null', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'input_request',
            requestId: 'af-req-x',
            argsJson: '{}',
        };
        assert.strictEqual(extractApprovalCardData(chunk), null);
    });

    it('缺 options -> 兜底用 4 个默认选项', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'input_request',
            requestId: 'af-req-y',
            toolName: 'BashTool',
            argsJson: '{"command":"ls"}',
        };
        const card = extractApprovalCardData(chunk);
        assert.ok(card);
        assert.strictEqual(card!.options.length, 4);
        assert.ok(card!.options.includes('approve'));
        assert.ok(card!.options.includes('deny'));
        assert.ok(card!.options.includes('always_approve_tool'));
        assert.ok(card!.options.includes('always_approve_tool_with_args'));
    });

    it('promptText null -> 卡片 promptText 为 null', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'input_request',
            requestId: 'af-req-z',
            toolName: 'BashTool',
            argsJson: '{"command":"ls"}',
            promptText: null,
        };
        const card = extractApprovalCardData(chunk);
        assert.ok(card);
        assert.strictEqual(card!.promptText, null);
    });

    it('BashTool supportsDiff=false', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'input_request',
            requestId: 'af-req-bash',
            toolName: 'BashTool',
            argsJson: '{"command":"ls"}',
        };
        const card = extractApprovalCardData(chunk);
        assert.ok(card);
        assert.strictEqual(card!.supportsDiff, false);
    });
});

// ============================================================
// extractToolCallCardData
// ============================================================

describe('extractToolCallCardData', () => {
    it('从 tool_call chunk 提取卡片数据', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'tool_call',
            toolName: 'EditFileTool',
            argumentsJson: JSON.stringify({ path: 'src/foo.ts' }),
        };
        const card = extractToolCallCardData(chunk);
        assert.ok(card);
        assert.strictEqual(card!.toolName, 'EditFileTool');
        assert.strictEqual(card!.supportsDiff, true);
        assert.ok(card!.summary.primary.includes('src/foo.ts'));
    });

    it('非 tool_call chunk -> null', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'input_request',
            requestId: 'x',
            toolName: 'EditFileTool',
            argsJson: '{}',
        };
        assert.strictEqual(extractToolCallCardData(chunk), null);
    });

    it('缺 toolName -> null', () => {
        const chunk: ChunkEvent = {
            type: 'chunk',
            kind: 'tool_call',
            argumentsJson: '{}',
        };
        assert.strictEqual(extractToolCallCardData(chunk), null);
    });
});

// ============================================================
// uiDecisionToApproveDecision + decisionToScope
// ============================================================

describe('uiDecisionToApproveDecision', () => {
    it('approve -> approve', () => {
        assert.strictEqual(uiDecisionToApproveDecision('approve'), 'approve');
    });
    it('deny -> deny', () => {
        assert.strictEqual(uiDecisionToApproveDecision('deny'), 'deny');
    });
    it('always -> always_approve_tool', () => {
        assert.strictEqual(uiDecisionToApproveDecision('always'), 'always_approve_tool');
    });
});

describe('decisionToScope', () => {
    it('approve -> once', () => {
        assert.strictEqual(decisionToScope('approve'), 'once');
    });
    it('deny -> once', () => {
        assert.strictEqual(decisionToScope('deny'), 'once');
    });
    it('always_approve_tool -> standing', () => {
        assert.strictEqual(decisionToScope('always_approve_tool'), 'standing');
    });
    it('always_approve_tool_with_args -> standing', () => {
        assert.strictEqual(decisionToScope('always_approve_tool_with_args'), 'standing');
    });
});

// ============================================================
// buildApprovePayload
// ============================================================

describe('buildApprovePayload', () => {
    it('approve 决策 -> payload{decision:approve, scope:once}', () => {
        const payload = buildApprovePayload('af-req-1', 'approve');
        assert.strictEqual(payload.type, 'approve');
        assert.strictEqual(payload.requestId, 'af-req-1');
        assert.strictEqual(payload.decision, 'approve');
        assert.strictEqual(payload.scope, 'once');
        assert.strictEqual(payload.reason, undefined);
    });

    it('deny 决策 + reason -> payload 带 reason', () => {
        const payload = buildApprovePayload('af-req-2', 'deny', '用户拒绝执行 rm -rf');
        assert.strictEqual(payload.decision, 'deny');
        assert.strictEqual(payload.scope, 'once');
        assert.strictEqual(payload.reason, '用户拒绝执行 rm -rf');
    });

    it('always 决策 -> payload{decision:always_approve_tool, scope:standing}', () => {
        const payload = buildApprovePayload('af-req-3', 'always');
        assert.strictEqual(payload.decision, 'always_approve_tool');
        assert.strictEqual(payload.scope, 'standing');
    });

    it('空 reason -> 不带 reason 字段', () => {
        const payload = buildApprovePayload('af-req-4', 'deny', '   ');
        assert.strictEqual(payload.reason, undefined);
    });

    it('reason trim 处理', () => {
        const payload = buildApprovePayload('af-req-5', 'deny', '  too risky  ');
        assert.strictEqual(payload.reason, 'too risky');
    });

    it('payload 不含 Source 字段(D2 决策)', () => {
        const payload = buildApprovePayload('af-req-6', 'approve');
        const keys = Object.keys(payload);
        assert.ok(!keys.includes('source'));
        assert.ok(!keys.includes('Source'));
    });
});
