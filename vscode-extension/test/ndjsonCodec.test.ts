/**
 * Phase 4 单元测试 -- NDJSON 编解码 + id-based promise matching。
 *
 * 用 mocha 跑(纯 Node,不需要 VSCode 实例)。
 * 不依赖 @vscode/test-electron -- 那是 e2e 测试,Phase 4 这里只测协议层。
 */

import * as assert from 'node:assert';
import {
    decodeEvent,
    decodeStream,
    encodeRequest,
    isAckEvent,
    isKnownEventType,
    isKnownRequestType,
    nextRequestId,
    ProtocolParseError,
    RequestMatcher,
    RequestTimeoutError,
    splitLines,
    withId,
} from '../src/ndjsonCodec';
import {
    ChunkEvent,
    HelloRequest,
    HelloAckEvent,
    PROTOCOL_VERSION,
    ResultEvent,
    SendRequest,
} from '../src/protocol';

describe('splitLines', () => {
    it('单行不带换行 -> 余量', () => {
        const { lines, rest } = splitLines('', '{"a":1}');
        assert.deepStrictEqual(lines, []);
        assert.strictEqual(rest, '{"a":1}');
    });

    it('单行带换行 -> 完整行 + 空余量', () => {
        const { lines, rest } = splitLines('', '{"a":1}\n');
        assert.deepStrictEqual(lines, ['{"a":1}']);
        assert.strictEqual(rest, '');
    });

    it('多行 -> 完整行数组 + 余量(最后不完整部分)', () => {
        const { lines, rest } = splitLines('', '{"a":1}\n{"b":2}\n{"c":');
        assert.deepStrictEqual(lines, ['{"a":1}', '{"b":2}']);
        assert.strictEqual(rest, '{"c":');
    });

    it('跨 chunk 续行 -- 余量 + 新 chunk 拼接', () => {
        let buf = '';
        const r1 = splitLines(buf, '{"a":1}\n{"b":');
        buf = r1.rest;
        const r2 = splitLines(buf, '2}\n{"c":3}\n');
        assert.deepStrictEqual(r1.lines, ['{"a":1}']);
        assert.deepStrictEqual(r2.lines, ['{"b":2}', '{"c":3}']);
        assert.strictEqual(r2.rest, '');
    });

    it('空行忽略(协议容错)', () => {
        const { lines } = splitLines('', '\n\n{"a":1}\n\n');
        assert.deepStrictEqual(lines, ['{"a":1}']);
    });

    it('CRLF 行尾被切后留 \\r 在行尾 -- 协议要求 \\n,这里只切 \\n', () => {
        // 注:协议要求 LF 不用 CRLF。若 CLI 误发 CRLF,splitLines 会保留 \r。
        //   decodeEvent 时 JSON.parse 容忍尾随 \r? 不容忍 -- 会抛 bad JSON。
        //   这正是协议约束 "禁止 CRLF" 的原因。
        const { lines } = splitLines('', '{"a":1}\r\n{"b":2}\r\n');
        assert.deepStrictEqual(lines, ['{"a":1}\r', '{"b":2}\r']);
    });
});

describe('encodeRequest', () => {
    it('输出 JSON + LF 行尾', () => {
        const req: SendRequest = { id: 'r1', type: 'send', message: 'hi' };
        const out = encodeRequest(req);
        assert.ok(out.endsWith('\n'), '应以 \\n 结尾');
        assert.ok(!out.endsWith('\r\n'), '不应以 CRLF 结尾');
        const parsed = JSON.parse(out);
        assert.strictEqual(parsed.id, 'r1');
        assert.strictEqual(parsed.type, 'send');
        assert.strictEqual(parsed.message, 'hi');
    });

    it('紧凑输出(不缩进)', () => {
        const req: HelloRequest = {
            id: 'r2', type: 'hello',
            protocolVersion: PROTOCOL_VERSION,
            clientVersion: '0.1.0',
            clientCapabilities: {},
        };
        const out = encodeRequest(req);
        assert.ok(!out.includes('  '), '不应有缩进');
        assert.strictEqual(out.split('\n').length, 2); // 一行 JSON + 一个空字符串(因为末尾 \n)
    });

    it('CJK 字符不被转义为 \\uXXXX', () => {
        const req: SendRequest = { id: 'r3', type: 'send', message: '你好' };
        const out = encodeRequest(req);
        assert.ok(out.includes('你好'), '应保留 CJK 字符');
        assert.ok(!out.includes('\\u4f60'), '不应转义为 \\uXXXX');
    });
});

describe('decodeEvent', () => {
    it('解析 hello_ack', () => {
        const json = JSON.stringify({
            type: 'hello_ack',
            protocolVersion: 1,
            cliVersion: '0.1.0',
            agentConfigSnapshot: {
                model: 'gpt-4o',
                endpoint: 'https://api.openai.com/v1',
                workspaceRoot: 'd:\\code\\ClawCode',
                mcpServers: ['filesystem'],
                skills: [],
                summarization: 'llm',
                maxTokenCompact: 8000,
                hasApiKey: true,
            },
        });
        const evt = decodeEvent(json) as HelloAckEvent;
        assert.strictEqual(evt.type, 'hello_ack');
        assert.strictEqual(evt.protocolVersion, 1);
        assert.strictEqual(evt.agentConfigSnapshot.model, 'gpt-4o');
        assert.strictEqual(evt.agentConfigSnapshot.hasApiKey, true);
    });

    it('解析 chunk text', () => {
        const evt = decodeEvent('{"type":"chunk","kind":"text","content":"hello"}') as ChunkEvent;
        assert.strictEqual(evt.type, 'chunk');
        assert.strictEqual(evt.kind, 'text');
        assert.strictEqual(evt.content, 'hello');
    });

    it('解析 chunk usage', () => {
        const evt = decodeEvent('{"type":"chunk","kind":"usage","inputTokens":120,"outputTokens":35,"totalTokens":155}') as ChunkEvent;
        assert.strictEqual(evt.kind, 'usage');
        assert.strictEqual(evt.inputTokens, 120);
        assert.strictEqual(evt.totalTokens, 155);
    });

    it('解析 chunk tool_call', () => {
        const evt = decodeEvent('{"type":"chunk","kind":"tool_call","toolName":"BashTool","argumentsJson":"{\\"command\\":\\"git status\\"}"}') as ChunkEvent;
        assert.strictEqual(evt.kind, 'tool_call');
        assert.strictEqual(evt.toolName, 'BashTool');
        assert.ok(evt.argumentsJson!.includes('git status'));
    });

    it('解析 chunk turn_complete(无额外字段)', () => {
        const evt = decodeEvent('{"type":"chunk","kind":"turn_complete"}') as ChunkEvent;
        assert.strictEqual(evt.kind, 'turn_complete');
        assert.strictEqual(evt.content, undefined);
    });

    it('解析 chunk input_request(全字段)', () => {
        const evt = decodeEvent('{"type":"chunk","kind":"input_request","requestId":"af-1","toolName":"BashTool","argsJson":"{}","promptText":null,"options":["approve","deny","always_approve_tool","always_approve_tool_with_args"]}') as ChunkEvent;
        assert.strictEqual(evt.kind, 'input_request');
        assert.strictEqual(evt.requestId, 'af-1');
        assert.strictEqual(evt.options!.length, 4);
    });

    it('解析 result ok=true', () => {
        const evt = decodeEvent('{"id":"r1","type":"result","ok":true}') as ResultEvent;
        assert.strictEqual(evt.type, 'result');
        assert.strictEqual(evt.id, 'r1');
        assert.strictEqual(evt.ok, true);
        assert.strictEqual(evt.error, undefined);
    });

    it('解析 result ok=false + error', () => {
        const evt = decodeEvent('{"id":"r2","type":"result","ok":false,"error":{"code":"agent_error","message":"oops","fatal":false}}') as ResultEvent;
        assert.strictEqual(evt.ok, false);
        assert.strictEqual(evt.error!.code, 'agent_error');
        assert.strictEqual(evt.error!.fatal, false);
    });

    it('解析 error 事件(无 id)', () => {
        const evt = decodeEvent('{"type":"error","code":"io_error","message":"stdin closed","fatal":true}');
        assert.strictEqual(evt.type, 'error');
        assert.strictEqual((evt as { code: string }).code, 'io_error');
        assert.strictEqual((evt as { fatal: boolean }).fatal, true);
    });

    it('解析 trace session_started', () => {
        const evt = decodeEvent('{"type":"trace","event":"session_started","agentId":"a1","sessionId":"s1"}');
        assert.strictEqual(evt.type, 'trace');
        assert.strictEqual((evt as { event: string }).event, 'session_started');
        assert.strictEqual((evt as { agentId: string }).agentId, 'a1');
    });

    it('解析 sessions_listed', () => {
        const evt = decodeEvent('{"type":"sessions_listed","sessions":[{"id":"s1","name":"n","createdAt":"2026-07-15T08:30:00Z","updatedAt":"2026-07-15T09:12:34Z","model":"gpt-4o","sizeBytes":45678}]}');
        assert.strictEqual(evt.type, 'sessions_listed');
        const sessions = (evt as { sessions: unknown[] }).sessions;
        assert.strictEqual(sessions.length, 1);
    });

    it('解析 wakeup_event(全字段)', () => {
        const evt = decodeEvent('{"type":"wakeup_event","prompt":"每周一早 9 点拉一下上周末的 git log 摘要","sourceId":"cron-a1b2c3","kind":"cron"}');
        assert.strictEqual(evt.type, 'wakeup_event');
        const w = evt as { prompt: string; sourceId: string; kind: string };
        assert.strictEqual(w.prompt, '每周一早 9 点拉一下上周末的 git log 摘要');
        assert.strictEqual(w.sourceId, 'cron-a1b2c3');
        assert.strictEqual(w.kind, 'cron');
    });

    it('坏 JSON -> ProtocolParseError', () => {
        assert.throws(() => decodeEvent('{not json'), ProtocolParseError);
    });

    it('未知 type -> ProtocolParseError', () => {
        assert.throws(() => decodeEvent('{"type":"made_up"}'), ProtocolParseError);
    });

    it('顶层非对象 -> ProtocolParseError', () => {
        assert.throws(() => decodeEvent('"just a string"'), ProtocolParseError);
        assert.throws(() => decodeEvent('123'), ProtocolParseError);
        assert.throws(() => decodeEvent('null'), ProtocolParseError);
    });
});

describe('decodeStream', () => {
    it('多行 -> 多事件,坏行跳过', () => {
        const text = [
            '{"type":"chunk","kind":"text","content":"a"}',
            '{"type":"bad"}',                          // 坏行:未知 type
            'not json',                                // 坏行:JSON parse 失败
            '{"type":"chunk","kind":"text","content":"b"}',
        ].join('\n');
        const errors: ProtocolParseError[] = [];
        const events = decodeStream(text, (e) => errors.push(e));
        assert.strictEqual(events.length, 2);
        assert.strictEqual((events[0] as ChunkEvent).content, 'a');
        assert.strictEqual((events[1] as ChunkEvent).content, 'b');
        assert.strictEqual(errors.length, 2);
    });
});

describe('isAckEvent / isKnownEventType / isKnownRequestType', () => {
    it('isAckEvent: 只 result + 有 id 返回 true', () => {
        const result = decodeEvent('{"id":"r1","type":"result","ok":true}');
        assert.strictEqual(isAckEvent(result), true);
        const chunk = decodeEvent('{"type":"chunk","kind":"text","content":"x"}');
        assert.strictEqual(isAckEvent(chunk), false);
    });

    it('isKnownEventType: 10 个已知 + 未知', () => {
        for (const t of ['hello_ack', 'chunk', 'trace', 'session_saved', 'sessions_listed', 'checkpoint_written', 'compacted', 'result', 'error', 'wakeup_event']) {
            assert.ok(isKnownEventType(t), `应识别 ${t}`);
        }
        assert.ok(!isKnownEventType('made_up'));
        assert.ok(!isKnownEventType(123));
    });

    it('isKnownRequestType: 11 个已知 + 未知', () => {
        for (const t of ['hello', 'send', 'cancel', 'reset', 'approve', 'save', 'resume', 'list_sessions', 'checkpoint', 'compact', 'shutdown']) {
            assert.ok(isKnownRequestType(t), `应识别 ${t}`);
        }
        assert.ok(!isKnownRequestType('made_up'));
    });
});

describe('nextRequestId / withId', () => {
    it('nextRequestId: 唯一 + 带前缀', () => {
        const a = nextRequestId();
        const b = nextRequestId();
        assert.notStrictEqual(a, b);
        assert.ok(a.startsWith('req-'));
        assert.ok(b.startsWith('req-'));
    });

    it('withId: 注入 id 不改原对象', () => {
        const original = { type: 'send' as const, message: 'hi' };
        const withIdObj = withId<SendRequest>(original, 'r1');
        assert.strictEqual(withIdObj.id, 'r1');
        assert.strictEqual((original as { id?: string }).id, undefined); // 原 object 不变
    });
});

describe('RequestMatcher', () => {
    it('register -> routeResult(ok=true) -> resolve', async () => {
        const m = new RequestMatcher(60_000, 0); // 关闭 sweeper
        const p = m.register<ResultEvent>('r1');
        const routed = m.routeResult({ type: 'result', id: 'r1', ok: true });
        assert.strictEqual(routed, true);
        const result = await p;
        assert.strictEqual(result.ok, true);
    });

    it('register -> routeResult(ok=false) -> reject with code/fatal', async () => {
        const m = new RequestMatcher(60_000, 0);
        const p = m.register<ResultEvent>('r2');
        m.routeResult({
            type: 'result', id: 'r2', ok: false,
            error: { code: 'agent_error', message: 'oops', fatal: false },
        });
        try {
            await p;
            assert.fail('应该 reject');
        } catch (err) {
            assert.strictEqual((err as { code: string }).code, 'agent_error');
            assert.strictEqual((err as { fatal: boolean }).fatal, false);
            assert.strictEqual((err as Error).message, 'oops');
        }
    });

    it('未注册 id -> routeResult 返回 false', () => {
        const m = new RequestMatcher(60_000, 0);
        const routed = m.routeResult({ type: 'result', id: 'unknown', ok: true });
        assert.strictEqual(routed, false);
    });

    it('超时 -> reject RequestTimeoutError', async () => {
        const m = new RequestMatcher(50, 0); // 50ms 超时
        const p = m.register<ResultEvent>('r3');
        try {
            await p;
            assert.fail('应该 timeout');
        } catch (err) {
            assert.ok(err instanceof RequestTimeoutError);
            assert.strictEqual((err as { code: string }).code, 'request_timeout');
        }
    });

    it('cancel -> reject canceled error', async () => {
        const m = new RequestMatcher(60_000, 0);
        const p = m.register<ResultEvent>('r4');
        const ok = m.cancel('r4', 'canceled', 'user canceled', false);
        assert.strictEqual(ok, true);
        try {
            await p;
            assert.fail('应该 reject');
        } catch (err) {
            assert.strictEqual((err as { code: string }).code, 'canceled');
        }
    });

    it('cancel 未注册 id -> 返回 false', () => {
        const m = new RequestMatcher(60_000, 0);
        assert.strictEqual(m.cancel('unknown'), false);
    });

    it('disposeAll -> reject 所有 pending', async () => {
        const m = new RequestMatcher(60_000, 0);
        const p1 = m.register<ResultEvent>('a');
        const p2 = m.register<ResultEvent>('b');
        const count = m.disposeAll('process_exited', 'CLI exited');
        assert.strictEqual(count, 2);
        assert.strictEqual(m.pendingCount, 0);
        for (const p of [p1, p2]) {
            try {
                await p;
                assert.fail('应 reject');
            } catch (err) {
                assert.strictEqual((err as { code: string }).code, 'process_exited');
                assert.strictEqual((err as { fatal: boolean }).fatal, true);
            }
        }
    });

    it('pendingCount 反映当前未决数', () => {
        const m = new RequestMatcher(60_000, 0);
        assert.strictEqual(m.pendingCount, 0);
        m.register<ResultEvent>('a');
        assert.strictEqual(m.pendingCount, 1);
        m.register<ResultEvent>('b');
        assert.strictEqual(m.pendingCount, 2);
        m.routeResult({ type: 'result', id: 'a', ok: true });
        assert.strictEqual(m.pendingCount, 1);
    });
});
