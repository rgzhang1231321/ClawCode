/**
 * 多 tab + 历史:独立 ChatPanel 封装。
 *
 * 目标:每个 panel 一个独立 clawcode 进程,关闭 panel 时优雅 shutdown + 兜底 kill。
 * 设计要点:
 *   - 独立 process:不共享 sidebar 的 process,关 tab 立即释放资源
 *   - 独立 viewProvider:每个 panel 自己的 ChatViewProvider 实例(共享 media/chat.html)
 *   - 关 tab 时:发 shutdown -> 等 2s -> 还没退就 SIGKILL
 *   - 启动时:让 viewProvider.bindProcess() + 调 process.start()
 *
 * 反模式(避免):
 *   - 不要把 sidebar viewProvider 拿来给 panel 用(共享 process 会双绑)
 *   - 不要在 panel dispose 时直接 SIGKILL -- 给 CLI 写 checkpoint 的机会
 *   - 不要忘记在 dispose 里也 dispose viewProvider(否则 diff provider 会泄漏)
 */

import * as vscode from 'vscode';
import { ChildProcess } from 'node:child_process';
import { ClawCodeProcess } from './clawcodeProcess';
import { ChatViewProvider, WebviewInbound } from './chatViewProvider';
import { HelloRequest, PROTOCOL_VERSION } from './protocol';
import { nextRequestId } from './ndjsonCodec';

/** 启动 panel 需要的 CLI 解析结果(避免每个 panel 重复读 config)。 */
export interface ResolvedCli {
    path: string;
    cwd: string | undefined;
    requestTimeoutMs: number;
    restartMaxAttempts: number;
    env: NodeJS.ProcessEnv;
    /** 自定义 spawn 函数(测试用,默认不传走 child_process.spawn)。 */
    spawnFn?: (cmd: string, args: string[], opts: { cwd?: string; env?: NodeJS.ProcessEnv }) => ChildProcess;
}

/**
 * 单个 editor tab 封装。
 *
 * 生命周期:
 *   1. constructor:创建 process + viewProvider + panel,启动 process
 *   2. panel dispose 事件触发 -> 调用 dispose()
 *   3. dispose():发 shutdown + 等 exit(2s 超时则 SIGKILL)+ 释放 panel
 */
export class ChatPanel implements vscode.Disposable {
    public readonly id: string;
    public readonly panel: vscode.WebviewPanel;
    public readonly process: ClawCodeProcess;
    public readonly viewProvider: ChatViewProvider;
    private _disposed = false;
    private readonly _outputChannel: vscode.OutputChannel;
    private readonly _shutdownTimeoutMs: number;

    constructor(opts: {
        extensionUri: vscode.Uri;
        id: string;
        resolved: ResolvedCli;
        outputChannel: vscode.OutputChannel;
        /** 关闭后等 exit 的超时(默认 2000ms)。测试可调小。 */
        shutdownTimeoutMs?: number;
    }) {
        this.id = opts.id;
        this._outputChannel = opts.outputChannel;
        this._shutdownTimeoutMs = opts.shutdownTimeoutMs ?? 2000;
        // 1) 创建独立 process
        this.process = new ClawCodeProcess({
            executable: opts.resolved.path,
            cwd: opts.resolved.cwd,
            requestTimeoutMs: opts.resolved.requestTimeoutMs,
            maxRestartAttempts: opts.resolved.restartMaxAttempts,
            env: opts.resolved.env,
            logger: opts.outputChannel,
            ...(opts.resolved.spawnFn ? { spawnFn: opts.resolved.spawnFn } : {}),
        });
        this._outputChannel.appendLine(`[chatPanel:${this.id}] process created, executable=${opts.resolved.path}`);
        // 2) 创建独立 viewProvider(只为复用 buildHtml / handleWebviewMessage / handleChunk / handleWakeupEvent)
        this.viewProvider = new ChatViewProvider(opts.extensionUri, opts.outputChannel);
        // 3) 创建 webview panel
        const nonce = generateNonce();
        const mediaDir = vscode.Uri.joinPath(opts.extensionUri, 'media');
        this.panel = vscode.window.createWebviewPanel(
            'clawcode.chatPanel',
            'ClawCode',
            vscode.ViewColumn.Active,
            {
                enableScripts: true,
                enableForms: false,
                retainContextWhenHidden: true,
                localResourceRoots: [mediaDir],
            },
        );
        // 跟 activitybar 图标保持一致(package.json: media/claw-icon.svg)
        this.panel.iconPath = vscode.Uri.joinPath(opts.extensionUri, 'media', 'claw-icon.svg');
        this.panel.webview.html = this.viewProvider.buildHtmlFor(nonce, this.panel.webview, mediaDir);
        // 4) 双向绑定消息:webview -> host 走 ChatViewProvider.handleWebviewMessage
        const msgDisposable = this.panel.webview.onDidReceiveMessage(
            (msg: WebviewInbound) => { void this.viewProvider.handleWebviewMessage(msg); },
        );
        // 4.5) 关键:viewProvider.bindProcess 会订阅 process 事件 + 调 viewProvider.postMessage。
        //   postMessage 在 viewProvider 内部会查 this.view / this.panelWebview,默认都 null。
        //   setPanelWebview 把 panel.webview 存进 viewProvider,让 postMessage 能正确路由。
        //   顺序:先 bindProcess,再 setPanelWebview(setPanelWebview 内部会推一次当前 state)
        this.viewProvider.bindProcess(this.process);
        this.viewProvider.setPanelWebview(this.panel);
        // 5) panel dispose -> self dispose
        this.panel.onDidDispose(() => {
            this._outputChannel.appendLine(`[chatPanel:${this.id}] panel dispose event fired`);
            msgDisposable.dispose();
            void this.dispose();
        });
        // 6) 启动 process
        this.process.start();
        this._outputChannel.appendLine(`[chatPanel:${this.id}] process.start() called, panel created`);
        // 7) hello 握手 -- 跟 sidebar 路径(extension.ts:handshake)对齐。
        //   start() 只 spawn 子进程把状态设为 'starting';不发 hello 的话 CLI 一直在 stdin 等,
        //   永远不回 hello_ack,状态卡在 starting,webview 永远显示"启动中"。
        void this.handshake();
    }

    /**
     * hello 握手 -- 跟 extension.ts:handshake 对齐。
     * 必须在 process.start() 之后调,否则 CLI 子进程一直等 stdin,状态停在 'starting'。
     * 失败不抛 -- 由 stateChanged/crashed 事件让 webview 感知。
     */
    private async handshake(): Promise<void> {
        const ext = vscode.extensions.getExtension('clawcode.clawcode');
        const clientVersion = (ext?.packageJSON as { version?: string } | undefined)?.version ?? '0.0.0-dev';
        const req: HelloRequest = {
            id: nextRequestId('hello'),
            type: 'hello',
            protocolVersion: PROTOCOL_VERSION,
            clientVersion,
            clientCapabilities: {},
        };
        try {
            await this.process.send(req);
            this._outputChannel.appendLine(`[chatPanel:${this.id}] hello_ack received`);
        } catch (err) {
            this._outputChannel.appendLine(`[chatPanel:${this.id}] handshake failed: ${(err as Error).message}`);
        }
    }

    /**
     * 释放资源:发 shutdown -> 等 exit(2s 超时则 SIGKILL)。
     * 幂等:多次调用只跑一次。
     */
    async dispose(): Promise<void> {
        if (this._disposed) return;
        this._disposed = true;
        this._outputChannel.appendLine(`[chatPanel:${this.id}] disposing`);
        // 1) 发 shutdown -- 失败不阻塞
        try {
            await this.process.send({ type: 'shutdown', id: `shutdown-${Date.now()}` });
        } catch {
            /* swallow:send 失败不阻塞 kill 路径 */
        }
        // 2) 等 exit,2s 超时则 SIGKILL
        const exited = await Promise.race([
            this.process.waitForProcessExit().then(() => true),
            new Promise<false>((resolve) => setTimeout(() => resolve(false), this._shutdownTimeoutMs)),
        ]);
        if (!exited) {
            this._outputChannel.appendLine(`[chatPanel:${this.id}] shutdown timed out, killing`);
            this.process.kill('SIGKILL');
        }
        // 3) 释放 viewProvider 资源(diff provider 等)
        this.viewProvider.dispose();
        // 4) 释放 panel
        this.panel.dispose();
    }
}

/** 生成 32 字节随机 nonce(对齐 chatViewProvider 的 generateNonce)。 */
function generateNonce(): string {
    // node:crypto 是依赖 -- 避免双重实现,直接用 Buffer + randomBytes
    // 这里用 globalThis.crypto 优先(Web Crypto API 在 Node 18+ / webview 通用),
    // 降级到 node:crypto.randomBytes(测试用,走 Node 环境)
    // eslint-disable-next-line @typescript-eslint/no-var-requires
    const crypto = require('node:crypto') as typeof import('node:crypto');
    return crypto.randomBytes(16).toString('base64');
}
