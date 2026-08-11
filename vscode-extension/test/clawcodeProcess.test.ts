/**
 * Phase 4 单元测试 -- ClawCodeProcess 进程封装。
 *
 * 用 mock child_process 模拟 CLI:
 *   - 注入 fake spawn 函数,返回 EventEmitter-based mock ChildProcess
 *   - 推送 NDJSON 行到 mock stdout,验证 ClawCodeProcess 解析 + 派发
 *   - 验证 send -> result 路径
 *   - 验证 chunk / error / state 事件
 *   - 验证 stdin 写入(读到 mock stdin)
 *   - 验证 stderr 不被当作协议解析
 *
 * 不测:
 *   - 真实 spawn(集成测试,Phase 4 不需要)
 *   - 指数退避真实计时(测试用同步路径,缩短 backoff)
 */

import * as assert from 'node:assert';
import { ChildProcess } from 'node:child_process';
import { EventEmitter } from 'node:events';
import * as stream from 'node:stream';
import { ClawCodeProcess, ProcessState } from '../src/clawcodeProcess';
import {
    ChunkEvent,
    HelloAckEvent,
    PROTOCOL_VERSION,
    SendRequest,
} from '../src/protocol';

// ============================================================
// Mock 工厂
// ============================================================

/** Mock ChildProcess:用 EventEmitter 模拟,stdin/stdout/stderr 都是 PassThrough。 */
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

    /** 模拟 CLI 写一行到 stdout。 */
    emitStdoutLine(line: string): void {
        this.stdout.push(line + '\n');
    }

    /** 模拟 CLI 写一行到 stderr。 */
    emitStderrLine(line: string): void {
        this.stderr.push(line + '\n');
    }

    /** 模拟 CLI 进程退出。 */
    emitExit(code: number | null, signal: NodeJS.Signals | null = null): void {
        this.exitCode = code;
        // 关闭 streams 让 readline 触发 'close'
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

/** 把 MockChildProcess 当 ChildProcess 用(spawnFn 返回值)。 */
function asChildProcess(mock: MockChildProcess): ChildProcess {
    // 用类型断言绕过 TS 类型检查 -- 我们只用到 stdout/stderr/stdin/on/kill
    return mock as unknown as ChildProcess;
}

/** 测试用的 process 构造选项,默认超时短(快测)。 */
function makeTestOptions(mock: MockChildProcess): ConstructorParameters<typeof ClawCodeProcess>[0] {
    return {
        executable: 'mock-clawcode',
        args: ['--ipc', 'stdio'],
        requestTimeoutMs: 5_000,
        maxRestartAttempts: 3,
        restartBackoffBaseMs: 10,       // 测试用短 backoff(避免 4s 等待)
        shutdownTimeoutMs: 200,
        sigkillAfterMs: 100,
        spawnFn: () => asChildProcess(mock),
        logger: { appendLine: (_msg: string) => { /* swallow */ } },
    };
}

// ============================================================
// 测试用例
// ============================================================

describe('ClawCodeProcess -- spawn + 协议层', () => {
    let mock: MockChildProcess;
    let proc: ClawCodeProcess;

    beforeEach(() => {
        mock = new MockChildProcess();
        proc = new ClawCodeProcess(makeTestOptions(mock));
    });

    afterEach(async () => {
        try { await proc.dispose(); } catch { /* swallow */ }
    });

    it('start() -> starting 状态', () => {
        proc.start();
        assert.strictEqual(proc.currentState, 'starting');
    });

    it('收到 hello_ack -> ready 状态 + helloAck 事件', async () => {
        const ackPromise = new Promise<HelloAckEvent>((resolve) => {
            proc.on('helloAck', resolve);
        });
        proc.start();
        // 模拟 CLI 回 hello_ack
        mock.emitStdoutLine(JSON.stringify({
            type: 'hello_ack',
            protocolVersion: PROTOCOL_VERSION,
            cliVersion: '0.1.0',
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
        }));
        const ack = await ackPromise;
        assert.strictEqual(ack.type, 'hello_ack');
        assert.strictEqual(ack.agentConfigSnapshot.model, 'gpt-4o');
        assert.strictEqual(proc.currentState, 'ready');
    });

    it('send(hello) -> 收到 hello_ack resolve', async () => {
        proc.start();
        const helloReq = {
            id: 'hello-1',
            type: 'hello' as const,
            protocolVersion: PROTOCOL_VERSION,
            clientVersion: '0.1.0-test',
            clientCapabilities: {},
        };
        const sendPromise = proc.send(helloReq);
        // 等 stdin 写入完成,模拟 CLI 回 hello_ack
        setImmediate(() => {
            mock.emitStdoutLine(JSON.stringify({
                type: 'hello_ack',
                protocolVersion: PROTOCOL_VERSION,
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
        });
        const result = await sendPromise;
        assert.strictEqual(result.ok, true);
        assert.strictEqual(proc.currentState, 'ready');
    });

    it('send(hello) 10s 超时 reject', async function () {
        this.timeout(15_000); // mocha 单测超时
        proc.start();
        const helloReq = {
            id: 'hello-timeout',
            type: 'hello' as const,
            protocolVersion: PROTOCOL_VERSION,
            clientVersion: '0.1.0-test',
            clientCapabilities: {},
        };
        // 不模拟 hello_ack -> send 内部 10s 超时
        try {
            await proc.send(helloReq);
            assert.fail('应该超时 reject');
        } catch (err) {
            assert.ok((err as Error).message.includes('hello handshake timed out'));
        }
    });

    it('send(hello) -- 进程多次崩溃 -> crashed 后 reject', async function () {
        this.timeout(5_000);
        // 用动态 mock 工厂 -- 每次 spawn 都新建 MockChildProcess,触发 exit 后能继续重启
        const mocks: MockChildProcess[] = [];
        const options: ConstructorParameters<typeof ClawCodeProcess>[0] = {
            executable: 'mock',
            args: ['--ipc', 'stdio'],
            requestTimeoutMs: 30_000,
            maxRestartAttempts: 3,
            restartBackoffBaseMs: 5,
            shutdownTimeoutMs: 100,
            sigkillAfterMs: 50,
            spawnFn: () => {
                const m = new MockChildProcess();
                mocks.push(m);
                return asChildProcess(m);
            },
            logger: { appendLine: (_msg: string) => { /* swallow */ } },
        };
        const proc = new ClawCodeProcess(options);
        proc.start();
        const helloReq = {
            id: 'hello-crash',
            type: 'hello' as const,
            protocolVersion: PROTOCOL_VERSION,
            clientVersion: '0.1.0-test',
            clientCapabilities: {},
        };
        const sendPromise = proc.send(helloReq);
        // 触发 4 次 exit(初始 + 3 次重启,对齐 §8.4 协议)
        //   每次新 spawn 后,立刻触发该 mock 的 exit
        const triggerExits = async () => {
            for (let i = 0; i < 4; i++) {
                await sleep(20);  // 等当前 mock 被 spawn
                const m = mocks[mocks.length - 1];
                if (m && m.exitCode === null) {
                    m.emitExit(1, null);
                }
            }
        };
        triggerExits().catch(() => { /* ignore */ });
        try {
            await sendPromise;
            assert.fail('应该 reject');
        } catch (err) {
            // crashed 后 sendHello 的 onCrash 触发 reject 'process_exited'
            const code = (err as { code?: string }).code;
            assert.ok(
                code === 'process_exited' || code === 'request_timeout',
                `code 应为 process_exited 或 request_timeout,实际 ${code}`,
            );
        }
        await proc.dispose();
    });

    it('hello 握手成功后 send -> result 路径', async () => {
        proc.start();
        // 先握手
        await handshake();
        // 发 send 请求
        const sendReq: SendRequest = {
            id: 'send-1',
            type: 'send',
            message: '你好',
        };
        const sendPromise = proc.send(sendReq);
        // 模拟 CLI 推 chunk text + result ok=true
        setImmediate(() => {
            mock.emitStdoutLine(JSON.stringify({ type: 'chunk', kind: 'text', content: '你好啊' }));
            mock.emitStdoutLine(JSON.stringify({ type: 'chunk', kind: 'turn_complete' }));
            mock.emitStdoutLine(JSON.stringify({ id: 'send-1', type: 'result', ok: true }));
        });
        const result = await sendPromise;
        assert.strictEqual(result.ok, true);
        assert.strictEqual(result.id, 'send-1');
    });

    it('chunk 事件正确派发', async () => {
        const chunks: ChunkEvent[] = [];
        proc.on('chunk', (c: ChunkEvent) => chunks.push(c));
        proc.start();
        await handshake();
        // 模拟 CLI 推多个 chunk
        mock.emitStdoutLine(JSON.stringify({ type: 'chunk', kind: 'text', content: 'a' }));
        mock.emitStdoutLine(JSON.stringify({ type: 'chunk', kind: 'text', content: 'b' }));
        mock.emitStdoutLine(JSON.stringify({ type: 'chunk', kind: 'reasoning', content: 'thinking...' }));
        mock.emitStdoutLine(JSON.stringify({ type: 'chunk', kind: 'usage', inputTokens: 10, outputTokens: 5, totalTokens: 15 }));
        // 等事件循环处理
        await new Promise((resolve) => setImmediate(resolve));
        assert.strictEqual(chunks.length, 4);
        assert.strictEqual(chunks[0].kind, 'text');
        assert.strictEqual(chunks[0].content, 'a');
        assert.strictEqual(chunks[1].content, 'b');
        assert.strictEqual(chunks[2].kind, 'reasoning');
        assert.strictEqual(chunks[3].kind, 'usage');
        assert.strictEqual(chunks[3].totalTokens, 15);
    });

    it('error 事件(fatal)正确派发', async () => {
        const errors: Array<{ code: string; message: string; fatal: boolean }> = [];
        proc.on('error', (e) => errors.push(e));
        proc.start();
        await handshake();
        mock.emitStdoutLine(JSON.stringify({
            type: 'error', code: 'io_error', message: 'stdin closed', fatal: true,
        }));
        await new Promise((resolve) => setImmediate(resolve));
        assert.strictEqual(errors.length, 1);
        assert.strictEqual(errors[0].code, 'io_error');
        assert.strictEqual(errors[0].fatal, true);
    });

    it('stderr 不被当作协议解析,只走 stderr 事件', async () => {
        const stderrLines: string[] = [];
        const parseErrors: unknown[] = [];
        proc.on('stderr', (line: string) => stderrLines.push(line));
        proc.on('parseError', (e: unknown) => parseErrors.push(e));
        proc.start();
        await handshake();
        // 推一行人类日志到 stderr(不是 JSON)
        mock.emitStderrLine('[14:32:01 INF] Agent initialized, model=gpt-4o');
        // 推一行 JSON 错误格式到 stderr -- 也不解析
        mock.emitStderrLine('{"type":"chunk","kind":"text","content":"fake"}');
        await new Promise((resolve) => setImmediate(resolve));
        assert.strictEqual(stderrLines.length, 2);
        assert.strictEqual(parseErrors.length, 0); // stderr 永不解析
    });

    it('坏 JSON 行 -> parseError 事件,不终止协议', async () => {
        const parseErrors: unknown[] = [];
        const chunks: ChunkEvent[] = [];
        proc.on('parseError', (e: unknown) => parseErrors.push(e));
        proc.on('chunk', (c: ChunkEvent) => chunks.push(c));
        proc.start();
        await handshake();
        // 推一行坏 JSON,然后推一行正常 chunk
        mock.emitStdoutLine('not valid json');
        mock.emitStdoutLine('{"type":"chunk","kind":"text","content":"after bad"}');
        await new Promise((resolve) => setImmediate(resolve));
        assert.strictEqual(parseErrors.length, 1);
        assert.strictEqual(chunks.length, 1);
        assert.strictEqual(chunks[0].content, 'after bad');
    });

    it('stdin 写入加锁 -- 两次 send 行不交错', async () => {
        const writtenLines: string[] = [];
        mock.stdin.on('data', (chunk: Buffer) => {
            writtenLines.push(...chunk.toString('utf8').split('\n').filter((l) => l.length > 0));
        });
        proc.start();
        await handshake();
        const req1: SendRequest = { id: 's1', type: 'send', message: 'one' };
        const req2: SendRequest = { id: 's2', type: 'send', message: 'two' };
        // 并发发起两个 send(虽然协议要求串行,但 send 本身应不交错写 stdin)
        const p1 = proc.send(req1).catch(() => { /* 不等 result,只测写 */ });
        const p2 = proc.send(req2).catch(() => { /* 不等 result,只测写 */ });
        await Promise.all([p1, p2]);
        // 等事件循环把 stdin flush
        await new Promise((resolve) => setImmediate(resolve));
        // 验证每条 send 对应一行(没交错)
        assert.ok(writtenLines.length >= 2);
        const req1Line = writtenLines.find((l) => l.includes('"s1"'));
        const req2Line = writtenLines.find((l) => l.includes('"s2"'));
        assert.ok(req1Line, '应有 s1 行');
        assert.ok(req2Line, '应有 s2 行');
        // 每行必须是完整 JSON(可解析)
        JSON.parse(req1Line!);
        JSON.parse(req2Line!);
    });

    it('dispose 后 send -> reject process_disposed', async () => {
        proc.start();
        await handshake();
        await proc.dispose();
        const req: SendRequest = { id: 'after-dispose', type: 'send', message: 'x' };
        try {
            await proc.send(req);
            assert.fail('应 reject');
        } catch (err) {
            assert.strictEqual((err as { code: string }).code, 'process_disposed');
        }
    });

    it('stateChanged 事件序列:starting -> ready', async () => {
        const states: ProcessState[] = [];
        proc.on('stateChanged', (s: ProcessState) => states.push(s));
        proc.start();
        await handshake();
        assert.ok(states.includes('starting'));
        assert.ok(states.includes('ready'));
    });

    // ============================================================
    // 辅助:跑握手
    // ============================================================
    async function handshake(): Promise<void> {
        const helloReq = {
            id: `hello-${Date.now()}`,
            type: 'hello' as const,
            protocolVersion: PROTOCOL_VERSION,
            clientVersion: '0.1.0-test',
            clientCapabilities: {},
        };
        const p = proc.send(helloReq);
        setImmediate(() => {
            mock.emitStdoutLine(JSON.stringify({
                type: 'hello_ack',
                protocolVersion: PROTOCOL_VERSION,
                cliVersion: '0.1.0',
                agentConfigSnapshot: {
                    model: 'gpt-4o',
                    endpoint: '',
                    workspaceRoot: '',
                    mcpServers: [],
                    skills: [],
                    summarization: 'off',
                    maxTokenCompact: null,
                    hasApiKey: true,
                },
            }));
        });
        await p;
    }
});

describe('ClawCodeProcess -- 崩溃恢复', () => {
    it('非主动退出 -> 指数退避重启(最多 maxRestartAttempts 次)', async function () {
        this.timeout(5_000);
        const mocks: MockChildProcess[] = [];
        let spawnCount = 0;
        const options: ConstructorParameters<typeof ClawCodeProcess>[0] = {
            executable: 'mock',
            args: ['--ipc', 'stdio'],
            requestTimeoutMs: 1_000,
            maxRestartAttempts: 3,
            restartBackoffBaseMs: 5,
            shutdownTimeoutMs: 100,
            sigkillAfterMs: 50,
            spawnFn: () => {
                spawnCount += 1;
                const m = new MockChildProcess();
                mocks.push(m);
                return asChildProcess(m);
            },
            logger: { appendLine: (_msg: string) => { /* swallow */ } },
        };
        const proc = new ClawCodeProcess(options);
        const states: ProcessState[] = [];
        proc.on('stateChanged', (s: ProcessState) => states.push(s));
        proc.start();
        // 触发 4 次 exit(初始 + 3 次重启 -- 对齐 §8.4 协议)
        //   每次 spawn 后,等 20ms 让 mock 就绪,然后触发 exit
        const triggerExits = async () => {
            for (let i = 0; i < 4; i++) {
                await sleep(30);
                const m = mocks[mocks.length - 1];
                if (m && m.exitCode === null) {
                    m.emitExit(1, null);
                }
            }
        };
        await triggerExits();
        await sleep(100);  // 等最后一次 restart attempt 完成
        // 3 次重启都失败 -> crashed
        assert.strictEqual(proc.currentState, 'crashed');
        assert.ok(states.includes('restarting'));
        assert.ok(states.includes('crashed'));
        assert.ok(spawnCount >= 4); // 1 initial + 3 restarts
        await proc.dispose();
    });

    it('主动 shutdown -> 不重启,直接 disposed', async () => {
        const mock = new MockChildProcess();
        const proc = new ClawCodeProcess(makeTestOptions(mock));
        const states: ProcessState[] = [];
        proc.on('stateChanged', (s: ProcessState) => states.push(s));
        proc.start();
        await sleep(10);
        // 主动 shutdown
        await proc.shutdown();
        // shutdown 后不重启(因为 state=shutting_down / disposed)
        assert.strictEqual(proc.currentState, 'disposed');
        assert.ok(states.includes('shutting_down'));
        await proc.dispose();
    });
});

// ============================================================
// 多 tab + 历史:sessions_listed 缓存 / getLastSessions / waitForProcessExit / kill
// ============================================================

describe('ClawCodeProcess -- sessions_listed 缓存(多 tab + 历史)', () => {
    let mock: MockChildProcess;
    let proc: ClawCodeProcess;

    beforeEach(() => {
        mock = new MockChildProcess();
        proc = new ClawCodeProcess(makeTestOptions(mock));
    });

    afterEach(async () => {
        try { await proc.dispose(); } catch { /* swallow */ }
    });

    it('初始 _lastSessions 是空数组', () => {
        assert.deepStrictEqual(proc.getLastSessions(), []);
    });

    it('收到 sessions_listed -> getLastSessions 返回正确数据', () => {
        proc.start();
        // 模拟 CLI 推 sessions_listed
        mock.emitStdoutLine(JSON.stringify({
            type: 'sessions_listed',
            sessions: [
                {
                    id: 'session-001',
                    name: 'phase 9 ipc work',
                    createdAt: '2026-07-20T10:00:00Z',
                    updatedAt: '2026-07-22T08:00:00Z',
                    model: 'gpt-4o',
                    sizeBytes: 4096,
                },
                {
                    id: 'session-002',
                    name: 'phase 11 scheduling',
                    createdAt: '2026-07-21T09:00:00Z',
                    updatedAt: '2026-07-22T07:00:00Z',
                    model: 'claude-sonnet-4.6',
                    sizeBytes: 8192,
                },
            ],
        }));
        const list = proc.getLastSessions();
        assert.strictEqual(list.length, 2);
        assert.strictEqual(list[0].id, 'session-001');
        assert.strictEqual(list[0].name, 'phase 9 ipc work');
        assert.strictEqual(list[1].model, 'claude-sonnet-4.6');
    });

    it('再次 list -> 覆盖前一次缓存', () => {
        proc.start();
        mock.emitStdoutLine(JSON.stringify({
            type: 'sessions_listed',
            sessions: [
                { id: 'old-1', name: 'old', createdAt: '2026-07-01T00:00:00Z', updatedAt: '2026-07-01T00:00:00Z', model: 'gpt-4o', sizeBytes: 1024 },
            ],
        }));
        assert.strictEqual(proc.getLastSessions().length, 1);
        mock.emitStdoutLine(JSON.stringify({
            type: 'sessions_listed',
            sessions: [
                { id: 'new-1', name: 'new', createdAt: '2026-07-22T00:00:00Z', updatedAt: '2026-07-22T00:00:00Z', model: 'gpt-4o', sizeBytes: 1024 },
                { id: 'new-2', name: 'newer', createdAt: '2026-07-22T00:00:00Z', updatedAt: '2026-07-22T00:00:00Z', model: 'gpt-4o', sizeBytes: 1024 },
            ],
        }));
        const list = proc.getLastSessions();
        assert.strictEqual(list.length, 2);
        assert.strictEqual(list[0].id, 'new-1');
    });

    it('getLastSessions 返回只读视图(防止外部误改)', () => {
        proc.start();
        mock.emitStdoutLine(JSON.stringify({
            type: 'sessions_listed',
            sessions: [
                { id: 'ro-1', name: 'readonly', createdAt: '2026-07-22T00:00:00Z', updatedAt: '2026-07-22T00:00:00Z', model: 'gpt-4o', sizeBytes: 1024 },
            ],
        }));
        const list = proc.getLastSessions();
        assert.strictEqual(list.length, 1);
        // readonly tuple 类型不允许 push(编译期保证,无需运行时验证)
    });
});

describe('ClawCodeProcess -- session_resumed 缓存(历史会话内容回填)', () => {
    let mock: MockChildProcess;
    let proc: ClawCodeProcess;

    beforeEach(() => {
        mock = new MockChildProcess();
        proc = new ClawCodeProcess(makeTestOptions(mock));
    });

    afterEach(async () => {
        try { await proc.dispose(); } catch { /* swallow */ }
    });

    it('初始 consumeLastResumedMessages 是空数组', () => {
        assert.deepStrictEqual(proc.consumeLastResumedMessages(), []);
    });

    it('收到 session_resumed -> consumeLastResumedMessages 返回正确数据', () => {
        proc.start();
        mock.emitStdoutLine(JSON.stringify({
            type: 'session_resumed',
            sessionId: 'session-001',
            messages: [
                { role: 'user', content: 'hello' },
                { role: 'assistant', content: 'hi there' },
                { role: 'tool', content: '[非文本内容]' },
            ],
        }));
        const msgs = proc.consumeLastResumedMessages();
        assert.strictEqual(msgs.length, 3);
        assert.strictEqual(msgs[0].role, 'user');
        assert.strictEqual(msgs[0].content, 'hello');
        assert.strictEqual(msgs[1].role, 'assistant');
        assert.strictEqual(msgs[2].role, 'tool');
    });

    it('consumeLastResumedMessages 消费后清空缓存(下次返回空)', () => {
        proc.start();
        mock.emitStdoutLine(JSON.stringify({
            type: 'session_resumed',
            sessionId: 'session-002',
            messages: [{ role: 'user', content: 'abc' }],
        }));
        const first = proc.consumeLastResumedMessages();
        assert.strictEqual(first.length, 1);
        // 第二次消费:空数组
        assert.deepStrictEqual(proc.consumeLastResumedMessages(), []);
    });

    it('多次 session_resumed -> 后者覆盖前者(仅保留最新)', () => {
        proc.start();
        mock.emitStdoutLine(JSON.stringify({
            type: 'session_resumed',
            sessionId: 'old',
            messages: [{ role: 'user', content: 'old' }],
        }));
        mock.emitStdoutLine(JSON.stringify({
            type: 'session_resumed',
            sessionId: 'new',
            messages: [
                { role: 'user', content: 'new-1' },
                { role: 'assistant', content: 'new-2' },
            ],
        }));
        const msgs = proc.consumeLastResumedMessages();
        assert.strictEqual(msgs.length, 2);
        assert.strictEqual(msgs[0].content, 'new-1');
        assert.strictEqual(msgs[1].content, 'new-2');
    });
});

describe('ClawCodeProcess -- waitForProcessExit / kill(多 tab 关闭路径)', () => {
    let mock: MockChildProcess;
    let proc: ClawCodeProcess;

    beforeEach(() => {
        mock = new MockChildProcess();
        proc = new ClawCodeProcess(makeTestOptions(mock));
    });

    afterEach(async () => {
        try { await proc.dispose(); } catch { /* swallow */ }
    });

    it('waitForProcessExit:进程已退 -> 立即 resolve', async () => {
        proc.start();
        await sleep(10);
        mock.emitExit(0, null);
        await sleep(10);
        // 已退出 -> waitForProcessExit 应该立即 resolve
        await Promise.race([
            proc.waitForProcessExit(),
            new Promise<never>((_, reject) => setTimeout(() => reject(new Error('timeout')), 200)),
        ]);
        // resolve 了没 reject,验证通过
    });

    it('waitForProcessExit:进程退出事件触发 -> resolve', async () => {
        proc.start();
        await sleep(10);
        const exitPromise = proc.waitForProcessExit();
        // 等 50ms 后触发 exit
        setTimeout(() => mock.emitExit(0, null), 30);
        await Promise.race([
            exitPromise,
            new Promise<never>((_, reject) => setTimeout(() => reject(new Error('timeout')), 500)),
        ]);
    });

    it('kill(SIGKILL) -> 进程被 kill', async () => {
        proc.start();
        await sleep(10);
        const result = proc.kill('SIGKILL');
        assert.strictEqual(result, true);
        // mock kill 在 SIGKILL 时会自动 emit exit
        await sleep(20);
        assert.ok(mock.killed);
    });

    it('kill -- 无子进程时返回 false', () => {
        // 未 start() -> child 为 null
        const result = proc.kill('SIGKILL');
        assert.strictEqual(result, false);
    });
});

function sleep(ms: number): Promise<void> {
    return new Promise((resolve) => setTimeout(resolve, ms));
}
