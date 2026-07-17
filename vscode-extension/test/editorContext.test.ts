/**
 * Phase 6 单元测试 -- editorContextCore 纯逻辑函数。
 *
 * 覆盖(对齐验收标准 §7:至少 4 个测试):
 *   1. context 提取(buildSelectionFromRange -- 模拟从 TextEditor 提取 activeFile/languageId/selection)
 *   2. sendSelection 命令处理(validateSelectionForSend -- 边界判断)
 *   3. @file 语法解析(parseFileReferences -- 绝对/相对/引号/去重)
 *   4. diagnostics 收集(collectDiagnosticItems -- 限制 10 条 + errors 优先)
 *
 * 测试策略:
 *   - 只测 editorContextCore 里的纯逻辑函数(不依赖 vscode API)
 *   - vscode 包装函数(collectDiagnostics / extractEditorContext)走集成测试
 *   - 用 mock 数据驱动,不读真实文件 / 不调真实 vscode API
 *
 * 不测:
 *   - 真实 vscode.languages.getDiagnostics(需 vscode 运行时)
 *   - 真实 activeTextEditor(需 VSCode 实例)
 */

import * as assert from 'node:assert';
import {
    buildSelectionFromRange,
    collectDiagnosticItems,
    formatContextStatusFromRange,
    MAX_DIAGNOSTICS,
    parseFileReferences,
    severityRank,
    validateSelectionForSend,
} from '../src/editorContextCore';

// ============================================================
// 1. context 提取 -- buildSelectionFromRange(模拟从 TextEditor 提取 selection)
// ============================================================

describe('buildSelectionFromRange -- 模拟从 TextEditor 提取 selection', () => {
    it('单行选区 -> startLine==endLine(1-indexed)', () => {
        // 模拟:VSCode Selection.start.line=5(0-indexed),Selection.end.line=5,text='const x = 1;'
        const sel = buildSelectionFromRange(5, 5, 'const x = 1;');
        assert.strictEqual(sel.startLine, 6);   // 1-indexed
        assert.strictEqual(sel.endLine, 6);
        assert.strictEqual(sel.text, 'const x = 1;');
    });

    it('多行选区(从上往下选)-- startLine < endLine', () => {
        // 0-indexed line 9-11(包含 3 行)
        const sel = buildSelectionFromRange(9, 11, 'line1\nline2\nline3');
        assert.strictEqual(sel.startLine, 10);
        assert.strictEqual(sel.endLine, 12);
        assert.strictEqual(sel.text, 'line1\nline2\nline3');
    });

    it('多行选区(从下往上选 isReversed)-- 自动归一化为 start<end', () => {
        // 模拟 isReversed:Selection.start.line=11, Selection.end.line=9(从下往上选)
        // 期望:startLine=10(1-indexed 的 min),endLine=12
        const sel = buildSelectionFromRange(11, 9, 'line1\nline2\nline3');
        assert.strictEqual(sel.startLine, 10);
        assert.strictEqual(sel.endLine, 12);
        assert.strictEqual(sel.text, 'line1\nline2\nline3');
    });

    it('空选区(text=空串) -> startLine==endLine,text=""', () => {
        // 光标位置在 line 0(0-indexed),无选区
        const sel = buildSelectionFromRange(0, 0, '');
        assert.strictEqual(sel.startLine, 1);
        assert.strictEqual(sel.endLine, 1);
        assert.strictEqual(sel.text, '');
    });

    it('0,0 行 + 空字符串 -> 1,1 行空选区(边界:文件首行光标)', () => {
        const sel = buildSelectionFromRange(0, 0, '');
        assert.strictEqual(sel.startLine, 1);
        assert.strictEqual(sel.endLine, 1);
    });
});

// ============================================================
// 2. sendSelection 命令处理 -- validateSelectionForSend
// ============================================================

describe('validateSelectionForSend -- sendSelection 命令边界判断', () => {
    it('有选区且有文本 -> ok=true', () => {
        const verdict = validateSelectionForSend('const x = 1;', false);
        assert.strictEqual(verdict.ok, true);
    });

    it('selection.isEmpty=true -> ok=false, reason=no_selection', () => {
        // 模拟用户没选区,光标只是放在某行
        const verdict = validateSelectionForSend('', true);
        assert.strictEqual(verdict.ok, false);
        if (!verdict.ok) {
            assert.strictEqual(verdict.reason, 'no_selection');
        }
    });

    it('selection 有范围但文本为空串 -> ok=false, reason=empty_text', () => {
        // 边界:Selection.isEmpty=false,但 getText 返回空(理论上不会发生,但兜底)
        const verdict = validateSelectionForSend('', false);
        assert.strictEqual(verdict.ok, false);
        if (!verdict.ok) {
            assert.strictEqual(verdict.reason, 'empty_text');
        }
    });

    it('selection 文本全空白 -> ok=false, reason=empty_text', () => {
        // 用户选了一行只有空格的内容
        const verdict = validateSelectionForSend('   \n\t  ', false);
        assert.strictEqual(verdict.ok, false);
        if (!verdict.ok) {
            assert.strictEqual(verdict.reason, 'empty_text');
        }
    });

    it('文本只含一个字符 -> ok=true(边界最小有效选区)', () => {
        const verdict = validateSelectionForSend('x', false);
        assert.strictEqual(verdict.ok, true);
    });

    it('text=undefined -> ok=false, reason=empty_text(防御性)', () => {
        const verdict = validateSelectionForSend(undefined, false);
        assert.strictEqual(verdict.ok, false);
        if (!verdict.ok) {
            assert.strictEqual(verdict.reason, 'empty_text');
        }
    });
});

// ============================================================
// 3. @file 语法解析 -- parseFileReferences
// ============================================================

describe('parseFileReferences -- @file:path 解析', () => {
    it('无引用 -> 空数组', () => {
        assert.deepStrictEqual(
            parseFileReferences('hello world', '/workspace'),
            [],
        );
    });

    it('单条相对路径 -> 相对 workspaceRoot', () => {
        const refs = parseFileReferences('看下 @file:src/foo.ts', '/workspace');
        assert.strictEqual(refs.length, 1);
        // 路径解析应该 normalize -- 期望 'src/foo.ts' 拼到 workspace root
        assert.ok(refs[0].endsWith('src/foo.ts') || refs[0].endsWith('src\\foo.ts'));
        assert.ok(refs[0].startsWith('/workspace') || refs[0].includes('\\workspace') || refs[0].includes(':\\'));
    });

    it('绝对路径 -- Unix 风格 /abs/path', () => {
        const refs = parseFileReferences('看下 @file:/home/user/bar.ts', '/workspace');
        assert.strictEqual(refs.length, 1);
        // Unix 绝对路径直接 resolve
        assert.ok(refs[0].endsWith('bar.ts'));
    });

    it('绝对路径 -- Windows 风格 C:\\abs\\path', () => {
        // Windows 上 path.isAbsolute 识别 C:\
        // 跨平台:在非 Windows 跑此测试时,C:\ 不会被识别为绝对路径,会拼到 workspace 前面
        // 测试只验证不抛异常 + 末尾包含文件名
        const refs = parseFileReferences('看下 @file:C:\\\\code\\\\bar.ts', '/workspace');
        assert.strictEqual(refs.length, 1);
        assert.ok(refs[0].endsWith('bar.ts') || refs[0].includes('bar.ts'));
    });

    it('双引号包裹路径(允许空格)', () => {
        const refs = parseFileReferences(
            '看下 @file:"src/path with spaces/foo.ts" 这个文件',
            '/workspace',
        );
        assert.strictEqual(refs.length, 1);
        assert.ok(refs[0].includes('foo.ts'));
    });

    it('单引号包裹路径(允许空格)', () => {
        const refs = parseFileReferences(
            "看下 @file:'src/path with spaces/foo.ts'",
            '/workspace',
        );
        assert.strictEqual(refs.length, 1);
        assert.ok(refs[0].includes('foo.ts'));
    });

    it('多条引用 -> 按出现顺序返回', () => {
        const refs = parseFileReferences(
            '看下 @file:src/a.ts 和 @file:src/b.ts 还有 @file:src/c.ts',
            '/workspace',
        );
        assert.strictEqual(refs.length, 3);
        assert.ok(refs[0].endsWith('a.ts'));
        assert.ok(refs[1].endsWith('b.ts'));
        assert.ok(refs[2].endsWith('c.ts'));
    });

    it('重复引用 -> 去重保序', () => {
        const refs = parseFileReferences(
            '@file:src/a.ts @file:src/a.ts @file:src/a.ts',
            '/workspace',
        );
        assert.strictEqual(refs.length, 1);
    });

    it('无 workspaceRoot -> 相对 activeFilePath 解析', () => {
        const refs = parseFileReferences(
            '@file:../sibling/foo.ts',
            undefined,
            '/workspace/src/bar.ts',
        );
        assert.strictEqual(refs.length, 1);
        // 应该解析到 /workspace/sibling/foo.ts
        assert.ok(refs[0].includes('sibling'));
        assert.ok(refs[0].endsWith('foo.ts'));
    });

    it('无 workspaceRoot 且无 activeFilePath -> 退化相对路径', () => {
        // 没有任何基点,直接 resolve 相对当前进程 cwd
        const refs = parseFileReferences('@file:src/foo.ts', undefined, undefined);
        assert.strictEqual(refs.length, 1);
        // 应该是 resolve 后的绝对路径(以 / 或驱动器开头)
        assert.ok(refs[0].length > 0);
    });

    it('消息为空串 -> 空数组', () => {
        assert.deepStrictEqual(parseFileReferences('', '/workspace'), []);
    });

    it('消息非字符串 -> 空数组(防御性)', () => {
        // @ts-expect-error 测试故意传非字符串
        assert.deepStrictEqual(parseFileReferences(null, '/workspace'), []);
        // @ts-expect-error 测试故意传非字符串
        assert.deepStrictEqual(parseFileReferences(undefined, '/workspace'), []);
    });

    it('@file: 后无内容 -> 跳过', () => {
        // @file: 后立刻是空白 -> 第三组捕获空串,跳过
        const refs = parseFileReferences('看下 @file: 这个', '/workspace');
        assert.strictEqual(refs.length, 0);
    });
});

// ============================================================
// 4. diagnostics 收集 -- collectDiagnosticItems(限制 10 + errors 优先)
// ============================================================

describe('collectDiagnosticItems -- 限制 10 条 + errors 优先', () => {
    it('空数组 -> 空数组', () => {
        assert.deepStrictEqual(collectDiagnosticItems([]), []);
    });

    it('单条 error -> 返回 1 条', () => {
        const items = collectDiagnosticItems([
            { severity: 'error', message: 'Cannot find name', source: 'ts', startLine: 5 },
        ]);
        assert.strictEqual(items.length, 1);
        assert.strictEqual(items[0].severity, 'error');
        assert.strictEqual(items[0].message, 'Cannot find name');
        assert.strictEqual(items[0].source, 'ts');
        assert.strictEqual(items[0].startLine, 5);
    });

    it('errors 优先 -> errors 在 warnings 前', () => {
        // 输入:warnings 在前,errors 在后
        const items = collectDiagnosticItems([
            { severity: 'warning', message: 'w1', startLine: 1 },
            { severity: 'error', message: 'e1', startLine: 10 },
            { severity: 'warning', message: 'w2', startLine: 2 },
            { severity: 'error', message: 'e2', startLine: 20 },
        ]);
        // 期望顺序:e1, e2, w1, w2(errors 先,同 severity 按行号升序)
        assert.strictEqual(items.length, 4);
        assert.strictEqual(items[0].message, 'e1');
        assert.strictEqual(items[1].message, 'e2');
        assert.strictEqual(items[2].message, 'w1');
        assert.strictEqual(items[3].message, 'w2');
    });

    it('超过 10 条 -> 只保留前 10 条(裁剪后 errors 优先)', () => {
        // 构造 15 条:5 warnings + 10 errors -- 期望保留 10 errors(errors 优先)
        const input: Array<{ severity: string; message: string; startLine?: number }> = [];
        for (let i = 0; i < 5; i++) {
            input.push({ severity: 'warning', message: `w${i}`, startLine: 100 + i });
        }
        for (let i = 0; i < 10; i++) {
            input.push({ severity: 'error', message: `e${i}`, startLine: 200 + i });
        }
        const items = collectDiagnosticItems(input);
        assert.strictEqual(items.length, MAX_DIAGNOSTICS);
        // 全部应是 error(因为 10 个 errors 已经填满)
        assert.ok(items.every((it) => it.severity === 'error'));
    });

    it('errors 不足 10 个 -> 用 warnings 补齐', () => {
        // 3 errors + 10 warnings -- 期望 3 errors + 7 warnings = 10
        const input: Array<{ severity: string; message: string; startLine?: number }> = [];
        for (let i = 0; i < 3; i++) {
            input.push({ severity: 'error', message: `e${i}`, startLine: i });
        }
        for (let i = 0; i < 10; i++) {
            input.push({ severity: 'warning', message: `w${i}`, startLine: 100 + i });
        }
        const items = collectDiagnosticItems(input);
        assert.strictEqual(items.length, MAX_DIAGNOSTICS);
        // 前 3 个 errors,后 7 个 warnings
        const errors = items.filter((it) => it.severity === 'error');
        const warnings = items.filter((it) => it.severity === 'warning');
        assert.strictEqual(errors.length, 3);
        assert.strictEqual(warnings.length, 7);
    });

    it('同 severity 内按行号升序', () => {
        // 输入行号乱序,期望输出按行号升序
        const items = collectDiagnosticItems([
            { severity: 'error', message: 'e3', startLine: 30 },
            { severity: 'error', message: 'e1', startLine: 10 },
            { severity: 'error', message: 'e2', startLine: 20 },
        ]);
        assert.strictEqual(items[0].message, 'e1');
        assert.strictEqual(items[1].message, 'e2');
        assert.strictEqual(items[2].message, 'e3');
    });

    it('字段保留 -- source / startColumn / code', () => {
        const items = collectDiagnosticItems([
            {
                severity: 'error',
                message: 'Cannot find name',
                source: 'typescript',
                startLine: 42,
                startColumn: 6,
                code: 'TS2304',
            },
        ]);
        assert.strictEqual(items[0].source, 'typescript');
        assert.strictEqual(items[0].startColumn, 6);
        assert.strictEqual(items[0].code, 'TS2304');
    });

    it('可选字段缺失 -> 不输出 undefined 字段', () => {
        const items = collectDiagnosticItems([
            { severity: 'info', message: 'just info' },
        ]);
        assert.strictEqual(items.length, 1);
        assert.strictEqual(items[0].severity, 'info');
        assert.strictEqual(items[0].message, 'just info');
        // source / startLine / startColumn / code 都不应存在
        assert.ok(!('source' in items[0]));
        assert.ok(!('startLine' in items[0]));
        assert.ok(!('startColumn' in items[0]));
        assert.ok(!('code' in items[0]));
    });

    it('severity 未知 -> 排在最后(rank=4)', () => {
        const items = collectDiagnosticItems([
            { severity: 'unknown', message: 'u1' },
            { severity: 'error', message: 'e1' },
        ]);
        assert.strictEqual(items[0].message, 'e1');
        assert.strictEqual(items[1].message, 'u1');
    });
});

// ============================================================
// 5. formatContextStatusFromRange -- 状态条文本
// ============================================================

describe('formatContextStatusFromRange -- 状态条文本', () => {
    it('无 filePath -> (无活动文件)', () => {
        assert.strictEqual(
            formatContextStatusFromRange(undefined, 0, 0, true),
            '(无活动文件)',
        );
        assert.strictEqual(
            formatContextStatusFromRange('', 0, 0, true),
            '(无活动文件)',
        );
    });

    it('空选区(isEmpty=true) -> <basename>:L<line>', () => {
        const text = formatContextStatusFromRange(
            '/workspace/src/foo.ts', 10, 10, true,
        );
        assert.ok(text.includes('foo.ts'));
        assert.ok(text.includes('L10'));
        assert.ok(!text.includes('-'));   // 不应有 L10-L10
    });

    it('单行选区(startLine==endLine) -> <basename>:L<line>', () => {
        const text = formatContextStatusFromRange(
            '/workspace/src/foo.ts', 10, 10, false,
        );
        assert.ok(text.includes('L10'));
        assert.ok(!text.includes('-'));
    });

    it('多行选区 -> <basename>:L<startLine>-L<endLine>', () => {
        const text = formatContextStatusFromRange(
            '/workspace/src/foo.ts', 10, 25, false,
        );
        assert.ok(text.includes('L10-L25'));
    });

    it('Windows 路径 -> basename 正确提取', () => {
        const text = formatContextStatusFromRange(
            'C:\\\\code\\\\src\\\\bar.ts', 1, 5, false,
        );
        assert.ok(text.includes('bar.ts'));
    });
});

// ============================================================
// 6. severityRank -- severity 排序辅助
// ============================================================

describe('severityRank -- severity 排序值', () => {
    it('string severity 正确映射', () => {
        assert.strictEqual(severityRank('error'), 0);
        assert.strictEqual(severityRank('warning'), 1);
        assert.strictEqual(severityRank('info'), 2);
        assert.strictEqual(severityRank('hint'), 3);
    });

    it('number severity 直接返回(对齐 vscode.DiagnosticSeverity)', () => {
        assert.strictEqual(severityRank(0), 0);  // Error
        assert.strictEqual(severityRank(1), 1);  // Warning
        assert.strictEqual(severityRank(2), 2);  // Information
        assert.strictEqual(severityRank(3), 3);  // Hint
    });

    it('未知 severity -> 4(排最后)', () => {
        assert.strictEqual(severityRank('unknown'), 4);
        assert.strictEqual(severityRank(''), 4);
    });
});
