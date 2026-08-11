/**
 * Phase 4:ClawCode CLI 子进程封装。
 *
 * 职责(对齐 docs/ipc-protocol.md §1 + §8 + 实现约束):
 *   1. spawn clawcode --ipc stdio(shell:false,stdio 管道模式)
 *   2. readline.createInterface 读 stdout NDJSON 行,逐行 decodeEvent 派发
 *   3. stdin 写入加锁(对齐 §1 实现约束第 1 条 "stdout 必须加锁")
 *   4. stderr 转发到独立 OutputChannel(绝不当作协议解析)
 *   5. 进程退出检测 + 崩溃恢复(§8.4 指数退避 1s -> 2s -> 4s,最多 3 次)
 *   6. 优雅退出(§8.3:shutdown 请求 -> 等 5s -> SIGTERM -> 2s -> SIGKILL)
 *
 * 不在本类的职责:
 *   - 握手 hello / hello_ack(交给 extension.ts 协调,本类只暴露 send 接口)
 *   - webview 渲染(交给 chatViewProvider)
 *   - approve / cancel 等业务语义(交给 extension.ts)
 */

import { ChildProcess, spawn } from 'node:child_process';
import { EventEmitter } from 'node:events';
import * as readline from 'node:readline';
import {
    ChunkEvent,
    ErrorEvent,
    HelloAckEvent,
    IpcChatMessage,
    IpcEvent,
    IpcRequest,
    IpcSessionItem,
    ResultEvent,
    SessionResumedEvent,
    SessionsListedEvent,
    WakeupEvent,
} from './protocol';
import {
    decodeEvent,
    encodeRequest,
    isAckEvent,
    ProtocolParseError,
    RequestMatcher,
    RequestTimeoutError,
} from './ndjsonCodec';

/** 进程当前状态(对齐 §8.6 状态机)。 */
export type ProcessState =
    | 'idle'              // 未启动
    | 'starting'          // spawn 后,等 hello_ack
    | 'ready'             // 握手成功,可收发请求
    | 'restarting'        // 崩溃恢复中(指数退避)
    | 'shutting_down'     // 已发 shutdown,等进程退出
    | 'crashed'           // 3 次重启均失败,需要用户介入
    | 'disposed';         // 已 dispose,不再可用

/** 进程事件(给 extension.ts 订阅)。 */
export interface ClawCodeProcessEvents {
    /** 进程状态变化(starting -> ready -> crashed 等)。 */
    stateChanged: (state: ProcessState) => void;
    /** 收到 hello_ack(带 agent 配置快照)。 */
    helloAck: (evt: HelloAckEvent) => void;
    /** 收到流式 chunk 事件(text / reasoning / tool_call / ...)。 */
    chunk: (evt: ChunkEvent) => void;
    /** 收到 trace 事件(用于 trace 面板)。 */
    trace: (evt: Extract<IpcEvent, { type: 'trace' }>) => void;
    /** 收到带 id 的 result(已路由给 RequestMatcher,这里再吐一份给上层观察)。 */
    result: (evt: ResultEvent) => void;
    /** 收到无 id 的 error(协议级错误 / CLI 崩溃前奏)。 */
    error: (evt: ErrorEvent) => void;
    /** 收到其它类型事件(sessions_listed / session_saved / checkpoint_written / compacted)。 */
    misc: (evt: IpcEvent) => void;
    /**
     * Phase 11:收到 wakeup_event(调度子系统 cron / wakeup 到期的 fire-and-forget 通知)。
     * 协议层不带 id,不要求 ack;插件侧自行决定是否 send 出对应 prompt(详见 docs §9)。
     */
    wakeupEvent: (evt: WakeupEvent) => void;
    /** stderr 一行(转发到 OutputChannel,不当作协议数据)。 */
    stderr: (line: string) => void;
    /** 协议解析失败(单行 JSON 解析失败或 type 未知)。 */
    parseError: (err: ProtocolParseError) => void;
}

/**
 * spawn 配置(默认 clawcode --ipc stdio)。
 * 自定义可注入 fake spawn 函数(测试用 -- mock child_process)。
 */
export interface ClawCodeProcessOptions {
    /** CLI 可执行文件路径(默认 'clawcode',依赖 PATH)。 */
    executable: string;
    /** spawn 时传入的 cwd(默认 vscode.workspace.rootPath)。 */
    cwd?: string;
    /** 启动参数(默认 ['--ipc', 'stdio'])。 */
    args?: string[];
    /** 透传给子进程的环境变量(对齐"不要在 settings 出现 ApiKey",只走环境变量)。 */
    env?: NodeJS.ProcessEnv;
    /** 单次 send 请求超时(默认 60s,对齐实现约束第 4 条)。 */
    requestTimeoutMs?: number;
    /** 崩溃重启最大重试次数(对齐 §8.4)。 */
    maxRestartAttempts?: number;
    /** 指数退避基数(默认 1000ms,1 -> 2 -> 4 秒)。 */
    restartBackoffBaseMs?: number;
    /** shutdown 后等待退出的超时(对齐 §8.3,5s)。 */
    shutdownTimeoutMs?: number;
    /** SIGTERM 后再等几秒才 SIGKILL(对齐 §8.3,2s)。 */
    sigkillAfterMs?: number;
    /**
     * 注入自定义 spawn 函数(测试用 -- mock child_process)。
     * 默认走 node:child_process 的 spawn。
     */
    spawnFn?: (cmd: string, args: string[], opts: { cwd?: string; env?: NodeJS.ProcessEnv }) => ChildProcess;
    /** Logger(默认走 vscode.OutputChannel)。 */
    logger?: { appendLine: (msg: string) => void };
}

const DEFAULT_OPTS: Required<Pick<ClawCodeProcessOptions, 'executable' | 'args' | 'requestTimeoutMs' | 'maxRestartAttempts' | 'restartBackoffBaseMs' | 'shutdownTimeoutMs' | 'sigkillAfterMs' | 'spawnFn'>> & Pick<ClawCodeProcessOptions, 'cwd' | 'env' | 'logger'> = {
    executable: 'clawcode',
    args: ['--ipc', 'stdio'],
    requestTimeoutMs: 300_000,
    maxRestartAttempts: 3,
    restartBackoffBaseMs: 1_000,
    shutdownTimeoutMs: 5_000,
    sigkillAfterMs: 2_000,
    spawnFn: (cmd, args, opts) => spawn(cmd, args, {
        cwd: opts.cwd,
        env: opts.env,
        stdio: ['pipe', 'pipe', 'pipe'],
        shell: false,
        // Windows 上显式 windowsHide:true,避免弹出控制台窗口
        windowsHide: true,
    }) as ChildProcess,
    cwd: undefined,
    env: undefined,
    logger: undefined,
};

/**
 * ClawCode CLI 子进程封装。
 *
 * 事件驱动模型:
 *   - EventEmitter 暴露 stateChanged / helloAck / chunk / trace / result / error / misc / stderr / parseError
 *   - send(req) 返回 Promise<ResultEvent>(对齐 §3 result 回执);超时 reject
 *   - 流式事件(chunk / trace)经 EventEmitter 直接派发
 *   - error 不带 id 时经 EventEmitter 'error' 派发(不做 Promise reject,因为没有对应请求)
 *
 * 关键不变量:
 *   - stdin 写入加锁(同 §1 实现约束 "stdout 必须加锁",插件侧 stdin 同理)
 *   - 任何 Promise reject 都是 PendingRequestError(有 code + fatal),便于上层分级
 *   - dispose 后再调用 send 会 reject 'process_disposed' 错误
 */
export class ClawCodeProcess extends EventEmitter {
    private child: ChildProcess | null = null;
    private stdoutRl: readline.Interface | null = null;
    private stderrRl: readline.Interface | null = null;
    private state: ProcessState = 'idle';
    private readonly matcher: RequestMatcher;
    private restartAttempts = 0;
    private restartTimer: NodeJS.Timeout | null = null;
    private disposed = false;
    private stdinWriteLock: Promise<void> = Promise.resolve();
    private options: Required<ClawCodeProcessOptions>;
    /**
     * 最近一次 sessions_listed 事件的会话列表(list_sessions 请求的回执)。
     * 供 ChatViewProvider.handleOpenHistory 弹 QuickPick 时取数。
     * 重启 / 重新 list 时会被覆盖。
     */
    private _lastSessions: IpcSessionItem[] = [];
    /**
     * 最近一次 session_resumed 事件携带的历史消息(在对应 result 到达前缓存)。
     * 顺序保证(对齐 IpcLoop.HandleResumeAsync):session_resumed 先到,result 后到。
     * handleOpenHistory 拿到 result(ok)后,从这个 getter 拉消息推 webview。
     */
    private _lastResumedMessages: IpcChatMessage[] = [];

    constructor(options: ClawCodeProcessOptions = { executable: 'clawcode' }) {
        super();
        // 合并默认选项
        this.options = {
            ...DEFAULT_OPTS,
            ...options,
        } as Required<ClawCodeProcessOptions>;
        this.matcher = new RequestMatcher(this.options.requestTimeoutMs);
    }

    /** 当前状态(只读)。 */
    get currentState(): ProcessState {
        return this.state;
    }

    /** 当前重启次数(测试用)。 */
    get restartCount(): number {
        return this.restartAttempts;
    }

    /** 启动子进程(spawn + 接 stdout/stderr readline)。重复调用幂等:已启动直接返回。 */
    start(): void {
        if (this.disposed) throw new Error('ClawCodeProcess disposed');
        if (this.child) return; // 已启动
        this.spawnChild();
    }

    /** 暴露 RequestMatcher 让测试驱动(不直接给业务用)。 */
    getMatcherForTest(): RequestMatcher {
        return this.matcher;
    }

    /**
     * 取最近一次 sessions_listed 事件的会话列表。
     * 初始为空数组,首次 list_sessions 请求收到回执后才填充。
     * ChatViewProvider.handleOpenHistory 用这个弹 QuickPick,避免再发一次 list_sessions。
     */
    getLastSessions(): readonly IpcSessionItem[] {
        return this._lastSessions;
    }

    /**
     * 取最近一次 session_resumed 事件携带的历史消息。
     * ChatViewProvider.handleOpenHistory 在 resume 拿到 result(ok)后调用,
     * 拿到消息推 webview 渲染,然后清空(防止下次 send 后误用旧数据)。
     * 顺序保证:session_resumed 一定在 result 之前到达(IpcLoop 写 stdout 顺序固定)。
     */
    consumeLastResumedMessages(): readonly IpcChatMessage[] {
        const msgs = this._lastResumedMessages;
        this._lastResumedMessages = [];
        return msgs;
    }

    /**
     * 等待子进程退出(resolve void)。已退出立即 resolve,disposed 后永不 resolve。
     * ChatPanel.dispose 用这个做 "shutdown -> 等 exit" 同步。
     */
    waitForProcessExit(): Promise<void> {
        if (!this.child || this.child.exitCode !== null || this.child.killed) {
            return Promise.resolve();
        }
        return new Promise<void>((resolve) => {
            const onExit = () => { resolve(); };
            this.child?.once('exit', onExit);
        });
    }

    /**
     * 强制 kill 子进程(不经过 shutdown 握手)。ChatPanel.dispose 在
     * shutdown 超时后调用这个兜底。
     */
    kill(signal: NodeJS.Signals = 'SIGKILL'): boolean {
        if (!this.child) return false;
        try {
            return this.child.kill(signal);
        } catch {
            return false;
        }
    }

    /**
     * 发送请求,等 result 回执。
     * - 握手前 / disposing 中调用:reject 'not_ready'
     * - 已 dispose:reject 'process_disposed'
     * - 60s 超时:reject 'request_timeout'
     * - 收到 result(ok=true):resolve(result)
     * - 收到 result(ok=false):reject PendingRequestError(fatal 取 error.fatal)
     *
     * 特例:hello 走 hello_ack 不走 result(协议 §2.3),所以 send(hello)
     * 内部监听 helloAck 事件 resolve,而非走 matcher。10s 超时(对齐 extension.ts
     * 的握手超时;不长不短,够 CLI 启动又不过分长等)。
     */
    send<T extends IpcRequest & { id: string }>(req: T): Promise<ResultEvent> {
        if (this.disposed) {
            return Promise.reject(makeErr('process_disposed', 'process disposed', true));
        }
        if (this.state !== 'ready' && req.type !== 'hello') {
            // hello 是握手请求,允许在 starting 状态下发送
            return Promise.reject(makeErr('not_ready', `process state=${this.state}, expected ready`, false));
        }
        if (this.state === 'starting' && req.type !== 'hello') {
            return Promise.reject(makeErr('not_ready', 'hello handshake required before any other request', false));
        }
        // hello 特例:走 hello_ack,不走 result -> 不 register matcher
        if (req.type === 'hello') {
            return this.sendHello(req);
        }
        const promise = this.matcher.register<ResultEvent>(req.id);
        this.writeLine(req).catch((err) => {
            // stdin 写失败:取消 pending Promise 并 reject
            this.matcher.cancel(req.id, 'io_error', `stdin write failed: ${(err as Error).message}`, true);
        });
        return promise;
    }

    /**
     * hello 握手专用路径:监听 helloAck 事件 resolve,10s 超时。
     * 不走 matcher(协议 §2.3 规定 hello_ack 是独立事件,不引用请求 id)。
     */
    private sendHello(req: IpcRequest & { id: string }): Promise<ResultEvent> {
        return new Promise<ResultEvent>((resolve, reject) => {
            const timer = setTimeout(() => {
                cleanup();
                reject(makeErr('request_timeout', 'hello handshake timed out after 10s', false));
            }, 10_000);
            if (typeof timer.unref === 'function') timer.unref();
            const onAck = () => {
                cleanup();
                // hello 没有真正的 result 回执,这里伪造一个 ok=true 的 ResultEvent
                // 让 send 接口语义统一(调用方只看 ok 字段)
                resolve({ type: 'result', id: req.id, ok: true });
            };
            const onCrash = (state: ProcessState) => {
                if (state === 'crashed' || state === 'disposed' || state === 'shutting_down') {
                    cleanup();
                    reject(makeErr('process_exited', `process ${state} during hello handshake`, true));
                }
            };
            const onFatalError = (evt: ErrorEvent) => {
                if (evt.fatal) {
                    cleanup();
                    reject(makeErr(evt.code, `hello handshake failed: ${evt.message}`, true));
                }
            };
            const cleanup = () => {
                clearTimeout(timer);
                this.off('helloAck', onAck);
                this.off('stateChanged', onCrash);
                this.off('error', onFatalError);
            };
            this.on('helloAck', onAck);
            this.on('stateChanged', onCrash);
            this.on('error', onFatalError);
            this.writeLine(req).catch((err) => {
                cleanup();
                reject(makeErr('io_error', `stdin write failed: ${(err as Error).message}`, true));
            });
        });
    }

    /**
     * 写一行 NDJSON 到 stdin,加锁串行化(对齐 §1 实现约束第 1 条)。
     * 不持锁的写入在并发 send 时可能半行交错。
     */
    private writeLine(req: IpcRequest): Promise<void> {
        const line = encodeRequest(req);
        const next = this.stdinWriteLock.then(() => {
            return new Promise<void>((resolve, reject) => {
                if (!this.child || !this.child.stdin) {
                    reject(new Error('stdin not available'));
                    return;
                }
                // 显式写 \n(不依赖 EOL,Windows 上 \r\n 会破坏 NDJSON)
                this.child.stdin.write(line, 'utf8', (err) => {
                    if (err) reject(err);
                    else resolve();
                });
            });
        });
        // 串行化锁:把异常也吃掉,避免下一次 write 卡在 rejected chain
        this.stdinWriteLock = next.catch(() => { /* swallow; 错误已在 send 处 reject */ });
        return next;
    }

    /** 内部:spawn 子进程 + 接 stdout/stderr readline + 注册 exit/close 监听。 */
    private spawnChild(): void {
        this.setState('starting');
        const opts = this.options;
        const spawnOpts: { cwd?: string; env?: NodeJS.ProcessEnv } = {};
        if (opts.cwd) spawnOpts.cwd = opts.cwd;
        if (opts.env) spawnOpts.env = opts.env;
        this.log(`[spawn] ${opts.executable} ${opts.args.join(' ')} (cwd=${opts.cwd ?? '<inherit>'})`);
        const child = opts.spawnFn(opts.executable, opts.args, spawnOpts);
        this.child = child;

        if (child.stdout) {
            this.stdoutRl = readline.createInterface({ input: child.stdout });
            this.stdoutRl.on('line', (line) => this.handleStdoutLine(line));
        }
        if (child.stderr) {
            this.stderrRl = readline.createInterface({ input: child.stderr });
            this.stderrRl.on('line', (line) => {
                // stderr 永不当作协议解析;转发给上层(对齐 §1.5 / §1.6)
                this.emit('stderr', line);
            });
        }
        child.on('exit', (code, signal) => this.handleExit(code, signal));
        child.on('error', (err) => {
            // spawn 失败 / 进程级错误
            this.log(`[child.error] ${err.message}`);
            this.emit('error', makeErrorEvent('io_error', `child process error: ${err.message}`, true) as ErrorEvent);
            // 等价于异常退出,触发重启路径
            this.handleExit(1, null);
        });
    }

    /** stdout 单行处理:decode -> 派发对应 EventEmitter + 路由 result 给 matcher。 */
    private handleStdoutLine(line: string): void {
        // 空行忽略(协议容错,虽然 readline 一般不返回空行)
        if (line.length === 0) return;
        let evt: IpcEvent;
        try {
            evt = decodeEvent(line);
        } catch (err) {
            if (err instanceof ProtocolParseError) {
                this.emit('parseError', err);
                return;
            }
            // 不该发生:JSON.parse 的错已被 decodeEvent 包装
            this.emit('parseError', new ProtocolParseError(`unexpected: ${(err as Error).message}`, line));
            return;
        }
        // 按 type 派发
        switch (evt.type) {
            case 'hello_ack':
                // 握手成功 -> ready
                this.setState('ready');
                this.restartAttempts = 0;
                this.emit('helloAck', evt);
                break;
            case 'result':
                if (isAckEvent(evt)) {
                    this.matcher.routeResult(evt);
                }
                this.emit('result', evt);
                break;
            case 'chunk':
                this.emit('chunk', evt);
                break;
            case 'trace':
                this.emit('trace', evt);
                break;
            case 'error':
                this.emit('error', evt);
                // fatal error -> 触发重启(§5.1)
                if (evt.fatal) {
                    this.log(`[fatal error] code=${evt.code} msg=${evt.message}`);
                    // 不直接 kill,等进程自己 exit;若不 exit,外部 deactivate 会清
                }
                break;
            case 'session_saved':
            case 'sessions_listed':
            case 'session_resumed':
            case 'checkpoint_written':
            case 'compacted':
                // sessions_listed 时把会话列表缓存到 _lastSessions(供 handleOpenHistory 取)
                // session_resumed 时把历史消息缓存到 _lastResumedMessages(等 result 来了再消费)
                if (evt.type === 'sessions_listed') {
                    this._lastSessions = (evt as SessionsListedEvent).sessions;
                } else if (evt.type === 'session_resumed') {
                    this._lastResumedMessages = (evt as SessionResumedEvent).messages;
                }
                this.emit('misc', evt);
                break;
            case 'wakeup_event': {
                // Phase 11:调度子系统 fire-and-forget 通知(详见 docs §9)。
                // 不带 id,不要求 ack;由 chatViewProvider 自行决定弹窗 / send 路径。
                // 字段(prompt / sourceId / kind)由 protocol.ts WakeupEvent 守卫。
                this.emit('wakeupEvent', evt as WakeupEvent);
                break;
            }
            default:
                // 类型守卫已穷举,这里不应该到达
                this.log(`[unknown event] ${line}`);
                break;
        }
    }

    /** 进程退出处理:非主动 shutdown -> 走崩溃恢复。 */
    private handleExit(code: number | null, signal: NodeJS.Signals | null): void {
        this.log(`[child.exit] code=${code} signal=${signal}`);
        // 清理 readline + child 引用
        this.cleanupProcessHandles();
        if (this.state === 'shutting_down' || this.state === 'disposed') {
            // 主动退出路径:不重启,改 disposed(若未 dispose)
            if (this.state !== 'disposed') this.setState('disposed');
            this.matcher.disposeAll('process_exited', `CLI exited (code=${code})`);
            return;
        }
        // 非主动退出 -> 崩溃恢复
        this.matcher.disposeAll('process_crashed', `CLI crashed (code=${code} signal=${signal})`);
        this.tryRestart();
    }

    /** 崩溃恢复(§8.4 指数退避)。 */
    private tryRestart(): void {
        if (this.disposed) {
            this.setState('disposed');
            return;
        }
        if (this.restartAttempts >= this.options.maxRestartAttempts) {
            this.log(`[restart] max attempts (${this.options.maxRestartAttempts}) reached, giving up`);
            this.setState('crashed');
            return;
        }
        this.restartAttempts += 1;
        const backoffMs = this.options.restartBackoffBaseMs * Math.pow(2, this.restartAttempts - 1);
        this.setState('restarting');
        this.log(`[restart] attempt ${this.restartAttempts}/${this.options.maxRestartAttempts} in ${backoffMs}ms`);
        this.restartTimer = setTimeout(() => {
            this.restartTimer = null;
            if (this.disposed) return;
            try {
                this.spawnChild();
            } catch (err) {
                this.log(`[restart] spawn failed: ${(err as Error).message}`);
                this.tryRestart();
            }
        }, backoffMs);
        // 不阻塞进程退出
        if (typeof this.restartTimer.unref === 'function') this.restartTimer.unref();
    }

    /** 优雅退出(§8.3):shutdown -> 5s -> SIGTERM -> 2s -> SIGKILL。 */
    async shutdown(): Promise<void> {
        if (!this.child || this.state === 'disposed' || this.state === 'shutting_down') {
            return;
        }
        this.setState('shutting_down');
        // 1) 尝试发 shutdown 请求(不等回执,因为可能已经在 disposing)
        try {
            // 不通过 matcher register -- 我们要的是进程退出,不是 result
            const shutdownReq: IpcRequest = { type: 'shutdown', id: `shutdown-${Date.now()}` } as IpcRequest;
            await this.writeLine(shutdownReq).catch(() => { /* swallow */ });
        } catch {
            // 写失败:跳过 shutdown 请求,直接走 SIGTERM
        }
        // 2) 等 shutdownTimeoutMs(默认 5s)
        await this.waitForExit(this.options.shutdownTimeoutMs);
        if (!this.child) return;
        // 3) SIGTERM
        this.log('[shutdown] sending SIGTERM');
        try { this.child.kill('SIGTERM'); } catch { /* swallow */ }
        await this.waitForExit(this.options.sigkillAfterMs);
        if (!this.child) return;
        // 4) SIGKILL
        this.log('[shutdown] sending SIGKILL');
        try { this.child.kill('SIGKILL'); } catch { /* swallow */ }
        await this.waitForExit(1_000);
    }

    /** 等待进程退出,最多 timeoutMs。退出返回 true,超时返回 false。 */
    private waitForExit(timeoutMs: number): Promise<boolean> {
        if (!this.child || this.child.exitCode !== null || this.child.killed) {
            return Promise.resolve(true);
        }
        return new Promise<boolean>((resolve) => {
            const timer = setTimeout(() => {
                cleanup();
                resolve(false);
            }, timeoutMs);
            if (typeof timer.unref === 'function') timer.unref();
            const onExit = () => {
                cleanup();
                resolve(true);
            };
            const cleanup = () => {
                clearTimeout(timer);
                this.child?.removeListener('exit', onExit);
            };
            this.child?.once('exit', onExit);
        });
    }

    /** 销毁:不再可用。清所有 pending Promise + kill 子进程。 */
    async dispose(): Promise<void> {
        if (this.disposed) return;
        this.disposed = true;
        if (this.restartTimer) {
            clearTimeout(this.restartTimer);
            this.restartTimer = null;
        }
        // 清所有 pending Promise
        this.matcher.disposeAll('process_disposed', 'process disposed');
        // 优雅退出(走 shutdown 路径,但超时后会 SIGKILL)
        await this.shutdown();
        this.cleanupProcessHandles();
        this.setState('disposed');
    }

    /** 清理 readline + child 引用(不 kill 进程)。 */
    private cleanupProcessHandles(): void {
        try { this.stdoutRl?.close(); } catch { /* swallow */ }
        try { this.stderrRl?.close(); } catch { /* swallow */ }
        this.stdoutRl = null;
        this.stderrRl = null;
        this.child = null;
    }

    private setState(state: ProcessState): void {
        if (this.state === state) return;
        this.state = state;
        this.emit('stateChanged', state);
    }

    private log(msg: string): void {
        this.options.logger?.appendLine(msg);
    }
}

// ============================================================
// 辅助构造函数
// ============================================================

/** 构造 PendingRequestError 实例(无 class,直接用对象满足接口)。 */
function makeErr(code: string, message: string, fatal: boolean): Error & { code: string; fatal: boolean } {
    const err = new Error(message) as Error & { code: string; fatal: boolean };
    err.code = code;
    err.fatal = fatal;
    err.name = 'RequestError';
    return err;
}

/** 构造 IPC error 事件(对齐 ErrorEvent schema)。 */
function makeErrorEvent(code: string, message: string, fatal: boolean): ErrorEvent {
    return { type: 'error', code, message, fatal };
}

/** Re-export 让测试方便导入。 */
export { RequestMatcher, RequestTimeoutError, ProtocolParseError };
