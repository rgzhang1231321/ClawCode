/**
 * Phase 11 单元测试 -- wakeup_event 调度通知流程(方案 A:插件层用户决策)。
 *
 * 测试目标:
 *   1. CLI 推 wakeup_event NDJSON 行 -> ClawCodeProcess 解析 + 派发 wakeupEvent 事件
 *   2. 验证 wakeupEvent 事件载荷(prompt / sourceId / kind 三字段正确传递)
 *   3. 纯逻辑 truncateForNotification 截断行为(>100 字 + …;短 prompt 原样返回)
 *   4. isStreamEvent 谓词对 wakeup_event 返回 false(Phase 11 修正)
 *   5. wakeup_event 走 misc 之外的专用路径(不被当作普通流式事件转发)
 *
 * 不直接测 ChatViewProvider.handleWakeupEvent(它依赖 vscode.window API,
 * Node 环境不可用 -- 对齐 approvalFlow.test.ts 的策略)。被测的协议层逻辑 +
 * 纯函数在 Node 下完整覆盖;UI 弹窗 + 按钮回调由编译 + 后续 e2e 验证。
 */

import * as assert from 'node:assert';
import { ChildProcess } from 'node:child_process';
import { EventEmitter } from 'node:events';
import * as stream from 'node:stream';
import { ClawCodeProcess } from '../src/clawcodeProcess';
import {
    HelloAckEvent,
    PROTOCOL_VERSION,
    WakeupEvent,
    isStreamEvent,
} from '../src/protocol';
import { decodeEvent } from '../src/ndjsonCodec';
import {
    WAKEUP_NOTIFICATION_TIMEOUT_MS,
    truncateForNotification,
} from '../src/wakeupNotification';

// ============================================================
// Mock 工厂 -- 复用 clawcodeProcess.test.ts / approvalFlow.test.ts 的模式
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

    emitStdoutLine(line: string): void {
        this.stdout.push(line + '\n');
    }

    emitStderrLine(line: string): void {
        this.stderr.push(line + '\n');
    }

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

function asChildProcess(mock: MockChildProcess): ChildProcess {
    return mock as unknown as ChildProcess;
}

function makeTestOptions(mock: MockChildProcess) {
    return {
        executable: 'mock-clawcode',
        args: ['--ipc', 'stdio'],
        requestTimeoutMs: 5_000,
        maxRestartAttempts: 3,
        restartBackoffBaseMs: 10,
        shutdownTimeoutMs: 200,
        sigkillAfterMs: 100,
        spawnFn: () => asChildProcess(mock),
        logger: { appendLine: (_msg: string) => { /* swallow */ } },
    };
}

function makeHelloAck(): HelloAckEvent {
    return {
        type: 'hello_ack',
        protocolVersion: PROTOCOL_VERSION,
        cliVersion: '0.1.0-test',
        agentConfigSnapshot: {
            model: 'gpt-4o',
            endpoint: 'https://api.openai.com/v1',
            workspaceRoot: 'd:\\code\\ClawCode',
            mcpServers: [],
            skills: [],
            summarization: 'llm',
            maxTokenCompact: 8000,
            hasApiKey: true,
        },
    };
}

function makeWakeupEvent(kind: 'cron' | 'wakeup', sourceId: string, prompt: string): WakeupEvent {
    return { type: 'wakeup_event', prompt, sourceId, kind };
}

// ============================================================
// 测试用例
// ============================================================

describe('Phase 11 wakeup_event -- 协议层派发', () => {
    let mock: MockChildProcess;
    let proc: ClawCodeProcess;

    beforeEach(() => {
        mock = new MockChildProcess();
        proc = new ClawCodeProcess(makeTestOptions(mock));
    });

    afterEach(async () => {
        try { await proc.dispose(); } catch { /* swallow */ }
    });

    /** 辅助:完成握手,让 process 进入 ready 状态。 */
    async function handshake(): Promise<void> {
        const helloPromise = proc.send({
            id: 'hello-test',
            type: 'hello',
            protocolVersion: PROTOCOL_VERSION,
            clientVersion: '0.1.0-test',
            clientCapabilities: {},
        });
        await new Promise((r) => setImmediate(r));
        mock.emitStdoutLine(JSON.stringify(makeHelloAck()));
        await helloPromise;
    }

    it('CLI 推 wakeup_event(cron)-> wakeupEvent 事件正确派发', async () => {
        proc.start();
        await handshake();
        const wakeups: WakeupEvent[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        // 模拟 CLI 推 cron 触发的 wakeup_event
        const evt = makeWakeupEvent('cron', 'cron-a1b2c3', '每周一早 9 点拉一下上周末的 git log 摘要');
        mock.emitStdoutLine(JSON.stringify(evt));
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(wakeups.length, 1);
        assert.strictEqual(wakeups[0].type, 'wakeup_event');
        assert.strictEqual(wakeups[0].kind, 'cron');
        assert.strictEqual(wakeups[0].sourceId, 'cron-a1b2c3');
        assert.strictEqual(wakeups[0].prompt, '每周一早 9 点拉一下上周末的 git log 摘要');
    });

    it('CLI 推 wakeup_event(wakeup,5 分钟延迟)-> 字段正确', async () => {
        proc.start();
        await handshake();
        const wakeups: WakeupEvent[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        const evt = makeWakeupEvent('wakeup', 'wakeup-d4e5f6', '5 分钟后提醒我去看 PR #123');
        mock.emitStdoutLine(JSON.stringify(evt));
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(wakeups.length, 1);
        assert.strictEqual(wakeups[0].kind, 'wakeup');
        assert.strictEqual(wakeups[0].sourceId, 'wakeup-d4e5f6');
        assert.strictEqual(wakeups[0].prompt, '5 分钟后提醒我去看 PR #123');
    });

    it('wakeup_event 不走 misc 事件(misc 数量保持 0)', async () => {
        proc.start();
        await handshake();
        const miscEvents: unknown[] = [];
        proc.on('misc', (e) => miscEvents.push(e));
        const wakeups: WakeupEvent[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        mock.emitStdoutLine(JSON.stringify(makeWakeupEvent('cron', 'cron-x1', 'hello')));
        await new Promise((r) => setImmediate(r));
        // wakeup_event 应只走 wakeupEvent 通道,不混入 misc
        assert.strictEqual(miscEvents.length, 0);
        assert.strictEqual(wakeups.length, 1);
    });

    it('多个 wakeup_event 并发 -> 互不干扰(按 sourceId 区分)', async () => {
        proc.start();
        await handshake();
        const wakeups: WakeupEvent[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        // 模拟 CLI 连续推 3 个 wakeup_event(cron + wakeup + cron)
        mock.emitStdoutLine(JSON.stringify(makeWakeupEvent('cron', 'cron-aaa', '任务 1')));
        mock.emitStdoutLine(JSON.stringify(makeWakeupEvent('wakeup', 'wakeup-bbb', '任务 2')));
        mock.emitStdoutLine(JSON.stringify(makeWakeupEvent('cron', 'cron-ccc', '任务 3')));
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(wakeups.length, 3);
        assert.strictEqual(wakeups[0].sourceId, 'cron-aaa');
        assert.strictEqual(wakeups[1].sourceId, 'wakeup-bbb');
        assert.strictEqual(wakeups[2].sourceId, 'cron-ccc');
        // kind 顺序保留
        assert.deepStrictEqual(
            wakeups.map((w) => w.kind),
            ['cron', 'wakeup', 'cron'],
        );
    });

    it('wakeup_event 与 chunk 流并存 -- 互不影响派发', async () => {
        proc.start();
        await handshake();
        const wakeups: WakeupEvent[] = [];
        const chunks: unknown[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        proc.on('chunk', (c) => chunks.push(c));
        // 交替推 chunk + wakeup_event
        mock.emitStdoutLine(JSON.stringify({ type: 'chunk', kind: 'text', content: 'agent 输出' }));
        mock.emitStdoutLine(JSON.stringify(makeWakeupEvent('cron', 'cron-mid', '中途唤醒')));
        mock.emitStdoutLine(JSON.stringify({ type: 'chunk', kind: 'turn_complete' }));
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(chunks.length, 2);
        assert.strictEqual(wakeups.length, 1);
        assert.strictEqual(wakeups[0].sourceId, 'cron-mid');
    });
});

// ============================================================
// truncateForNotification 纯逻辑 -- 截断行为
// ============================================================

describe('Phase 11 truncateForNotification -- prompt 截断', () => {
    it('短 prompt(<=100)原样返回', () => {
        assert.strictEqual(truncateForNotification('hello'), 'hello');
        assert.strictEqual(truncateForNotification('a'.repeat(100)), 'a'.repeat(100));
    });

    it('空字符串原样返回', () => {
        assert.strictEqual(truncateForNotification(''), '');
    });

    it('长 prompt(>100)截断 + … 省略号', () => {
        const long = 'a'.repeat(150);
        const out = truncateForNotification(long);
        assert.strictEqual(out.length, 101); // 100 字符 + …
        assert.ok(out.endsWith('…'));
        assert.strictEqual(out.slice(0, 100), 'a'.repeat(100));
    });

    it('CJK prompt -- 按字符数(非字节)截断', () => {
        // 150 个 CJK 字符(每个 3 字节 UTF-8,共 450 字节)
        const long = '我'.repeat(150);
        const out = truncateForNotification(long);
        // 按字符数截断到 100 + …
        assert.strictEqual([...out].length, 101);
        assert.ok(out.endsWith('…'));
    });

    it('自定义 maxLen 参数', () => {
        // 默认 100;传入 50 时按 50 截断
        const long = 'b'.repeat(80);
        const out = truncateForNotification(long, 50);
        assert.strictEqual(out.length, 51);
        assert.ok(out.endsWith('…'));
    });

    it('恰好等于 maxLen 时不截断', () => {
        // 边界:100 字符正好不截断
        assert.strictEqual(truncateForNotification('c'.repeat(100), 100), 'c'.repeat(100));
        // 101 字符才截断
        const out = truncateForNotification('c'.repeat(101), 100);
        assert.strictEqual(out.length, 101);
        assert.ok(out.endsWith('…'));
    });
});

// ============================================================
// WAKEUP_NOTIFICATION_TIMEOUT_MS 常量
// ============================================================

describe('Phase 11 WAKEUP_NOTIFICATION_TIMEOUT_MS -- 30s 超时', () => {
    it('常量值为 30000ms(30 秒)', () => {
        assert.strictEqual(WAKEUP_NOTIFICATION_TIMEOUT_MS, 30_000);
    });
});

// ============================================================
// isStreamEvent 谓词 -- Phase 11 修正(wakeup_event 不再是流式事件)
// ============================================================

describe('Phase 11 isStreamEvent -- wakeup_event 排除', () => {
    it('wakeup_event 不再被视为流式事件', () => {
        const evt = decodeEvent(
            '{"type":"wakeup_event","prompt":"hi","sourceId":"cron-x","kind":"cron"}',
        );
        // Phase 11 修正前:wakeup_event 会被错误归为流式事件(type guard 漏掉)
        // Phase 11 修正后:明确排除,让插件走专用 handleWakeupEvent 路径
        assert.strictEqual(isStreamEvent(evt), false);
    });

    it('result 仍被排除', () => {
        const evt = decodeEvent('{"id":"r1","type":"result","ok":true}');
        assert.strictEqual(isStreamEvent(evt), false);
    });

    it('error 仍被排除', () => {
        const evt = decodeEvent('{"type":"error","code":"io_error","message":"x","fatal":false}');
        assert.strictEqual(isStreamEvent(evt), false);
    });

    it('chunk / trace / hello_ack 等仍被视为流式事件', () => {
        const chunk = decodeEvent('{"type":"chunk","kind":"text","content":"hi"}');
        const trace = decodeEvent('{"type":"trace","event":"session_started"}');
        const helloAck = decodeEvent(JSON.stringify({
            type: 'hello_ack',
            protocolVersion: 1,
            cliVersion: '0.1.0',
            agentConfigSnapshot: {
                model: 'gpt-4o',
                endpoint: '',
                workspaceRoot: '',
                mcpServers: [],
                skills: [],
                summarization: 'off',
                maxTokenCompact: null,
                hasApiKey: false,
            },
        }));
        assert.strictEqual(isStreamEvent(chunk), true);
        assert.strictEqual(isStreamEvent(trace), true);
        assert.strictEqual(isStreamEvent(helloAck), true);
    });

    it('sessions_listed / session_saved / checkpoint_written / compacted 仍被视为流式事件', () => {
        const sessions = decodeEvent('{"type":"sessions_listed","sessions":[]}');
        const saved = decodeEvent('{"type":"session_saved","sessionId":"s1"}');
        const checkpoint = decodeEvent('{"type":"checkpoint_written","path":"/tmp/c.json"}');
        const compacted = decodeEvent('{"type":"compacted","before":10,"after":5,"strategy":"llm"}');
        assert.strictEqual(isStreamEvent(sessions), true);
        assert.strictEqual(isStreamEvent(saved), true);
        assert.strictEqual(isStreamEvent(checkpoint), true);
        assert.strictEqual(isStreamEvent(compacted), true);
    });
});

// ============================================================
// wakeup_event 端到端 -- 从 CLI stdout 到 wakeupEvent 事件(对齐 docs §9 契约)
// ============================================================

describe('Phase 11 wakeup_event -- 端到端协议契约', () => {
    let mock: MockChildProcess;
    let proc: ClawCodeProcess;

    beforeEach(() => {
        mock = new MockChildProcess();
        proc = new ClawCodeProcess(makeTestOptions(mock));
    });

    afterEach(async () => {
        try { await proc.dispose(); } catch { /* swallow */ }
    });

    async function handshake(): Promise<void> {
        const helloPromise = proc.send({
            id: 'hello-e2e',
            type: 'hello',
            protocolVersion: PROTOCOL_VERSION,
            clientVersion: '0.1.0-test',
            clientCapabilities: {},
        });
        await new Promise((r) => setImmediate(r));
        mock.emitStdoutLine(JSON.stringify(makeHelloAck()));
        await helloPromise;
    }

    it('docs §4.10 示例 wire 1(cron 周一拉 git log)', async () => {
        proc.start();
        await handshake();
        const wakeups: WakeupEvent[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        // 直接用 docs §4.10 的示例 JSON 行
        mock.emitStdoutLine(
            '{"type":"wakeup_event","prompt":"每周一早 9 点拉一下上周末的 git log 摘要","sourceId":"cron-a1b2c3","kind":"cron"}',
        );
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(wakeups.length, 1);
        assert.strictEqual(wakeups[0].kind, 'cron');
        assert.strictEqual(wakeups[0].sourceId, 'cron-a1b2c3');
        assert.strictEqual(wakeups[0].prompt, '每周一早 9 点拉一下上周末的 git log 摘要');
    });

    it('docs §4.10 示例 wire 2(wakeup 5 分钟后)', async () => {
        proc.start();
        await handshake();
        const wakeups: WakeupEvent[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        mock.emitStdoutLine(
            '{"type":"wakeup_event","prompt":"5 分钟后提醒我去看 PR #123","sourceId":"wakeup-d4e5f6","kind":"wakeup"}',
        );
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(wakeups.length, 1);
        assert.strictEqual(wakeups[0].kind, 'wakeup');
        assert.strictEqual(wakeups[0].sourceId, 'wakeup-d4e5f6');
    });

    it('wakeup_event 不带 id 字段(fire-and-forget 语义,对齐 docs §9.2)', async () => {
        proc.start();
        await handshake();
        const wakeups: WakeupEvent[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        mock.emitStdoutLine(JSON.stringify(makeWakeupEvent('cron', 'cron-noid', '无 id 测试')));
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(wakeups.length, 1);
        // wakeup_event 字段:type/prompt/sourceId/kind -- 不应有 id
        assert.ok(!('id' in wakeups[0]), 'wakeup_event 不应带 id 字段');
    });

    it('wakeup_event 不触发 result / error 事件(纯单向通知)', async () => {
        proc.start();
        await handshake();
        const wakeups: WakeupEvent[] = [];
        const results: unknown[] = [];
        const errors: unknown[] = [];
        proc.on('wakeupEvent', (e: WakeupEvent) => wakeups.push(e));
        proc.on('result', (r) => results.push(r));
        proc.on('error', (e) => errors.push(e));
        mock.emitStdoutLine(JSON.stringify(makeWakeupEvent('wakeup', 'wakeup-pure', '单向通知')));
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(wakeups.length, 1);
        assert.strictEqual(results.length, 0);
        assert.strictEqual(errors.length, 0);
    });
});
