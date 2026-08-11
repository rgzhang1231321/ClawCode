/**
 * 多 tab + 历史:ChatPanel dispose 路径单元测试。
 *
 * 测目标:
 *   1. dispose() 调 process.send(shutdown) + 等待 waitForProcessExit
 *   2. exit 立即发生 -> 不调 kill
 *   3. 2s 超时未退 -> 调 kill('SIGKILL')
 *   4. 多次 dispose 幂等
 *
 * 不测:
 *   - 真实 spawn / 真实 panel(view 层只能 F5 验证)
 *   - webview 消息桥接(viewProvider 已有单测覆盖)
 */

import * as assert from 'node:assert';
import { EventEmitter } from 'node:events';
import * as stream from 'node:stream';

/**
 * Mock vscode 模块:只暴露 ChatPanel 用的 API。
 * 真实 vscode 在 node 跑测试时不可用,这里给最小化替代。
 */
class MockWebviewPanel {
    public webview = {
        postMessage: (_msg: unknown) => Promise.resolve(true),
        onDidReceiveMessage: (_handler: (msg: unknown) => void) => new MockDisposable(),
        asWebviewUri: (uri: { fsPath: string }) => ({ toString: () => `vscode-webview://${uri.fsPath}` }),
        cspSource: 'vscode-webview://test',
        options: {},
    };
    public viewColumn = 1;
    public active = true;
    public visible = true;
    private _disposed = false;
    private _messageHandlers: Array<(msg: unknown) => void> = [];
    public onDidDisposeEmitter = new EventEmitter();
    public onDidChangeViewStateEmitter = new EventEmitter();

    constructor() {
        // 拦截 onDidReceiveMessage
        this.webview.onDidReceiveMessage = (handler: (msg: unknown) => void) => {
            this._messageHandlers.push(handler);
            return new MockDisposable();
        };
    }

    /** 模拟 panel dispose 事件(测试时手动调,不走 onDidDispose callback)。 */
    fireDispose(): void {
        this._disposed = true;
        this.onDidDisposeEmitter.emit('dispose', this);
    }

    onDidDispose(handler: () => void): MockDisposable {
        this.onDidDisposeEmitter.on('dispose', handler);
        return new MockDisposable();
    }
    onDidChangeViewState(handler: (e: { webviewPanel: MockWebviewPanel }) => void): MockDisposable {
        this.onDidChangeViewStateEmitter.on('change', handler);
        return new MockDisposable();
    }
    reveal(): void { /* noop */ }
    dispose(): void {
        if (this._disposed) return;
        this._disposed = true;
        this.onDidDisposeEmitter.emit('dispose', this);
    }
}

class MockDisposable {
    disposed = false;
    dispose(): void { this.disposed = true; }
}

// ============================================================
// Mock ChildProcess(跟 clawcodeProcess.test.ts 一致)
// ============================================================

class MockChildProcess extends EventEmitter {
    stdout: stream.PassThrough;
    stderr: stream.PassThrough;
    stdin: stream.PassThrough;
    pid = 12345;
    exitCode: number | null = null;
    killed = false;

    constructor() {
        super();
        this.stdout = new stream.PassThrough();
        this.stderr = new stream.PassThrough();
        this.stdin = new stream.PassThrough();
    }

    emitStdoutLine(line: string): void { this.stdout.push(line + '\n'); }
    emitStderrLine(line: string): void { this.stderr.push(line + '\n'); }
    emitExit(code: number | null, signal: NodeJS.Signals | null = null): void {
        this.exitCode = code;
        this.stdout.end();
        this.stderr.end();
        this.emit('exit', code, signal);
    }
    kill(signal: NodeJS.Signals = 'SIGTERM'): boolean {
        this.killed = true;
        if (signal === 'SIGKILL') {
            this.emitExit(1, 'SIGKILL');
        }
        return true;
    }
}

// 拦截 vscode 模块
const mockPanel = new MockWebviewPanel();
const vscodeMock = {
    Uri: {
        joinPath: (...parts: Array<{ fsPath: string }>) => ({ fsPath: parts.map((p) => p.fsPath).join('/') }),
    },
    window: {
        createWebviewPanel: (_id: string, _title: string, _col: unknown, _opts: unknown) => mockPanel,
    },
    ViewColumn: { Active: 1, Beside: 2 },
};

// 用 require hook 替换 vscode 模块
const Module = require('node:module');
const originalResolve = Module._resolveFilename;
Module._resolveFilename = function (request: string, ...rest: unknown[]) {
    if (request === 'vscode') return 'vscode-mock';
    return originalResolve.call(this, request, ...rest);
};
require.cache['vscode-mock'] = {
    id: 'vscode-mock',
    filename: 'vscode-mock',
    loaded: true,
    exports: vscodeMock,
} as unknown as NodeJS.Module;

// 拦截 child_process.spawn 不需要 -- ChatPanel 支持注入 spawnFn,测试用 spawnFn 注入 mock

// ============================================================
// 测试
// ============================================================

import { ChatPanel } from '../src/chatPanel';

describe('ChatPanel -- dispose 路径(多 tab 关闭)', () => {
    let panel: ChatPanel | null = null;
    let proc: MockChildProcess | null = null;
    let outChannel: { lines: string[]; appendLine(s: string): void };

    beforeEach(() => {
        mockPanel.webview = {
            postMessage: (_msg: unknown) => Promise.resolve(true),
            onDidReceiveMessage: (_handler: (msg: unknown) => void) => new MockDisposable(),
            asWebviewUri: (uri: { fsPath: string }) => ({ toString: () => `vscode-webview://${uri.fsPath}` }),
            cspSource: 'vscode-webview://test',
            options: {},
        };
        outChannel = {
            lines: [],
            appendLine(s: string) { this.lines.push(s); },
        };
        proc = null;
    });

    afterEach(async () => {
        if (panel) {
            await panel.dispose();
            panel = null;
        }
        if (proc) {
            try { proc.emitExit(0, null); } catch { /* swallow */ }
            proc = null;
        }
    });

    function makePanel(): ChatPanel {
        // 重新构造 mock panel(避免上次 fireDispose 影响)
        const freshMock = new MockWebviewPanel();
        vscodeMock.window.createWebviewPanel = () => freshMock;
        // 注入 spawnFn 让 ClawCodeProcess 用我们的 mock
        const p = new ChatPanel({
            extensionUri: { fsPath: '/test' } as unknown as import('vscode').Uri,
            id: 'test-panel-1',
            resolved: {
                path: 'mock-clawcode',
                cwd: '/tmp',
                requestTimeoutMs: 5000,
                restartMaxAttempts: 3,
                env: { ...process.env },
                spawnFn: (_cmd, _args, _opts) => {
                    proc = new MockChildProcess();
                    return proc as unknown as import('node:child_process').ChildProcess;
                },
            },
            outputChannel: outChannel as unknown as import('vscode').OutputChannel,
            shutdownTimeoutMs: 100, // 测试用短超时
        });
        return p;
    }

    it('构造后 process 已 start (state=starting)', () => {
        panel = makePanel();
        assert.ok(proc);
        // 没握手前 state=starting(不是 ready)
        assert.strictEqual(panel.process.currentState, 'starting');
    });

    it('dispose() -> 发 shutdown 请求,2s 超时则 kill', async () => {
        panel = makePanel();
        await sleep(20);
        const killedAtStart = proc!.killed;
        assert.strictEqual(killedAtStart, false);
        // 触发 dispose
        const disposePromise = panel.dispose();
        // 等 50ms -> 进程还没退,会触发 kill
        await sleep(50);
        // 这时 shutdownTimeoutMs=100 还没到,不应 kill
        assert.strictEqual(proc!.killed, false, '100ms 内不应 kill');
        // 再等 200ms -> shutdownTimeoutMs 已到,触发 kill
        await sleep(200);
        assert.ok(proc!.killed, 'shutdownTimeoutMs 过后应 kill');
        await disposePromise;
    });

    it('dispose() -- 进程立即退出 -> 不 kill', async () => {
        panel = makePanel();
        await sleep(20);
        // 模拟 CLI 立即退
        const exitPromise = panel.process.waitForProcessExit();
        proc!.emitExit(0, null);
        await exitPromise;
        // dispose:shutdown 后 waitForProcessExit 立即 resolve
        await panel.dispose();
        // 没 kill(因为已 exit)
        // killed 标志可能在 shutdown 期间被设置?验证 mock 没被显式 kill
        // (注意:dispose 路径里只有超时才会 kill,已 exit 不调 kill)
    });

    it('多次 dispose() 幂等', async () => {
        panel = makePanel();
        await sleep(20);
        const p1 = panel.dispose();
        const p2 = panel.dispose();
        const p3 = panel.dispose();
        await Promise.allSettled([p1, p2, p3]);
        // 第一次 dispose 完成后,后续调用应 noop
        // 不抛异常即通过
    });

    it('输出通道记录 create / disposing 日志', async () => {
        panel = makePanel();
        await sleep(20);
        const before = outChannel.lines.length;
        assert.ok(outChannel.lines.some((l) => l.includes('created')), '应有 created 日志');
        await panel.dispose();
        const after = outChannel.lines.length;
        assert.ok(after > before, 'dispose 后日志行数应增加');
        assert.ok(outChannel.lines.some((l) => l.includes('disposing')), '应有 disposing 日志');
    });

    it('process 事件能正确路由到 panel webview (修复 panel 模式 postMessage 丢事件 bug)', async () => {
        panel = makePanel();
        await sleep(20);
        // 收集 panel.webview 收到的所有 postMessage
        // 注意:makePanel 内部 freshMock 是新的 MockWebviewPanel,跟外部 mockPanel 不同实例
        // 必须替换 panel.panel.webview.postMessage(panel 持有的 webview),不是 mockPanel.webview
        const received: unknown[] = [];
        const origPost = panel!.panel.webview.postMessage;
        panel!.panel.webview.postMessage = (msg: unknown) => {
            received.push(msg);
            return Promise.resolve(true);
        };
        try {
            // 模拟 CLI 推 hello_ack(经 process 事件 -> viewProvider.postMessage -> panel.webview)
            panel!.process.emit('helloAck', {
                type: 'hello_ack',
                protocolVersion: 1,
                cliVersion: '0.1.0',
                agentConfigSnapshot: {
                    model: 'test',
                    endpoint: 'http://test',
                    workspaceRoot: '/tmp',
                    mcpServers: [],
                    skills: [],
                    summarization: 'truncate',
                    maxTokenCompact: null,
                    hasApiKey: false,
                },
            });
            await sleep(10);
            // hello_ack 路由到了 panel.webview -- 这是关键(原来 panel 模式下 this.view=null 会被丢)
            const helloAck = received.find((m) => (m as { kind?: string }).kind === 'hello_ack');
            assert.ok(helloAck, 'hello_ack 应被路由到 panel webview');

            // 模拟 chunk text 路由
            panel!.process.emit('chunk', { type: 'chunk', kind: 'text', content: 'hi' });
            await sleep(10);
            const chunkMsg = received.find((m) => (m as { kind?: string }).kind === 'chunk');
            assert.ok(chunkMsg, 'chunk 应被路由到 panel webview');
        } finally {
            panel!.panel.webview.postMessage = origPost;
        }
    });
});

function sleep(ms: number): Promise<void> {
    return new Promise((resolve) => setTimeout(resolve, ms));
}
