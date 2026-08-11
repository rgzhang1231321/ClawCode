/**
 * Phase 4 + 5:WebviewViewProvider 实现。
 *
 * 职责:
 *   1. resolveWebviewView 时生成新的 CSP nonce(每次重新解析都生成,防复用)
 *   2. 加载 media/chat.html + chat.css + chat.js,注入 nonce
 *   3. 设置 CSP(对齐 §实现约束 -- 不允许 unsafe-inline / unsafe-eval)
 *   4. 监听 webview postMessage -> 转发 send 请求给 ClawCodeProcess
 *   5. 接收 ClawCodeProcess 的 chunk / state 事件 -> postMessage 给 webview
 *   6. (Phase 5)处理 input_request chunk -> 构造 ApprovalCardData 推给 webview
 *   7. (Phase 5)处理 webview approve 消息 -> 发 ApproveRequest -> 收到 result 后清理 UI
 *   8. (Phase 5)处理 webview view_diff 消息 -> 读原文件 + 构造 diff 内容 -> 调 vscode.diff
 *
 * 反模式(避免):
 *   - 不要在 webview 里启用 enableScripts: true 之外的能力(enableForms 等)
 *   - 不要让 webview 直接访问 file://(用 vscode-file: 协议或 webview.asWebviewUri)
 *   - 不要用同一个 nonce 复用(每次 resolveWebviewView 都重新生成)
 *   - 不要在 ApproveRequest 里带 Source 字段(D2 决策,CLI 持有)
 *
 * 不在本类职责:
 *   - 握手 / 重启(交给 extension.ts)
 */

import * as crypto from 'node:crypto';
import * as fs from 'node:fs';
import * as vscode from 'vscode';
import { ClawCodeProcess, ProcessState } from './clawcodeProcess';
import {
    ApproveRequest,
    ChunkEvent,
    HelloAckEvent,
    IpcChatMessage,
    IpcEvent,
    IpcSessionItem,
    ListSessionsRequest,
    ResultEvent,
    ErrorEvent,
    ResumeRequest,
    SendRequest,
    WakeupEvent,
} from './protocol';
import {
    ApprovalCardData,
    ApproveRequestPayload,
    ToolCallCardData,
    buildApprovePayload,
    extractApprovalCardData,
    extractToolCallCardData,
    UiDecision,
} from './approvalTypes';
import {
    decodeDiffUriContent,
    prepareDiffPreview,
} from './diffPreview';
import { extractEditorContext, formatContextStatus, validateSelectionForSend } from './editorContext';
import {
    WAKEUP_NOTIFICATION_TIMEOUT_MS,
    truncateForNotification,
} from './wakeupNotification';

/** webview <-> extension host 的消息协议(纯 JSON,通过 postMessage 传递)。 */
export type WebviewInbound =
    | { kind: 'send'; message: string }                              // 用户点了发送按钮
    | { kind: 'reset' }                                              // 用户点了 reset
    | { kind: 'cancel' }                                             // 用户点了取消
    | { kind: 'ready' }                                              // webview 已加载完成
    | { kind: 'approve'; requestId: string; decision: UiDecision; reason?: string }  // Phase 5:用户点了审批按钮
    | { kind: 'view_diff'; toolName: string; argsJson: string }
    | { kind: 'open_history' };

export type WebviewOutbound =
    | { kind: 'state'; state: ProcessState }
    | { kind: 'hello_ack'; snapshot: HelloAckEvent }
    | { kind: 'chunk'; chunk: ChunkEvent }
    | { kind: 'result'; result: ResultEvent }
    | { kind: 'error'; error: ErrorEvent }
    | { kind: 'stderr'; line: string }
    | { kind: 'approval_card'; card: ApprovalCardData }
    | { kind: 'tool_call_card'; card: ToolCallCardData }
    | { kind: 'approval_resolved'; requestId: string; outcome: 'approved' | 'denied' | 'error'; message?: string }
    | { kind: 'context_status'; text: string; selectionText?: string }
    | { kind: 'wakeup_event'; evt: WakeupEvent }
    | { kind: 'session_loaded'; sessionId: string; name?: string; messages?: IpcChatMessage[] };

/**
 * WebviewViewProvider 实现 -- 注册到 vscode 的 viewsContainers.activitybar。
 *
 * 关键技术点(对齐 VSCode webview 文档):
 *   - retainContextWhenHidden: false(默认) -- 隐藏时 dispose,避免内存泄漏
 *   - enableScripts: true -- 必须,否则 chat.js 不能 acquireVsCodeApi
 *   - enableForms: false -- Phase 4 不需要表单提交
 *   - localResourceRoots: 限制为 media 目录,禁止 webview 访问任意 file://
 */
export class ChatViewProvider implements vscode.WebviewViewProvider {
    public static readonly viewType = 'clawcode.chatView';
    /** 自定义 scheme,用于 diff 视图的 in-memory 文档 provider。 */
    public static readonly diffScheme = 'clawcode-diff';
    private view: vscode.WebviewView | null = null;
    /**
     * 备用 webview 引用 -- panel 模式下(WebviewPanel 不触发 resolveWebviewView),
     * 由 ChatPanel 在创建后调 setPanelWebview 注入,让 postMessage 能正确路由。
     * view 跟 panelWebview 互斥:WebviewView 模式用 view,WebviewPanel 模式用 panelWebview。
     */
    private panelWebview: vscode.Webview | null = null;
    private process: ClawCodeProcess | null = null;
    /** 已注册的 TextDocumentContentProvider disposable(diff 视图用)。 */
    private diffProviderDisposable: vscode.Disposable | null = null;
    /** 当前挂起的审批卡片(requestId -> 卡片数据),用于防重复点击 + UI 状态管理。 */
    private pendingApprovals = new Map<string, ApprovalCardData>();

    /** extension.ts 注入 extensionUri(用于找 media 目录)。 */
    constructor(
        private readonly extensionUri: vscode.Uri,
        /** 可选 logger -- extension.ts 注入 outputChannel,webview 关键路径上写日志便于排查。 */
        private readonly logger?: { appendLine: (msg: string) => void },
    ) { }

    /** 内部 log 包装,logger 缺失时静默 no-op(单测不依赖 vscode 也能跑)。 */
    private log(msg: string): void {
        this.logger?.appendLine(`[chatView] ${msg}`);
    }

    /**
     * Panel 模式注入:由 ChatPanel 在创建 webview panel 后调用,把 panel 的 webview
     * 引用存到 viewProvider,让 viewProvider.postMessage 能正确路由事件。
     * 跟 WebviewView 模式互斥 -- viewProvider 同一时刻只服务一个 webview。
     */
    setPanelWebview(panel: vscode.WebviewPanel): void {
        this.panelWebview = panel.webview;
        // 推一次当前状态(若有 process 已就绪)
        if (this.process) {
            this.postMessage({ kind: 'state', state: this.process.currentState });
        }
        this.log(`setPanelWebview called, currentState=${this.process?.currentState ?? 'unbound'}`);
    }

    /** 把进程和 view 绑定起来(在 extension.ts activate 时调用)。 */
    bindProcess(proc: ClawCodeProcess): void {
        if (this.process === proc) return;
        this.log(`bindProcess called, old=${this.process ? 'bound' : 'unbound'}, new currentState=${proc.currentState}`);
        // 解绑旧的
        if (this.process) {
            this.process.removeAllListeners('stateChanged');
            this.process.removeAllListeners('helloAck');
            this.process.removeAllListeners('chunk');
            this.process.removeAllListeners('result');
            this.process.removeAllListeners('error');
            this.process.removeAllListeners('stderr');
            // Phase 11:解绑 wakeupEvent(对齐已有 removeAllListeners 模式)
            this.process.removeAllListeners('wakeupEvent');
        }
        this.process = proc;
        // 订阅事件 -> 转发给 webview
        proc.on('stateChanged', (state) => this.postMessage({ kind: 'state', state }));
        proc.on('helloAck', (evt) => this.postMessage({ kind: 'hello_ack', snapshot: evt }));
        // Phase 5:chunk 走专门处理器 -- 对 input_request / tool_call 构造卡片数据
        proc.on('chunk', (chunk) => this.handleChunk(chunk));
        proc.on('result', (result) => this.handleResult(result));
        proc.on('error', (error) => this.postMessage({ kind: 'error', error }));
        proc.on('stderr', (line) => this.postMessage({ kind: 'stderr', line }));
        // Phase 11:wakeup_event 走专门处理器 -- post banner + 弹系统通知
        proc.on('wakeupEvent', (evt) => this.handleWakeupEvent(evt));
        this.log(`bindProcess done, listeners attached; webview=${this.view ? 'attached' : 'not yet'}`);
        // 如果 webview 已就绪,推一次当前状态(否则等 resolveWebviewView 时再推)
        if (this.view) {
            this.postMessage({ kind: 'state', state: proc.currentState });
        }
    }

    /**
     * Phase 5:处理 chunk 事件 -- 对特殊 kind 构造卡片数据。
     *
     * - input_request:提取 ApprovalCardData 推给 webview,记入 pendingApprovals
     * - tool_call:提取 ToolCallCardData 推给 webview(额外卡片,不影响 chunk 透传)
     * - 其他 kind:透传给 webview(让 chat.js 自行渲染文本等)
     *
     * 同时把 chunk 透传 -- 让 chat.js 在文本流里也能看到 tool_call(以防 UI 状态丢失)。
     */
    private handleChunk(chunk: ChunkEvent): void {
        // 1) 先透传 chunk -- 让 chat.js 的旧渲染逻辑仍能工作(text / reasoning 等)
        this.postMessage({ kind: 'chunk', chunk });
        // 2) 对 input_request 提取审批卡片数据
        if (chunk.kind === 'input_request') {
            const card = extractApprovalCardData(chunk);
            if (card) {
                this.pendingApprovals.set(card.requestId, card);
                this.postMessage({ kind: 'approval_card', card });
            }
            return;
        }
        // 3) 对 tool_call 提取工具调用卡片数据(非审批场景)
        if (chunk.kind === 'tool_call') {
            const card = extractToolCallCardData(chunk);
            if (card) {
                this.postMessage({ kind: 'tool_call_card', card });
            }
        }
    }

    /**
     * Phase 5:处理 result 事件 -- 若是 approve 请求的回执,通知 webview 更新卡片状态。
     *
     * approve 请求的 id 不等于 input_request 的 requestId(协议上 approve.id 是请求 ID,
     * approve.requestId 才是 InputRequest 的 ID)。这里需要用 approve 请求 id ->
     * InputRequest requestId 的映射反查。
     *
     * 简化方案:在 sendApprove 时记录 approveReqId -> requestId 映射,收到 result 时查回。
     */
    private approveReqIdToInputReqId = new Map<string, string>();

    private handleResult(result: ResultEvent): void {
        // 1) 透传 result 给 webview(让 chat.js 知道本轮请求结束)
        this.postMessage({ kind: 'result', result });
        // 2) 若是 approve 请求的回执 -- 通知 webview 更新卡片状态
        const inputReqId = this.approveReqIdToInputReqId.get(result.id);
        if (inputReqId) {
            this.approveReqIdToInputReqId.delete(result.id);
            this.pendingApprovals.delete(inputReqId);
            if (result.ok) {
                // 审批请求成功 -- webview 已经在发 approve 消息时本地更新过 UI,这里只兜底
                // 不重复推 approval_resolved(避免覆盖本地 UI 状态)
            } else {
                // 审批请求失败 -- 通知 webview 把卡片状态改回 pending,允许用户重试
                const errCode = result.error?.code ?? 'unknown';
                const errMsg = result.error?.message ?? '审批请求失败';
                this.postMessage({
                    kind: 'approval_resolved',
                    requestId: inputReqId,
                    outcome: 'error',
                    message: `[${errCode}] ${errMsg}`,
                });
            }
        }
    }

    /**
     * Phase 11:处理 wakeup_event -- 调度子系统 cron / wakeup 到期的 fire-and-forget 通知。
     *
     * 行为(方案 A,不对协议层做任何修改):
     *   1. post 给 webview,渲染一条非侵入 banner(⏰ / 🔥 header + prompt 预览)
     *   2. 弹 vscode.window.showInformationMessage 通知用户
     *      - 按钮 "发送到 Chat" -> 调现有 sendMessage(prompt) 走 send 路径
     *      - 按钮 "忽略" -> 静默丢弃(不 enqueue)
     *      - 30s 超时或关闭通知 -> 视为忽略
     *
     * 反模式:
     *   - 不自动 enqueue(用户必须主动点"发送到 Chat")
     *   - 不显示完整 prompt(>100 字截断)
     *   - 不让通知弹窗被快速 fire 淹没(30s timeout 兜底)
     *
     * 通知只 post 给 webview,不阻塞 handleResult 等其他流程。
     */
    private handleWakeupEvent(evt: WakeupEvent): void {
        // 1) 推给 webview 渲染 banner(非侵入,append 后不抢焦点)
        this.postMessage({ kind: 'wakeup_event', evt });
        // 2) 弹系统通知 + 等待用户决策(30s 超时兜底)
        void this.promptWakeupUser(evt);
    }

    /**
     * 弹系统通知 -- 30s 超时视为忽略。
     * "发送到 Chat" -> 调 sendMessage(走 send 路径,自动注入 active editor context);
     * "忽略" / 超时 / 关闭通知 -> 静默返回。
     */
    private async promptWakeupUser(evt: WakeupEvent): Promise<void> {
        // 通知文案:kind 决定 icon + 前缀;prompt 截断到 100 字符(防通知溢出)
        const icon = evt.kind === 'cron' ? '🔥' : '⏰';
        const prefix = evt.kind === 'cron' ? '定时任务' : '唤醒任务';
        const preview = truncateForNotification(evt.prompt, 100);
        const message = `${icon} ${prefix}: ${preview}`;

        // showInformationMessage 返回 Thenable<string | undefined>;
        // undefined 表示关闭通知 / 超时 / dismiss。
        // 这里用 Promise.race 套 30s 超时(避免通知挂起等待用户点按钮)
        const buttonPromise = vscode.window.showInformationMessage(
            message,
            { modal: false },
            '发送到 Chat',
            '忽略',
        );
        const timeoutPromise = new Promise<undefined>((resolve) => {
            const timer = setTimeout(() => resolve(undefined), WAKEUP_NOTIFICATION_TIMEOUT_MS);
            // 不阻塞进程退出
            if (typeof timer.unref === 'function') timer.unref();
        });
        const choice = await Promise.race([buttonPromise, timeoutPromise]);
        if (choice === '发送到 Chat') {
            // 走现有 sendMessage -- 自动注入 active editor context,与用户主动 send 一致
            await this.sendMessage(evt.prompt);
        }
        // 忽略 / 超时 / 关闭 -> 静默返回(不 enqueue)
    }

    /** resolveWebviewView:VSCode 调用,首次展示 webview 时触发。 */
    resolveWebviewView(
        webviewView: vscode.WebviewView,
        _context: vscode.WebviewViewResolveContext,
        _token: vscode.CancellationToken,
    ): void | Thenable<void> {
        this.view = webviewView;
        this.log(`resolveWebviewView called, process=${this.process ? this.process.currentState : 'unbound'}`);
        const nonce = generateNonce();
        const mediaDir = vscode.Uri.joinPath(this.extensionUri, 'media');
        webviewView.webview.options = {
            enableScripts: true,
            enableForms: false,
            // 限制 webview 可访问的本地资源:media 目录
            localResourceRoots: [mediaDir],
        };
        webviewView.webview.html = this.buildHtml(nonce, webviewView.webview, mediaDir);
        this.log(`webview html built (${webviewView.webview.html.length} chars), diffProvider=${this.diffProviderDisposable ? 'registered' : 'pending'}`);
        // Phase 5:注册 diff 文档 provider(若未注册)
        this.registerDiffProvider();
        // 接收 webview -> extension host 的消息
        const msgDisposable = webviewView.webview.onDidReceiveMessage(
            (msg: WebviewInbound) => this.handleWebviewMessage(msg),
        );
        webviewView.onDidDispose(() => {
            this.log('webview disposed');
            msgDisposable.dispose();
            this.view = null;
        });
        // 如果进程已就绪,推一次当前状态
        if (this.process) {
            this.postMessage({ kind: 'state', state: this.process.currentState });
            this.log(`pushed initial state=${this.process.currentState} to webview`);
        } else {
            this.log('no process bound yet, webview will see state once process ready');
        }
        // Phase 6:推一次当前编辑器上下文状态
        this.updateContextStatus();
    }

    /**
     * Phase 5:注册 clawcode-diff scheme 的 TextDocumentContentProvider。
     *
     * 这个 provider 把 DiffPreviewContent 的左右内容映射到 in-memory 文档,
     * 让 vscode.diff 命令能直接展示而不需要写文件。
     *
     * 幂等:重复调用不会重复注册(检查 diffProviderDisposable)。
     */
    private registerDiffProvider(): void {
        if (this.diffProviderDisposable) return;
        const provider: vscode.TextDocumentContentProvider = {
            provideTextDocumentContent: (uri: vscode.Uri): string => {
                // uri.query 形如 "c=<base64>"
                return decodeDiffUriContent(uri.query);
            },
        };
        this.diffProviderDisposable = vscode.workspace.registerTextDocumentContentProvider(
            ChatViewProvider.diffScheme,
            provider,
        );
    }

    /** postMessage 给 webview(view 没准备好时静默丢弃,等 ready 后由 webview 主动查询)。 */
    postMessage(msg: WebviewOutbound): void {
        // WebviewView 模式 + WebviewPanel 模式:两者互斥,view 优先,panelWebview 兜底
        const target = this.view?.webview ?? this.panelWebview;
        if (!target) return;
        target.postMessage(msg).then(
            () => { /* ok */ },
            (err) => {
                // postMessage 失败通常是 webview 已 dispose,不阻塞主流程
                this.log(`postMessage failed: ${(err as Error).message ?? err}`);
            },
        );
    }

    /**
     * 把当前绑定的 webview 复制成 editor tab 视图(legacy 单 tab 路径)。
     *
     * 行为:新建一个 WebviewPanel,沿用同一个 ChatViewProvider 绑定的 process。
     * 重新触发 resolveWebviewView 路径:重新生成 nonce、buildHtml、注册 diffProvider。
     * 这样 sidebar 跟 editor tab 共享同一进程,避免双进程 + 双历史。
     *
     * 多 tab 需求(每 tab 独立进程)走 ChatPanel + ChatPanelManager 路径,
     * 见 src/chatPanel.ts。
     */
    openInEditorTab(): void {
        const panel = vscode.window.createWebviewPanel(
            'clawcode.chatEditorTab',
            'ClawCode',
            vscode.ViewColumn.Active,
            {
                enableScripts: true,
                enableForms: false,
                // editor tab 切换时不销毁,保留对话上下文
                retainContextWhenHidden: true,
                localResourceRoots: [
                    vscode.Uri.joinPath(this.extensionUri, 'media'),
                ],
            },
        );
        const nonce = generateNonce();
        const mediaDir = vscode.Uri.joinPath(this.extensionUri, 'media');
        panel.webview.html = this.buildHtmlFor(nonce, panel.webview, mediaDir);
        // 把 panel 的 message 桥接到同一个 handleWebviewMessage
        const msgDisposable = panel.webview.onDidReceiveMessage(
            (msg: WebviewInbound) => { void this.handleWebviewMessage(msg); },
        );
        // 关键:用 setPanelWebview 让 viewProvider 内部的 postMessage 路由到 panel
        //   避免手写每个事件订阅(简化代码 + 跟 ChatPanel 走同一套机制)
        this.setPanelWebview(panel);
        panel.onDidDispose(() => {
            msgDisposable.dispose();
            this.panelWebview = null;
        });
    }

    /** 对外暴露 buildHtml(ChatPanel 用),避免把 private 改成 public 影响其它调用。 */
    buildHtmlFor(nonce: string, webview: vscode.Webview, mediaDir: vscode.Uri): string {
        return this.buildHtml(nonce, webview, mediaDir);
    }

    /** 处理 webview 发来的消息(转发给 process)。ChatPanel 直接调用,不走 postMessage 中转。 */
    public async handleWebviewMessage(msg: WebviewInbound): Promise<void> {
        if (!this.process) {
            this.log('webview message received but process not bound');
            return;
        }
        switch (msg.kind) {
            case 'send': {
                await this.sendMessage(msg.message);
                break;
            }
            case 'reset': {
                const req = {
                    id: `reset-${Date.now()}`,
                    type: 'reset' as const,
                };
                try {
                    const result = await this.process.send(req);
                    this.postMessage({ kind: 'result', result });
                } catch {
                    // 静默失败:reset 失败不影响后续 send
                }
                break;
            }
            case 'cancel': {
                const req = {
                    id: `cancel-${Date.now()}`,
                    type: 'cancel' as const,
                };
                try {
                    const result = await this.process.send(req);
                    this.postMessage({ kind: 'result', result });
                } catch {
                    // 静默失败
                }
                break;
            }
            case 'ready':
                // webview 加载完成,推送当前状态
                if (this.process) {
                    this.postMessage({ kind: 'state', state: this.process.currentState });
                }
                // Phase 6:同步推一次 context 状态条(防止 webview 重渲染后丢失)
                this.updateContextStatus();
                break;
            case 'approve': {
                await this.handleApprove(msg.requestId, msg.decision, msg.reason);
                break;
            }
            case 'view_diff': {
                await this.handleViewDiff(msg.toolName, msg.argsJson);
                break;
            }
            case 'open_history': {
                await this.handleOpenHistory();
                break;
            }
            default:
                this.log(`unknown webview message: ${JSON.stringify(msg)}`);
                break;
        }
    }

    /**
     * Phase 6:统一的 send 路径 -- 自动注入 active editor context。
     *
     * 注入策略(对齐验收标准 §3):
     *   - 从 vscode.window.activeTextEditor 提取 activeFile / languageId / selection
     *   - 收集当前文件 diagnostics(最多 10 条,errors 优先)
     *   - 解析 message 里的 @file:path 引用,填 referencedFiles
     *   - 无 active editor 时不注入 context(发空 context 走老路径)
     *
     * 反模式:不读整个文件内容,只塞 selection 文本(文件读取交给 CLI 工具)。
     *
     * 注:这里 webview 端的"展示用户消息"动作由 webview 自己做(发出 postMessage 时立刻 append),
     * 所以命令路径(sendSelectionFromActiveEditor)也需要让 webview 同步显示 -- 通过 postMessage 'send' 不行,
     * 因为是命令发起不是 webview 发起;改为直接构造 IPC 请求并发,UI 上由 webview 自己用 chunk 流跟踪。
     * 简化:命令发起后,webview 收到 chunk 流自然会 ensureAgentMsg() 渲染,无需额外提示。
     */
    private async sendMessage(message: string): Promise<void> {
        if (!this.process) {
            this.log('sendMessage but process not bound');
            return;
        }
        // 防御性 state 检查:webview 端已禁用发送按钮 + input,
        // 但命令路径(sendSelectionFromActiveEditor 等)可能绕过 webview;
        // 此处再把一道关,避免触发 not_ready reject
        if (this.process.currentState !== 'ready') {
            vscode.window.showWarningMessage(
                `ClawCode: 进程未就绪 (state=${this.process.currentState}),请等待连接完成后再发送`,
            );
            this.log(`sendMessage aborted: process state=${this.process.currentState} (not ready)`);
            return;
        }
        if (!message || !message.trim()) {
            // 空消息静默丢弃(对齐 webview postSend 行为)
            return;
        }
        // 注入 active editor context
        const editor = vscode.window.activeTextEditor;
        const context = extractEditorContext(editor, message);
        const req: SendRequest = {
            id: `send-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
            type: 'send',
            message,
            ...(context ? { context } : {}),
        };
        try {
            const result = await this.process.send(req);
            this.postMessage({ kind: 'result', result });
        } catch (err) {
            // send 失败:转成 error 事件给 webview
            const e = err as Error & { code?: string; fatal?: boolean };
            this.postMessage({
                kind: 'error',
                error: {
                    type: 'error',
                    code: e.code ?? 'internal_error',
                    message: e.message,
                    fatal: e.fatal ?? false,
                },
            });
        }
    }

    /**
     * Phase 6:sendSelection 命令入口 -- 把当前编辑器选区作为消息发给 CLI。
     *
     * 行为(对齐验收标准 §2):
     *   - 无 active editor -> 弹 warning,return
     *   - active editor 无选区(isEmpty) -> 弹 warning,return
     *   - 选区文本为空白 -> 弹 warning,return
     *   - 选区有效 -> 调 sendMessage(text) 走统一路径(自动注入 context)
     *
     * 验证逻辑委托给纯逻辑函数 validateSelectionForSend,便于单测覆盖。
     *
     * 这里不通过 webview 中转 -- 命令直接在 host 走 IPC,降低延迟。
     * webview 的用户消息展示:sendMessage 不主动 postMessage 'send' 给自己 -- 因为 webview 端
     * postSend 也会 append user message,host 二次 post 会重复。所以命令路径下用户消息
     * 不会在 webview 显示,只看到 agent 流式输出。后续如需补展示可加 'user_message' 消息类型。
     */
    async sendSelectionFromActiveEditor(): Promise<void> {
        const editor = vscode.window.activeTextEditor;
        if (!editor) {
            vscode.window.showWarningMessage('ClawCode: 无活动编辑器,无法发送选区');
            return;
        }
        const sel = editor.selection;
        let text = '';
        try {
            text = editor.document.getText(sel);
        } catch (err) {
            vscode.window.showErrorMessage(`ClawCode: 读取选区失败 - ${(err as Error).message}`);
            return;
        }
        // 委托给纯逻辑函数判断(便于单测覆盖)
        const verdict = validateSelectionForSend(text, sel.isEmpty);
        if (!verdict.ok) {
            const reason = verdict.reason === 'no_selection'
                ? 'ClawCode: 当前无选区,请先选中代码再发送'
                : 'ClawCode: 选区为空白,无法发送';
            vscode.window.showWarningMessage(reason);
            return;
        }
        await this.sendMessage(text);
    }

    /**
     * Phase 6:更新 webview 上的编辑器上下文状态条。
     *
     * 调用时机:
     *   - activeTextEditor 变化(extension.ts 注册 onDidChangeActiveTextEditor)
     *   - 选区变化(extension.ts 注册 onDidChangeTextEditorSelection)
     *   - webview ready 时(首次推送)
     *
     * 轻量:只发格式化后的字符串,不发整个 context(避免 webview 内存膨胀)。
     */
    updateContextStatus(): void {
        const editor = vscode.window.activeTextEditor;
        const text = formatContextStatus(editor);
        // 把选区文本也带上,让 webview 可以预览(@file 提示需要)
        const selectionText = editor && !editor.selection.isEmpty
            ? (editor.document.getText(editor.selection) || '').slice(0, 200)
            : undefined;
        this.postMessage(
            selectionText
                ? { kind: 'context_status', text, selectionText }
                : { kind: 'context_status', text },
        );
    }

    /**
     * Phase 5:处理 approve 消息 -- 构造 ApproveRequest 发给 CLI。
     *
     * 关键点:
     *   1. 防重复点击 -- 检查 pendingApprovals,已 resolved 的卡片忽略
     *   2. 构造 ApproveRequest(id 自生成,requestId 取自 msg,decision/scope 由 payload 决定)
     *   3. 发送 -> 等 result -> 通知 webview 更新卡片状态(成功 / 失败)
     *
     * 注意:UI 本地乐观更新由 webview 自己做(点击按钮立即禁用),host 收到 result 后只兜底。
     */
    private async handleApprove(requestId: string, ui: UiDecision, reason?: string): Promise<void> {
        if (!this.process) return;
        // 防重复点击:卡片已不在 pendingApprovals 中(已 resolved / 已取消)
        if (!this.pendingApprovals.has(requestId)) {
            this.log(`approve for unknown/expired requestId: ${requestId}`);
            return;
        }
        // 构造 payload -- 反模式检查:不带 Source 字段(D2 决策)
        const payload: ApproveRequestPayload = buildApprovePayload(requestId, ui, reason);
        const approveReqId = `approve-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
        const approveReq: ApproveRequest = {
            id: approveReqId,
            type: 'approve',
            requestId: payload.requestId,
            decision: payload.decision,
            scope: payload.scope,
            ...(payload.reason !== undefined ? { reason: payload.reason } : {}),
        };
        // 记录映射 -- 收到 result 时能查回 inputRequestId
        this.approveReqIdToInputReqId.set(approveReqId, requestId);
        // 乐观更新:先从 pendingApprovals 移除,防止用户重复点击
        this.pendingApprovals.delete(requestId);
        try {
            const result = await this.process.send(approveReq);
            // 成功:handleResult 已经处理通知,这里不重复
            // 但 handleResult 只在 result.ok=false 时推 approval_resolved error;
            // result.ok=true 时不推(让 webview 本地乐观更新生效)
            void result;
        } catch (err) {
            // send 异常(进程级 / 超时)-- 通知 webview 把卡片状态改回 pending
            this.approveReqIdToInputReqId.delete(approveReqId);
            const e = err as Error & { code?: string };
            const errMsg = e.message || '审批请求发送失败';
            this.postMessage({
                kind: 'approval_resolved',
                requestId,
                outcome: 'error',
                message: `[${e.code ?? 'internal_error'}] ${errMsg}`,
            });
            // 重新加入 pendingApprovals -- 允许用户重试
            // 注:这里不重新加,因为卡片在 webview 上已经被乐观标记为"已批准/已拒绝"。
            // 用户看到 error 提示后会手动重置或重试。
        }
    }

    /**
     * Phase 5:处理 view_diff 消息 -- 读原文件 + 构造 diff 内容 + 调 vscode.diff。
     *
     * 关键点:
     *   1. 读原文件用 vscode.workspace.fs.readFile(失败时左边置空)
     *   2. 构造 Untitled Uri(clawcode-diff scheme,内容存 query 参数)
     *   3. 调 vscode.commands.executeCommand('vscode.diff', leftUri, rightUri, title)
     *
     * 不抛异常 -- 任何失败都给用户提示(vscode.window.showWarningMessage)。
     */
    private async handleViewDiff(toolName: string, argsJson: string): Promise<void> {
        try {
            // vscode.workspace.fs.readFile 返回 Thenable,这里 wrap 成 Promise 以对齐 ReadFileFn 签名
            const readFileFn = (filePath: string) => Promise.resolve(
                vscode.workspace.fs.readFile(vscode.Uri.file(filePath)),
            );
            const preview = await prepareDiffPreview(
                toolName,
                argsJson,
                readFileFn,
            );
            if (!preview) {
                vscode.window.showWarningMessage(
                    `ClawCode: ${toolName} 不支持 diff 预览(仅 EditFile/WriteFile 支持)`,
                );
                return;
            }
            // 构造 Untitled Uri -- clawcode-diff scheme,内容由 TextDocumentContentProvider 提供
            const leftUri = buildClawcodeDiffUri('left', preview.filePath, preview.leftContent);
            const rightUri = buildClawcodeDiffUri('right', preview.filePath, preview.rightContent);
            const title = `ClawCode Diff: ${preview.filePath}`;
            await vscode.commands.executeCommand('vscode.diff', leftUri, rightUri, title);
        } catch (err) {
            const e = err as Error;
            vscode.window.showErrorMessage(`ClawCode: 打开 diff 视图失败 - ${e.message}`);
        }
    }

    /**
     * 处理 webview 端的 "历史" 按钮:
     *   1) 发 list_sessions 给 CLI,等 sessions_listed 事件被 process 缓存
     *   2) 从 process.getLastSessions() 读最新列表
     *   3) 弹 VSCode QuickPick(顶部放"新会话"选项)
     *   4) 选了历史会话 -> 发 resume;成功 -> 通知 webview 清空 + 显示"已加载"
     *
     * 协议路径(list_sessions / resume)对齐 docs/ipc-protocol.md §3.7-§3.8。
     * 反模式:不校验 session id(CLI 已做 name 退化匹配)。
     */
    private async handleOpenHistory(): Promise<void> {
        if (!this.process) {
            vscode.window.showWarningMessage('ClawCode: 进程未就绪,无法列出会话');
            return;
        }
        // 防御性 state 检查:webview 端已禁用按钮,但 webview 状态可能滞后
        // (重连 / 状态推送延迟),host 端再把一道关,避免触发 not_ready reject
        if (this.process.currentState !== 'ready') {
            vscode.window.showWarningMessage(
                `ClawCode: 进程未就绪 (state=${this.process.currentState}),请等待连接完成后再试`,
            );
            this.log(`handleOpenHistory aborted: process state=${this.process.currentState} (not ready)`);
            return;
        }
        // 1) 发 list_sessions -- sessions_listed 事件由 process 缓存到 _lastSessions
        const listReq: ListSessionsRequest = {
            id: `list-${Date.now()}`,
            type: 'list_sessions',
        };
        const listResult = await this.process.send(listReq);
        if (!listResult.ok) {
            vscode.window.showErrorMessage(
                `ClawCode: 列出会话失败 - ${listResult.error?.message ?? '未知错误'}`,
            );
            return;
        }
        // 2) 取最近一次 list 的结果(由 ClawCodeProcess.sessions_listed 事件 handler 缓存)
        const sessions = this.process.getLastSessions();
        if (sessions.length === 0) {
            vscode.window.showInformationMessage('ClawCode: 暂无已保存会话');
            return;
        }
        // 3) 弹 QuickPick -- 历史会话列表在顶部(主流聊天工具惯例),底部留"新会话"
        //    用 Separator kind 把两组视觉上分开;新会话 = 发 reset 让 CLI 丢弃当前 session
        type PickedItem = vscode.QuickPickItem & { sessionId?: string; isNew?: boolean };
        const items: PickedItem[] = [
            ...sessions.map((s: IpcSessionItem): PickedItem => ({
                label: s.name || s.id.slice(0, 12),
                description: `${s.model} · ${formatBytes(s.sizeBytes)} · ${formatRelativeTime(s.updatedAt)}`,
                sessionId: s.id,
            })),
            { label: '', kind: vscode.QuickPickItemKind.Separator },
            {
                label: '$(add) 新会话',
                description: '开始一个全新的对话(丢弃当前会话)',
                isNew: true,
            },
        ];
        const picked = await vscode.window.showQuickPick(items, {
            title: 'ClawCode 会话',
            placeHolder: '选择要恢复的会话,或选底部"新会话"',
            matchOnDescription: true,
        });
        if (!picked) return; // 用户取消
        if (picked.isNew) {
            // 选"新会话" -> 发 reset 让 CLI 丢弃当前 session + 清空 webview
            const resetReq = { id: `reset-${Date.now()}`, type: 'reset' as const };
            const resetResult = await this.process!.send(resetReq);
            if (!resetResult.ok) {
                vscode.window.showErrorMessage(
                    `ClawCode: 重置失败 - ${resetResult.error?.message ?? '未知错误'}`,
                );
                return;
            }
            this.postMessage({ kind: 'session_loaded', sessionId: 'new', name: '新会话' });
            return;
        }
        if (!picked.sessionId) return; // separator,no-op
        // 4) 发 resume -- IpcLoop 顺序:先发 session_resumed(带 messages),再发 result(ok=true)
        //    所以 send 拿到 result 时,process 已缓存 _lastResumedMessages,可以直接消费
        const resumeReq: ResumeRequest = {
            id: `resume-${Date.now()}`,
            type: 'resume',
            idOrName: picked.sessionId,
        };
        const resumeResult = await this.process.send(resumeReq);
        if (!resumeResult.ok) {
            vscode.window.showErrorMessage(
                `ClawCode: 恢复失败 - ${resumeResult.error?.message ?? '未知错误'}`,
            );
            return;
        }
        // 5) 取缓存的历史消息(此时 process 必然已收到 session_resumed,见上)
        //    messages 是新数组(consume 已清空旧缓存),直接转发给 webview
        const messages = [...this.process.consumeLastResumedMessages()];
        this.postMessage({
            kind: 'session_loaded',
            sessionId: picked.sessionId,
            name: picked.label,
            messages,
        });
    }

    /**
     * 构造 webview HTML -- 从 media/chat.html 读模板,替换占位符。
     *
     * 占位符(对齐 media/chat.html):
     *   {{nonce}}       -- CSP nonce(每次 resolveWebviewView 重新生成)
     *   {{cspSource}}   -- webview.cspSource
     *   {{chatCssUri}}  -- media/chat.css 的 webview URI
     *   {{chatJsUri}}   -- media/chat.js 的 webview URI
     *
     * CSP 策略(对齐 VSCode 推荐):
     *   default-src 'none';
     *   script-src 'nonce-XXX';
     *   style-src 'nonce-XXX';
     *   img-src ${webview.cspSource} https:;
     *   font-src ${webview.cspSource};
     *   connect-src ${webview.cspSource};
     */
    private buildHtml(nonce: string, webview: vscode.Webview, mediaDir: vscode.Uri): string {
        const chatJsUri = webview.asWebviewUri(vscode.Uri.joinPath(mediaDir, 'chat.js'));
        const chatCssUri = webview.asWebviewUri(vscode.Uri.joinPath(mediaDir, 'chat.css'));
        const cspSource = webview.cspSource;
        const htmlPath = vscode.Uri.joinPath(mediaDir, 'chat.html').fsPath;
        let html: string;
        try {
            html = fs.readFileSync(htmlPath, 'utf8');
        } catch (err) {
            // 文件不存在 -- fallback 到内联 HTML(保证 webview 至少能渲染)
            this.log(`failed to read media/chat.html: ${(err as Error).message}`);
            html = FALLBACK_HTML;
        }
        return html
            .replaceAll('{{nonce}}', nonce)
            .replaceAll('{{cspSource}}', cspSource)
            .replaceAll('{{chatCssUri}}', chatCssUri.toString())
            .replaceAll('{{chatJsUri}}', chatJsUri.toString());
    }

    /** dispose 注册的资源(extension.ts deactivate 时调用)。 */
    dispose(): void {
        if (this.diffProviderDisposable) {
            this.diffProviderDisposable.dispose();
            this.diffProviderDisposable = null;
        }
        this.pendingApprovals.clear();
        this.approveReqIdToInputReqId.clear();
        // 清掉 panel 模式注入的 webview 引用(防止后续 postMessage 路由到已 dispose 的 panel)
        this.panelWebview = null;
    }
}

/**
 * 构造 clawcode-diff scheme 的 Uri(给 vscode.diff 用)。
 *
 * Uri 格式:
 *   clawcode-diff://<side>/<base64(filePath)>?c=<base64(content)>
 *
 * TextDocumentContentProvider 用 decodeDiffUriContent(query) 拿内容。
 * side 用 'left' / 'right' 作 authority,只是为了让左右 Uri 不同(否则 VSCode 视为同一文档)。
 */
function buildClawcodeDiffUri(side: 'left' | 'right', filePath: string, content: string): vscode.Uri {
    const sideMark = side === 'left' ? 'L' : 'R';
    const encodedPath = Buffer.from(filePath, 'utf-8').toString('base64');
    const encodedContent = Buffer.from(content, 'utf-8').toString('base64');
    return vscode.Uri.parse(
        `${ChatViewProvider.diffScheme}://${sideMark}/${encodedPath}?c=${encodedContent}`,
    );
}

/** 内联 fallback HTML(对齐 media/chat.html 但无占位符,直接是字符串)。 */
const FALLBACK_HTML = /* html */ `<!DOCTYPE html>
<html lang="zh-CN">
<head>
    <meta charset="UTF-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1.0" />
    <title>ClawCode Chat (fallback)</title>
    <style>
        body { font-family: monospace; padding: 12px; color: #f48771; background: #1e1e1e; }
    </style>
</head>
<body>
    <h1>ClawCode</h1>
    <p>chat.html 模板缺失。请重新安装扩展或检查 media/ 目录。</p>
</body>
</html>`;

/**
 * 生成 32 字节随机 nonce(对齐 VSCode 推荐 base64 编码)。
 * 每次调用产生新值,防复用。
 */
function generateNonce(): string {
    return crypto.randomBytes(16).toString('base64');
}

/** 字节数 -> 人类可读(对齐 VSCode 状态栏习惯,小数 1 位)。 */
function formatBytes(n: number): string {
    if (n < 1024) return `${n} B`;
    if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
    if (n < 1024 * 1024 * 1024) return `${(n / 1024 / 1024).toFixed(1)} MB`;
    return `${(n / 1024 / 1024 / 1024).toFixed(1)} GB`;
}

/** ISO 时间 -> 相对时间("3 分钟前" / "2 小时前" / "刚刚" / "5 天前")。 */
function formatRelativeTime(iso: string): string {
    const t = Date.parse(iso);
    if (Number.isNaN(t)) return iso;
    const diffMs = Date.now() - t;
    if (diffMs < 0) return '刚刚';
    const sec = Math.floor(diffMs / 1000);
    if (sec < 60) return '刚刚';
    const min = Math.floor(sec / 60);
    if (min < 60) return `${min} 分钟前`;
    const hr = Math.floor(min / 60);
    if (hr < 24) return `${hr} 小时前`;
    const day = Math.floor(hr / 24);
    if (day < 30) return `${day} 天前`;
    const mon = Math.floor(day / 30);
    if (mon < 12) return `${mon} 个月前`;
    return `${Math.floor(mon / 12)} 年前`;
}

/** Re-export 让 extension.ts 不用单独导 protocol。 */
export type { IpcEvent };

// Re-export Phase 11 纯逻辑(让测试 / extension.ts 能从 chatViewProvider 入口取,
// 实现仍在 src/wakeupNotification.ts -- 不依赖 vscode,可纯 Node 测试)。
export {
    WAKEUP_NOTIFICATION_TIMEOUT_MS,
    truncateForNotification,
} from './wakeupNotification';
