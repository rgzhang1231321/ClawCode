/**
 * 多 tab + 历史:ChatPanelManager 单元测试。
 *
 * 测目标:
 *   1. openNew() 创建新 ChatPanel,id 唯一
 *   2. count() 正确反映活跃 panel 数
 *   3. disposeAll() 并发调所有 panel.dispose
 *   4. panel dispose 后从 map 移除
 *   5. 多次 dispose 幂等
 *
 * 复用 chatPanel.test.ts 的 vscode mock + child_process mock。
 */

import { EventEmitter } from 'node:events';
import * as assert from 'node:assert';
import type { ResolvedCli } from '../src/chatPanel';
import type { ChatPanelManager as ChatPanelManagerT } from '../src/chatPanelManager';

class MockWebviewPanelMgr {
    public webview = {
        postMessage: (_msg: unknown) => Promise.resolve(true),
        onDidReceiveMessage: (_h: (msg: unknown) => void) => ({ dispose: () => { /* noop */ } }),
        asWebviewUri: (uri: { fsPath: string }) => ({ toString: () => `vscode-webview://${uri.fsPath}` }),
        cspSource: 'vscode-webview://test',
        options: {},
    };
    public viewColumn = 1;
    public active = true;
    public visible = true;
    public onDidDisposeEmitter = new EventEmitter();
    public onDidChangeViewStateEmitter = new EventEmitter();
    private _disposed = false;

    onDidDispose(handler: () => void): { dispose: () => void } {
        this.onDidDisposeEmitter.on('dispose', handler);
        return { dispose: () => this.onDidDisposeEmitter.off('dispose', handler) };
    }
    onDidChangeViewState(handler: (e: { webviewPanel: MockWebviewPanelMgr }) => void): { dispose: () => void } {
        this.onDidChangeViewStateEmitter.on('change', handler);
        return { dispose: () => this.onDidChangeViewStateEmitter.off('change', handler) };
    }
    reveal(): void { /* noop */ }
    fireDispose(): void {
        if (this._disposed) return;
        this._disposed = true;
        this.onDidDisposeEmitter.emit('dispose');
    }
    dispose(): void { this.fireDispose(); }
}

const vscodeMock = {
    Uri: {
        joinPath: (...parts: Array<{ fsPath: string }>) => ({ fsPath: parts.map((p) => p.fsPath).join('/') }),
    },
    window: {
        createWebviewPanel: () => new MockWebviewPanelMgr(),
    },
    ViewColumn: { Active: 1, Beside: 2 },
};

// 拦截 child_process.spawn 必须在 require chatPanelManager 之前
// (chatPanelManager -> chatPanel -> ClawCodeProcess 在模块加载时锁住 spawn 引用)
const childProcess = require('node:child_process');
const childMocks: Array<{ emitExit: (code: number | null, signal: NodeJS.Signals | null) => void }> = [];
childProcess.spawn = function () {
    const { EventEmitter } = require('node:events');
    const { PassThrough } = require('node:stream');
    const m = new EventEmitter() as EventEmitter & {
        stdout: typeof PassThrough.prototype;
        stderr: typeof PassThrough.prototype;
        stdin: typeof PassThrough.prototype;
        pid: number;
        exitCode: number | null;
        killed: boolean;
        kill: (signal?: NodeJS.Signals) => boolean;
        emitExit: (code: number | null, signal: NodeJS.Signals | null) => void;
    };
    m.stdout = new PassThrough();
    m.stderr = new PassThrough();
    m.stdin = new PassThrough();
    m.pid = 12345;
    m.exitCode = null;
    m.killed = false;
    m.kill = (signal: NodeJS.Signals = 'SIGTERM') => {
        m.killed = true;
        if (signal === 'SIGKILL') m.emitExit(1, 'SIGKILL');
        return true;
    };
    m.emitExit = (code: number | null, signal: NodeJS.Signals | null) => {
        m.exitCode = code;
        (m.stdout as unknown as { end: () => void }).end();
        (m.stderr as unknown as { end: () => void }).end();
        m.emit('exit', code, signal);
    };
    childMocks.push(m);
    return m;
};

// ============================================================
// Hook Module._resolveFilename 把 'vscode' 转到 'vscode-mock-mgr'。
// 必须放在 require('chatPanelManager') 之前,这样 chatPanel.ts 加载时
// 才会用我们的 mock,而不是 chatPanel.test.ts 的 'vscode-mock'。
//
// 注意:在 chatPanel.test.ts 里它也装了自己的 hook(转 'vscode-mock'),
// 它先加载。chatPanelManager.test.ts 后加载,这里 wrap 它的 hook,
// 形成 'vscode' -> 'vscode-mock-mgr' 的新链。chatPanel.test.ts
// 自己的测试也兼容(它只依赖 spawnFn,不依赖 webview 实例)。
// ============================================================
const Module = require('node:module');
const prevResolve = Module._resolveFilename;
Module._resolveFilename = function (request: string, ...rest: unknown[]) {
    if (request === 'vscode') return 'vscode-mock-mgr';
    return prevResolve.call(this, request, ...rest);
};

require.cache['vscode-mock-mgr'] = {
    id: 'vscode-mock-mgr',
    filename: 'vscode-mock-mgr',
    loaded: true,
    exports: vscodeMock,
} as unknown as NodeJS.Module;

// chatPanelManager import 放在 mock 设置后,保证 chatPanel.ts 加载时用 'vscode-mock-mgr'
//
// 关键:chatPanel.test.ts 先加载,它的 hook 在加载 chatPanel.ts 时把 vscode 绑到 'vscode-mock'。
// 这里必须清掉缓存再 re-require,才能让 chatPanel.ts 用我们新装的 hook('vscode-mock-mgr')。
const chatPanelPath = require.resolve('../src/chatPanel');
const chatPanelManagerPath = require.resolve('../src/chatPanelManager');
delete require.cache[chatPanelPath];
delete require.cache[chatPanelManagerPath];
const cpmModule: typeof import('../src/chatPanelManager') = require('../src/chatPanelManager');
const ChatPanelManagerCtor = cpmModule.ChatPanelManager;

// ============================================================
// 测试
// ============================================================

describe('ChatPanelManager -- 多 panel 管理', () => {
    let manager: ChatPanelManagerT | null = null;
    let outChannel: { lines: string[]; appendLine(s: string): void };

    beforeEach(() => {
        childMocks.length = 0;
        outChannel = {
            lines: [],
            appendLine(s: string) { this.lines.push(s); },
        };
    });

    afterEach(async () => {
        if (manager) {
            await manager.disposeAll();
            manager = null;
        }
        // 清理所有 mock 子进程
        for (const m of childMocks) {
            try { m.emitExit(0, null); } catch { /* swallow */ }
        }
        childMocks.length = 0;
    });

    function makeManager(): ChatPanelManagerT {
        return new ChatPanelManagerCtor(
            { fsPath: '/test' } as unknown as import('vscode').Uri,
            outChannel as unknown as import('vscode').OutputChannel,
            (): ResolvedCli => ({
                path: 'mock-clawcode',
                cwd: '/tmp',
                requestTimeoutMs: 5000,
                restartMaxAttempts: 3,
                env: { ...process.env },
                spawnFn: () => {
                    const { EventEmitter } = require('node:events');
                    const { PassThrough } = require('node:stream');
                    const m = new EventEmitter() as EventEmitter & {
                        stdout: typeof PassThrough.prototype;
                        stderr: typeof PassThrough.prototype;
                        stdin: typeof PassThrough.prototype;
                        pid: number;
                        exitCode: number | null;
                        killed: boolean;
                        kill: (signal?: NodeJS.Signals) => boolean;
                        emitExit: (code: number | null, signal: NodeJS.Signals | null) => void;
                    };
                    m.stdout = new PassThrough();
                    m.stderr = new PassThrough();
                    m.stdin = new PassThrough();
                    m.pid = 12345;
                    m.exitCode = null;
                    m.killed = false;
                    m.kill = (signal: NodeJS.Signals = 'SIGTERM') => {
                        m.killed = true;
                        if (signal === 'SIGKILL') m.emitExit(1, 'SIGKILL');
                        return true;
                    };
                    m.emitExit = (code: number | null, signal: NodeJS.Signals | null) => {
                        m.exitCode = code;
                        (m.stdout as unknown as { end: () => void }).end();
                        (m.stderr as unknown as { end: () => void }).end();
                        m.emit('exit', code, signal);
                    };
                    childMocks.push(m);
                    return m as unknown as import('node:child_process').ChildProcess;
                },
            }),
        );
    }

    it('openNew() 创建新 panel,初始 count=1', () => {
        manager = makeManager();
        assert.strictEqual(manager.count(), 0);
        manager.openNew();
        assert.strictEqual(manager.count(), 1);
    });

    it('多次 openNew() -> id 唯一 + count 累加', () => {
        manager = makeManager();
        const p1 = manager.openNew();
        const p2 = manager.openNew();
        const p3 = manager.openNew();
        assert.strictEqual(manager.count(), 3);
        // id 唯一
        const ids = new Set([p1.id, p2.id, p3.id]);
        assert.strictEqual(ids.size, 3, 'id 应唯一');
        // id 形如 panel-xxxxxx
        for (const id of ids) {
            assert.match(id, /^panel-[0-9a-f]{6}$/);
        }
    });

    it('list() 返回所有活跃 panel', () => {
        manager = makeManager();
        manager.openNew();
        manager.openNew();
        assert.strictEqual(manager.list().length, 2);
    });

    it('getActive() 返回最近 openNew 的 panel', () => {
        manager = makeManager();
        const p1 = manager.openNew();
        const p2 = manager.openNew();
        assert.strictEqual(manager.getActive(), p2);
        assert.notStrictEqual(manager.getActive(), p1);
    });

    it('panel dispose -> 从 map 移除 + activeId 转移', async () => {
        manager = makeManager();
        const p1 = manager.openNew();
        const p2 = manager.openNew();
        assert.strictEqual(manager.count(), 2);
        // dispose p2 -> count=1
        (p2.panel as unknown as { fireDispose: () => void }).fireDispose();
        await sleep(50);
        assert.strictEqual(manager.count(), 1, 'dispose 后 count 减 1');
        // active 转移到剩余 panel
        assert.strictEqual(manager.getActive(), p1, 'active 转到 p1');
    });

    it('disposeAll() 释放所有 panel', async () => {
        manager = makeManager();
        manager.openNew();
        manager.openNew();
        manager.openNew();
        assert.strictEqual(manager.count(), 3);
        await manager.disposeAll();
        assert.strictEqual(manager.count(), 0);
    });

    it('dispose() 幂等', async () => {
        manager = makeManager();
        manager.openNew();
        await manager.dispose();
        await manager.dispose(); // 第二次应 noop
    });

    it('disposed manager 再 openNew 抛错', async () => {
        manager = makeManager();
        await manager.dispose();
        assert.throws(() => manager!.openNew(), /disposed/);
    });
});

function sleep(ms: number): Promise<void> {
    return new Promise((resolve) => setTimeout(resolve, ms));
}
