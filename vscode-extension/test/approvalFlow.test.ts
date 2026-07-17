/**
 * Phase 5 单元测试 -- 完整审批流程(端到端协议层)。
 *
 * 测试目标:
 *   1. CLI 推 input_request chunk -> ClawCodeProcess 派发 chunk 事件
 *   2. 测试代码模拟 chatViewProvider 的核心逻辑:
 *      - 用 extractApprovalCardData 提取卡片数据
 *      - 用 buildApprovePayload 构造 ApproveRequest
 *      - 通过 process.send(approveReq) 发给 CLI
 *   3. 验证 stdin 收到的 NDJSON 行格式正确(对齐 §3.5)
 *   4. 模拟 CLI 推 result(ok=true)-> process.send 的 Promise resolve
 *   5. 验证 deny 路径 + always 路径的 decision/scope 正确
 *
 * 不直接测 ChatViewProvider 类(它依赖 vscode API,Node 环境不可用)。
 * 测试的是审批流程的协议层逻辑,UI 渲染由 chat.js 单独负责(浏览器侧)。
 */

import * as assert from 'node:assert';
import { ChildProcess } from 'node:child_process';
import { EventEmitter } from 'node:events';
import * as stream from 'node:stream';
import { ClawCodeProcess } from '../src/clawcodeProcess';
import {
    ApproveDecision,
    ApproveRequest,
    ChunkEvent,
    HelloAckEvent,
    PROTOCOL_VERSION,
} from '../src/protocol';
import { encodeRequest, nextRequestId } from '../src/ndjsonCodec';
import {
    ApprovalCardData,
    UiDecision,
    buildApprovePayload,
    extractApprovalCardData,
} from '../src/approvalTypes';
import { prepareDiffPreview } from '../src/diffPreview';

// ============================================================
// Mock 工厂 -- 复用 clawcodeProcess.test.ts 的模式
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

/** 同步等待 stdin 写入完成,读出 approve 请求行(跳过 hello 等其他请求)。 */
function readApproveLineFromStdin(mock: MockChildProcess, timeoutMs = 2_000): Promise<string> {
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
            mock.stdin.removeListener('data', onData);
            reject(new Error(`timeout waiting for approve line on stdin`));
        }, timeoutMs);
        const onData = (chunk: Buffer) => {
            const text = chunk.toString('utf-8');
            for (const line of text.split('\n')) {
                if (line.length === 0) continue;
                try {
                    const parsed = JSON.parse(line);
                    if (parsed.type === 'approve') {
                        clearTimeout(timer);
                        mock.stdin.removeListener('data', onData);
                        resolve(line);
                        return;
                    }
                } catch {
                    // 忽略非 JSON 行
                }
            }
        };
        mock.stdin.on('data', onData);
    });
}

/** 构造 mock hello_ack。 */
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

/** 构造 mock input_request chunk(EditFileTool)。 */
function makeInputRequestChunk(): ChunkEvent {
    return {
        type: 'chunk',
        kind: 'input_request',
        requestId: 'af-req-test-001',
        toolName: 'EditFileTool',
        argsJson: JSON.stringify({
            path: 'src/foo.ts',
            oldString: 'const x = 1;',
            newString: 'const x = 2;',
        }),
        promptText: '请确认是否修改 src/foo.ts',
        options: ['approve', 'deny', 'always_approve_tool', 'always_approve_tool_with_args'],
    };
}

/** 构造 mock input_request chunk(BashTool,无 diff)。 */
function makeBashInputRequestChunk(): ChunkEvent {
    return {
        type: 'chunk',
        kind: 'input_request',
        requestId: 'af-req-bash-001',
        toolName: 'BashTool',
        argsJson: JSON.stringify({ command: 'rm -rf node_modules' }),
        promptText: null,
        options: ['approve', 'deny', 'always_approve_tool', 'always_approve_tool_with_args'],
    };
}

// ============================================================
// 测试用例
// ============================================================

describe('Phase 5 审批流程 -- 协议层端到端', () => {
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

    it('CLI 推 input_request chunk -> chunk 事件正确派发', async () => {
        proc.start();
        await handshake();
        const chunks: ChunkEvent[] = [];
        proc.on('chunk', (c: ChunkEvent) => chunks.push(c));
        // 模拟 CLI 推 input_request
        mock.emitStdoutLine(JSON.stringify(makeInputRequestChunk()));
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(chunks.length, 1);
        assert.strictEqual(chunks[0].kind, 'input_request');
        assert.strictEqual(chunks[0].requestId, 'af-req-test-001');
        assert.strictEqual(chunks[0].toolName, 'EditFileTool');
    });

    it('完整 approve 路径 -- 提取卡片 + 构造请求 + 发送 + result resolve', async () => {
        proc.start();
        await handshake();
        // 1) CLI 推 input_request
        const inputChunk = makeInputRequestChunk();
        mock.emitStdoutLine(JSON.stringify(inputChunk));
        await new Promise((r) => setImmediate(r));
        // 2) 模拟 chatViewProvider:提取卡片数据
        const card = extractApprovalCardData(inputChunk);
        assert.ok(card, 'extractApprovalCardData 应返回非 null');
        const cardData: ApprovalCardData = card!;
        assert.strictEqual(cardData.requestId, 'af-req-test-001');
        assert.strictEqual(cardData.toolName, 'EditFileTool');
        assert.strictEqual(cardData.supportsDiff, true);
        // 3) 模拟用户点 Approve 按钮 -> 构造 ApproveRequest
        const ui: UiDecision = 'approve';
        const payload = buildApprovePayload(cardData.requestId, ui);
        const approveReq: ApproveRequest = {
            id: nextRequestId('approve'),
            type: 'approve',
            requestId: payload.requestId,
            decision: payload.decision,
            scope: payload.scope,
            ...(payload.reason !== undefined ? { reason: payload.reason } : {}),
        };
        // 4) 发送 ApproveRequest + 异步等 stdin 收到
        const stdinPromise = readApproveLineFromStdin(mock);
        const sendPromise = proc.send(approveReq);
        const stdinLine = await stdinPromise;
        // 5) 验证 stdin 收到的 NDJSON 格式正确
        const parsed = JSON.parse(stdinLine);
        assert.strictEqual(parsed.type, 'approve');
        assert.strictEqual(parsed.requestId, 'af-req-test-001');
        assert.strictEqual(parsed.decision, 'approve');
        assert.strictEqual(parsed.scope, 'once');
        assert.ok(parsed.id, '应包含 id 字段');
        // 反模式检查:不带 Source 字段(D2 决策)
        assert.ok(!('source' in parsed), '不应包含 source 字段');
        assert.ok(!('Source' in parsed), '不应包含 Source 字段');
        // 6) 模拟 CLI 推 result(ok=true)
        mock.emitStdoutLine(JSON.stringify({
            id: approveReq.id,
            type: 'result',
            ok: true,
        }));
        const result = await sendPromise;
        assert.strictEqual(result.ok, true);
        assert.strictEqual(result.id, approveReq.id);
    });

    it('deny 路径 -- decision=deny, scope=once, reason 透传', async () => {
        proc.start();
        await handshake();
        const inputChunk = makeBashInputRequestChunk();
        mock.emitStdoutLine(JSON.stringify(inputChunk));
        await new Promise((r) => setImmediate(r));
        const card = extractApprovalCardData(inputChunk);
        assert.ok(card);
        // 模拟用户点 Deny + 填理由
        const payload = buildApprovePayload(card!.requestId, 'deny', '危险命令,拒绝执行');
        const approveReq: ApproveRequest = {
            id: nextRequestId('approve'),
            type: 'approve',
            requestId: payload.requestId,
            decision: payload.decision,
            scope: payload.scope,
            ...(payload.reason !== undefined ? { reason: payload.reason } : {}),
        };
        const stdinPromise = readApproveLineFromStdin(mock);
        const sendPromise = proc.send(approveReq);
        const stdinLine = await stdinPromise;
        const parsed = JSON.parse(stdinLine);
        assert.strictEqual(parsed.decision, 'deny');
        assert.strictEqual(parsed.scope, 'once');
        assert.strictEqual(parsed.reason, '危险命令,拒绝执行');
        // 验证 BashTool 卡片 supportsDiff=false
        assert.strictEqual(card!.supportsDiff, false);
        // 模拟 CLI 回 result
        mock.emitStdoutLine(JSON.stringify({ id: approveReq.id, type: 'result', ok: true }));
        const result = await sendPromise;
        assert.strictEqual(result.ok, true);
    });

    it('always 路径 -- decision=always_approve_tool, scope=standing', async () => {
        proc.start();
        await handshake();
        const inputChunk = makeInputRequestChunk();
        mock.emitStdoutLine(JSON.stringify(inputChunk));
        await new Promise((r) => setImmediate(r));
        const card = extractApprovalCardData(inputChunk);
        assert.ok(card);
        const payload = buildApprovePayload(card!.requestId, 'always');
        const approveReq: ApproveRequest = {
            id: nextRequestId('approve'),
            type: 'approve',
            requestId: payload.requestId,
            decision: payload.decision,
            scope: payload.scope,
        };
        const stdinPromise = readApproveLineFromStdin(mock);
        const sendPromise = proc.send(approveReq);
        const stdinLine = await stdinPromise;
        const parsed = JSON.parse(stdinLine);
        assert.strictEqual(parsed.decision, 'always_approve_tool');
        assert.strictEqual(parsed.scope, 'standing');
        // always 不带 reason 字段(用户未填)
        assert.ok(!('reason' in parsed), 'always 不应带 reason');
        mock.emitStdoutLine(JSON.stringify({ id: approveReq.id, type: 'result', ok: true }));
        await sendPromise;
    });

    it('approve 失败 -- CLI 回 result ok:false -> send reject', async () => {
        proc.start();
        await handshake();
        const inputChunk = makeInputRequestChunk();
        mock.emitStdoutLine(JSON.stringify(inputChunk));
        await new Promise((r) => setImmediate(r));
        const card = extractApprovalCardData(inputChunk);
        assert.ok(card);
        const payload = buildApprovePayload(card!.requestId, 'approve');
        const approveReq: ApproveRequest = {
            id: nextRequestId('approve'),
            type: 'approve',
            requestId: payload.requestId,
            decision: payload.decision,
            scope: payload.scope,
        };
        const sendPromise = proc.send(approveReq);
        // 模拟 CLI 回 result ok:false(unknown_request_id -- requestId 已失效)
        await new Promise((r) => setImmediate(r));
        mock.emitStdoutLine(JSON.stringify({
            id: approveReq.id,
            type: 'result',
            ok: false,
            error: {
                code: 'unknown_request_id',
                message: "request_id 'af-req-test-001' not found (canceled or expired)",
                fatal: false,
            },
        }));
        try {
            await sendPromise;
            assert.fail('应该 reject');
        } catch (err) {
            const e = err as Error & { code?: string; fatal?: boolean };
            assert.strictEqual(e.code, 'unknown_request_id');
            assert.strictEqual(e.fatal, false);
            assert.ok(e.message.includes('not found'));
        }
    });

    it('审批 UI 状态机 -- 多个 pending 卡片可并存', async () => {
        // 验证:多个 input_request 同时挂起时,卡片数据互不干扰
        proc.start();
        await handshake();
        const chunks: ChunkEvent[] = [];
        proc.on('chunk', (c: ChunkEvent) => chunks.push(c));
        // 模拟 CLI 推两个 input_request(实际场景不会同时发生,但验证数据隔离)
        mock.emitStdoutLine(JSON.stringify(makeInputRequestChunk()));
        mock.emitStdoutLine(JSON.stringify(makeBashInputRequestChunk()));
        await new Promise((r) => setImmediate(r));
        assert.strictEqual(chunks.length, 2);
        const card1 = extractApprovalCardData(chunks[0]);
        const card2 = extractApprovalCardData(chunks[1]);
        assert.ok(card1 && card2);
        assert.notStrictEqual(card1!.requestId, card2!.requestId);
        assert.strictEqual(card1!.toolName, 'EditFileTool');
        assert.strictEqual(card2!.toolName, 'BashTool');
        assert.strictEqual(card1!.supportsDiff, true);
        assert.strictEqual(card2!.supportsDiff, false);
    });
});

// ============================================================
// diff 数据准备集成测试 -- 验证审批卡片的 argsJson 能正确驱动 diff preview
// ============================================================

describe('Phase 5 审批流程 -- diff 数据准备集成', () => {
    it('EditFileTool 审批卡片的 argsJson -> prepareDiffPreview 返回正确内容', async () => {
        const chunk = makeInputRequestChunk();
        const card = extractApprovalCardData(chunk);
        assert.ok(card);
        assert.strictEqual(card!.supportsDiff, true);
        // 模拟 chatViewProvider.handleViewDiff 调用 prepareDiffPreview
        const originalContent = 'header\nconst x = 1;\nfooter';
        const mockReadFile = async (_path: string): Promise<Uint8Array> => {
            return Buffer.from(originalContent, 'utf-8');
        };
        const preview = await prepareDiffPreview(
            card!.toolName,
            card!.summary.argsJson,
            mockReadFile,
        );
        assert.ok(preview);
        assert.strictEqual(preview!.leftContent, originalContent);
        assert.strictEqual(preview!.rightContent, 'header\nconst x = 2;\nfooter');
        assert.strictEqual(preview!.operation, 'edit');
    });

    it('BashTool 审批卡片的 argsJson -> prepareDiffPreview 返回 null(不支持)', async () => {
        const chunk = makeBashInputRequestChunk();
        const card = extractApprovalCardData(chunk);
        assert.ok(card);
        assert.strictEqual(card!.supportsDiff, false);
        const mockReadFile = async (_path: string): Promise<Uint8Array> => Buffer.from('', 'utf-8');
        const preview = await prepareDiffPreview(
            card!.toolName,
            card!.summary.argsJson,
            mockReadFile,
        );
        assert.strictEqual(preview, null);
    });

    it('完整流程:input_request -> approve -> result -> diff preview 可独立触发', async () => {
        // 验证:审批完成后,用户仍可点 View Diff(卡片状态已 resolved,但 diff 按钮独立工作)
        const mock = new MockChildProcess();
        const proc = new ClawCodeProcess(makeTestOptions(mock));
        proc.start();
        // 握手
        const helloPromise = proc.send({
            id: 'hello-diff-test',
            type: 'hello',
            protocolVersion: PROTOCOL_VERSION,
            clientVersion: '0.1.0-test',
            clientCapabilities: {},
        });
        await new Promise((r) => setImmediate(r));
        mock.emitStdoutLine(JSON.stringify(makeHelloAck()));
        await helloPromise;
        // 推 input_request
        const inputChunk = makeInputRequestChunk();
        mock.emitStdoutLine(JSON.stringify(inputChunk));
        await new Promise((r) => setImmediate(r));
        // 提取卡片 + 用户 approve
        const card = extractApprovalCardData(inputChunk);
        assert.ok(card);
        const payload = buildApprovePayload(card!.requestId, 'approve');
        const approveReq: ApproveRequest = {
            id: nextRequestId('approve'),
            type: 'approve',
            requestId: payload.requestId,
            decision: payload.decision,
            scope: payload.scope,
        };
        const stdinPromise = readApproveLineFromStdin(mock);
        const sendPromise = proc.send(approveReq);
        const stdinLine = await stdinPromise;
        const parsed = JSON.parse(stdinLine);
        assert.strictEqual(parsed.decision, 'approve');
        mock.emitStdoutLine(JSON.stringify({ id: approveReq.id, type: 'result', ok: true }));
        await sendPromise;
        // 审批完成后,用户点 View Diff -- prepareDiffPreview 仍能工作
        const mockReadFile = async (_path: string): Promise<Uint8Array> => {
            return Buffer.from('original content', 'utf-8');
        };
        const preview = await prepareDiffPreview(
            card!.toolName,
            card!.summary.argsJson,
            mockReadFile,
        );
        assert.ok(preview);
        assert.strictEqual(preview!.leftContent, 'original content');
        await proc.dispose();
    });
});

// ============================================================
// ApproveRequest 序列化 -- 验证 NDJSON 格式严格对齐协议
// ============================================================

describe('Phase 5 ApproveRequest -- NDJSON 序列化', () => {
    it('approve 请求序列化 -- 字段顺序与协议示例一致', () => {
        const req: ApproveRequest = {
            id: 'req-approve-001',
            type: 'approve',
            requestId: 'af-req-7f3a2b',
            decision: 'approve',
            scope: 'once',
        };
        const line = encodeRequest(req);
        // 应以 \n 结尾
        assert.ok(line.endsWith('\n'));
        // 不应包含 \r(CRLF)
        assert.ok(!line.includes('\r'));
        // 解析回来字段一致
        const parsed = JSON.parse(line.trimEnd());
        assert.strictEqual(parsed.id, 'req-approve-001');
        assert.strictEqual(parsed.type, 'approve');
        assert.strictEqual(parsed.requestId, 'af-req-7f3a2b');
        assert.strictEqual(parsed.decision, 'approve');
        assert.strictEqual(parsed.scope, 'once');
    });

    it('always_approve_tool_with_args + reason 序列化', () => {
        const req: ApproveRequest = {
            id: 'req-approve-002',
            type: 'approve',
            requestId: 'af-req-7f3a2b',
            decision: 'always_approve_tool_with_args',
            reason: '用户信任此命令',
            scope: 'standing',
        };
        const line = encodeRequest(req);
        const parsed = JSON.parse(line.trimEnd());
        assert.strictEqual(parsed.decision, 'always_approve_tool_with_args');
        assert.strictEqual(parsed.scope, 'standing');
        assert.strictEqual(parsed.reason, '用户信任此命令');
    });

    it('所有 4 种 decision 都能正确序列化', () => {
        const decisions: ApproveDecision[] = [
            'approve',
            'deny',
            'always_approve_tool',
            'always_approve_tool_with_args',
        ];
        for (const decision of decisions) {
            const req: ApproveRequest = {
                id: `req-${decision}`,
                type: 'approve',
                requestId: 'af-req-x',
                decision,
                scope: decision === 'approve' || decision === 'deny' ? 'once' : 'standing',
            };
            const parsed = JSON.parse(encodeRequest(req).trimEnd());
            assert.strictEqual(parsed.decision, decision);
        }
    });
});
