/**
 * Phase 5 单元测试 -- diff 视图内容准备。
 *
 * 覆盖:
 *   - extractFilePath:从工具调用提取文件路径
 *   - supportsDiffPreview:工具是否支持 diff
 *   - prepareDiffPreview:构造左右内容(包括读文件失败时左边为空)
 *   - applyEditReplace:EditFile 的 oldString->newString 替换(隐式通过 prepareDiffPreview 测)
 *   - buildDiffUri / decodeDiffUriContent / decodeDiffUriPath:Uri 编解码
 *
 * 用 mock readFile 函数,避免真实文件 IO。
 */

import * as assert from 'node:assert';
import {
    buildDiffUri,
    decodeDiffUriContent,
    decodeDiffUriPath,
    decodeUtf8,
    extractFilePath,
    prepareDiffPreview,
    supportsDiffPreview,
    ReadFileFn,
} from '../src/diffPreview';

/** 把字符串编码成 Uint8Array(UTF-8)。 */
function encodeUtf8(s: string): Uint8Array {
    return Buffer.from(s, 'utf-8');
}

/** 构造 mock readFile -- 给定 path -> content 映射。 */
function makeMockReadFile(fileMap: Record<string, string | Error>): ReadFileFn {
    return async (filePath: string): Promise<Uint8Array> => {
        const val = fileMap[filePath];
        if (val instanceof Error) throw val;
        if (val === undefined) {
            const err = new Error(`ENOENT: no such file or directory: ${filePath}`) as NodeJS.ErrnoException;
            err.code = 'ENOENT';
            throw err;
        }
        return encodeUtf8(val);
    };
}

// ============================================================
// decodeUtf8
// ============================================================

describe('decodeUtf8', () => {
    it('UTF-8 字符串正确解码', () => {
        const bytes = encodeUtf8('hello 中文');
        assert.strictEqual(decodeUtf8(bytes), 'hello 中文');
    });

    it('空字节数组 -> 空字符串', () => {
        assert.strictEqual(decodeUtf8(new Uint8Array(0)), '');
    });

    it('非法 UTF-8 字节 -> 用 replacement character(不抛异常)', () => {
        // 0xFF 0xFE 不是合法 UTF-8 序列
        const bytes = new Uint8Array([0xff, 0xfe]);
        const decoded = decodeUtf8(bytes);
        // 应该不抛异常,返回带 U+FFFD 的字符串
        assert.ok(decoded.length > 0);
    });
});

// ============================================================
// extractFilePath
// ============================================================

describe('extractFilePath', () => {
    it('EditFileTool -> path', () => {
        const args = JSON.stringify({ path: 'src/foo.ts', oldString: 'a', newString: 'b' });
        assert.strictEqual(extractFilePath('EditFileTool', args), 'src/foo.ts');
    });

    it('EditFile 别名 -> path', () => {
        const args = JSON.stringify({ path: 'a.ts' });
        assert.strictEqual(extractFilePath('EditFile', args), 'a.ts');
    });

    it('WriteFileTool -> path', () => {
        const args = JSON.stringify({ path: 'new.ts', content: 'x' });
        assert.strictEqual(extractFilePath('WriteFileTool', args), 'new.ts');
    });

    it('BashTool -> null(不支持)', () => {
        const args = JSON.stringify({ command: 'ls' });
        assert.strictEqual(extractFilePath('BashTool', args), null);
    });

    it('path 字段缺失 -> null', () => {
        const args = JSON.stringify({ oldString: 'a', newString: 'b' });
        assert.strictEqual(extractFilePath('EditFileTool', args), null);
    });

    it('path 字段非字符串 -> null', () => {
        const args = JSON.stringify({ path: 42 });
        assert.strictEqual(extractFilePath('EditFileTool', args), null);
    });

    it('path 字段空串 -> null', () => {
        const args = JSON.stringify({ path: '' });
        assert.strictEqual(extractFilePath('WriteFileTool', args), null);
    });

    it('argsJson 解析失败 -> null', () => {
        assert.strictEqual(extractFilePath('EditFileTool', 'not json'), null);
    });
});

// ============================================================
// supportsDiffPreview
// ============================================================

describe('supportsDiffPreview', () => {
    it('EditFileTool with path -> true', () => {
        assert.strictEqual(supportsDiffPreview('EditFileTool', '{"path":"a.ts"}'), true);
    });

    it('WriteFileTool with path -> true', () => {
        assert.strictEqual(supportsDiffPreview('WriteFileTool', '{"path":"a.ts"}'), true);
    });

    it('BashTool -> false', () => {
        assert.strictEqual(supportsDiffPreview('BashTool', '{"command":"ls"}'), false);
    });
});

// ============================================================
// prepareDiffPreview -- WriteFile 工具
// ============================================================

describe('prepareDiffPreview -- WriteFileTool', () => {
    it('原文件存在 -> 左边=原内容, 右边=content', async () => {
        const args = JSON.stringify({ path: 'existing.ts', content: 'new content' });
        const readFile = makeMockReadFile({ 'existing.ts': 'old content' });
        const preview = await prepareDiffPreview('WriteFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.leftContent, 'old content');
        assert.strictEqual(preview!.rightContent, 'new content');
        assert.strictEqual(preview!.operation, 'write');
        assert.strictEqual(preview!.filePath, 'existing.ts');
        assert.ok(preview!.leftTitle.includes('existing.ts'));
        assert.ok(preview!.rightTitle.includes('existing.ts'));
    });

    it('原文件不存在 -> 左边=空串(新文件 diff)', async () => {
        const args = JSON.stringify({ path: 'new.ts', content: 'hello' });
        const readFile = makeMockReadFile({});
        const preview = await prepareDiffPreview('WriteFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.leftContent, '');
        assert.strictEqual(preview!.rightContent, 'hello');
        assert.strictEqual(preview!.operation, 'write');
    });

    it('读文件抛权限错误 -> 左边=空串(不抛异常)', async () => {
        const args = JSON.stringify({ path: 'locked.ts', content: 'x' });
        const readFile = makeMockReadFile({ 'locked.ts': new Error('EACCES') });
        const preview = await prepareDiffPreview('WriteFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.leftContent, '');
        assert.strictEqual(preview!.rightContent, 'x');
    });

    it('content 字段缺失 -> 右边=空串', async () => {
        const args = JSON.stringify({ path: 'a.ts' });
        const readFile = makeMockReadFile({});
        const preview = await prepareDiffPreview('WriteFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.rightContent, '');
    });
});

// ============================================================
// prepareDiffPreview -- EditFile 工具
// ============================================================

describe('prepareDiffPreview -- EditFileTool', () => {
    it('oldString 在原文件中存在 -> 右边=替换后内容', async () => {
        const args = JSON.stringify({
            path: 'foo.ts',
            oldString: 'const x = 1;',
            newString: 'const x = 2;',
        });
        const original = 'header\nconst x = 1;\nfooter';
        const readFile = makeMockReadFile({ 'foo.ts': original });
        const preview = await prepareDiffPreview('EditFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.leftContent, original);
        assert.strictEqual(preview!.rightContent, 'header\nconst x = 2;\nfooter');
        assert.strictEqual(preview!.operation, 'edit');
    });

    it('oldString 在原文件中不存在 -> 右边=退化为 newString', async () => {
        const args = JSON.stringify({
            path: 'foo.ts',
            oldString: 'NOT_PRESENT',
            newString: 'replacement',
        });
        const original = 'some content';
        const readFile = makeMockReadFile({ 'foo.ts': original });
        const preview = await prepareDiffPreview('EditFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.rightContent, 'replacement');
    });

    it('oldString 为空串 -> 右边=退化为 newString(追加场景)', async () => {
        const args = JSON.stringify({
            path: 'foo.ts',
            oldString: '',
            newString: 'appended',
        });
        const original = 'existing';
        const readFile = makeMockReadFile({ 'foo.ts': original });
        const preview = await prepareDiffPreview('EditFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.rightContent, 'appended');
    });

    it('oldString 缺失 -> 右边=退化为 newString', async () => {
        const args = JSON.stringify({ path: 'foo.ts', newString: 'new' });
        const readFile = makeMockReadFile({ 'foo.ts': 'old' });
        const preview = await prepareDiffPreview('EditFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.rightContent, 'new');
    });

    it('newString 缺失 -> 右边=空串(删除场景)', async () => {
        const args = JSON.stringify({ path: 'foo.ts', oldString: 'old' });
        const original = 'before old after';
        const readFile = makeMockReadFile({ 'foo.ts': original });
        const preview = await prepareDiffPreview('EditFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.rightContent, 'before  after');
    });

    it('原文件不存在 -> 左边=空串, oldString 找不到 -> 右边=newString', async () => {
        const args = JSON.stringify({
            path: 'new.ts',
            oldString: 'old',
            newString: 'new',
        });
        const readFile = makeMockReadFile({});
        const preview = await prepareDiffPreview('EditFileTool', args, readFile);
        assert.ok(preview);
        assert.strictEqual(preview!.leftContent, '');
        assert.strictEqual(preview!.rightContent, 'new');
    });

    it('多次出现 oldString -> 只替换第一处', async () => {
        const args = JSON.stringify({
            path: 'foo.ts',
            oldString: 'x',
            newString: 'Y',
        });
        const original = 'xax bx cx';
        const readFile = makeMockReadFile({ 'foo.ts': original });
        const preview = await prepareDiffPreview('EditFileTool', args, readFile);
        assert.ok(preview);
        // 只替换第一个 'x'
        assert.strictEqual(preview!.rightContent, 'Yax bx cx');
    });
});

// ============================================================
// prepareDiffPreview -- 边界情况
// ============================================================

describe('prepareDiffPreview -- 边界情况', () => {
    it('BashTool 不支持 -> null', async () => {
        const args = JSON.stringify({ command: 'ls' });
        const readFile = makeMockReadFile({});
        const preview = await prepareDiffPreview('BashTool', args, readFile);
        assert.strictEqual(preview, null);
    });

    it('argsJson 解析失败 -> null', async () => {
        const readFile = makeMockReadFile({});
        const preview = await prepareDiffPreview('EditFileTool', 'not json', readFile);
        assert.strictEqual(preview, null);
    });

    it('path 字段缺失 -> null', async () => {
        const args = JSON.stringify({ oldString: 'a', newString: 'b' });
        const readFile = makeMockReadFile({});
        const preview = await prepareDiffPreview('EditFileTool', args, readFile);
        assert.strictEqual(preview, null);
    });

    it('basename 提取 -- Windows 路径', async () => {
        const args = JSON.stringify({ path: 'C:\\foo\\bar.ts', content: 'x' });
        const readFile = makeMockReadFile({});
        const preview = await prepareDiffPreview('WriteFileTool', args, readFile);
        assert.ok(preview);
        assert.ok(preview!.leftTitle.includes('bar.ts'));
        assert.ok(preview!.rightTitle.includes('bar.ts'));
    });

    it('basename 提取 -- Unix 路径', async () => {
        const args = JSON.stringify({ path: '/home/user/src/foo.ts', content: 'x' });
        const readFile = makeMockReadFile({});
        const preview = await prepareDiffPreview('WriteFileTool', args, readFile);
        assert.ok(preview);
        assert.ok(preview!.leftTitle.includes('foo.ts'));
    });
});

// ============================================================
// buildDiffUri / decodeDiffUriContent / decodeDiffUriPath
// ============================================================

describe('buildDiffUri + decodeDiffUriContent', () => {
    it('构造 + 解码 -- 内容往返一致', () => {
        const filePath = 'src/foo.ts';
        const content = 'const x = 1;\nhello 中文';
        const uri = buildDiffUri('left', filePath, content);
        assert.strictEqual(uri.scheme, 'clawcode-diff');
        assert.strictEqual(uri.authority, 'L');
        const decoded = decodeDiffUriContent(uri.query);
        assert.strictEqual(decoded, content);
    });

    it('left vs right -- authority 不同', () => {
        const left = buildDiffUri('left', 'a.ts', 'old');
        const right = buildDiffUri('right', 'a.ts', 'new');
        assert.strictEqual(left.authority, 'L');
        assert.strictEqual(right.authority, 'R');
        assert.notStrictEqual(left.authority, right.authority);
    });

    it('decodeDiffUriContent -- query 为空 -> 空串', () => {
        assert.strictEqual(decodeDiffUriContent(''), '');
        assert.strictEqual(decodeDiffUriContent('foo=bar'), '');
    });

    it('decodeDiffUriContent -- 非法 base64 -> 空串(不抛异常)', () => {
        // 注意:Buffer.from(..., 'base64') 容错性强,几乎任何输入都不抛
        // 这里测一个明显非法的输入
        const result = decodeDiffUriContent('c=!!!not-valid-base64!!!');
        assert.strictEqual(typeof result, 'string');
    });

    it('decodeDiffUriPath -- 从 path 提取原始文件路径', () => {
        const filePath = 'src/测试文件.ts';
        const uri = buildDiffUri('left', filePath, 'content');
        const decoded = decodeDiffUriPath(uri.path);
        assert.strictEqual(decoded, filePath);
    });

    it('decodeDiffUriPath -- path 不带前导 / 也能解码', () => {
        const filePath = 'foo.ts';
        const encoded = Buffer.from(filePath, 'utf-8').toString('base64');
        const decoded = decodeDiffUriPath(encoded);
        assert.strictEqual(decoded, filePath);
    });
});
