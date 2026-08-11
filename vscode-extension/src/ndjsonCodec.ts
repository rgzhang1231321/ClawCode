/**
 * Phase 4:NDJSON 编解码 + id-based promise matching。
 *
 * 对齐 docs/ipc-protocol.md §1 wire 格式:
 *   - 每行一个 JSON 对象,行尾 \n(LF,不用 CRLF)
 *   - UTF-8 无 BOM
 *   - 空行忽略
 *   - 顶层用 type 字段做 discriminated union(对齐 C# JsonPolymorphic)
 *
 * 以及 §6.2 / §6 实现约束:
 *   - 反序列化时 type 不在已知列表走抛协议级错误(bad_json 等)
 *   - id-based promise matching:outbound request 生成 id,inbound result 按 id 解 promise
 */

import {
    IpcEvent,
    IpcRequest,
    IpcRequestBase,
    EventType,
    RequestType,
} from './protocol';

// ============================================================
// 编码:outbound request -> NDJSON 行
// ============================================================

/**
 * 把 IpcRequest 序列化成单行 NDJSON。
 * - JSON 紧凑输出(不缩进)
 * - 末尾追加 \n(LF,Windows 上显式写 \n,不依赖 EOL)
 *
 * 关键:type 字段必须排在 JSON 第一位。
 * .NET 的 System.Text.Json 多态反序列化(JsonPolymorphic + TypeDiscriminatorPropertyName)
 * 在读到非首位 discriminator 时会抛 NotSupportedException("must specify a type discriminator")。
 * 这里手工把 type 提到首位,保证 C# IpcProtocolReader 能正确分派到 HelloRequest / SendRequest 等。
 */
export function encodeRequest(req: IpcRequest): string {
    const { type, ...rest } = req;
    const reordered: Record<string, unknown> = { type, ...rest };
    return JSON.stringify(reordered) + '\n';
}

// ============================================================
// 解码:inbound NDJSON 流 -> 逐行解出 IpcEvent
// ============================================================

/**
 * 把一个 stdout 字符串缓冲区切成行(保持最后不完整部分在余量里)。
 * 纯算法,不解析 JSON,只切行;返回:完整行数组 + 余量字符串。
 *
 * NDJSON 约定:对象内不得出现裸露的换行符(字符串里的 \n 必须转义成 \\n,
 *   JSON 标准行为)。所以直接按 \n 切行是安全的 -- 不会出现"半行 JSON"。
 *
 * 余量(buffered)用于处理 readline 还没读完一行的尾部 buffer,下次 chunk 来时续上。
 */
export function splitLines(buffer: string, chunk: string): { lines: string[]; rest: string } {
    const combined = buffer + chunk;
    const parts = combined.split('\n');
    // split 后最后一项要么是 ""(本次 chunk 正好 \n 结尾),要么是不完整行(下次的 rest)
    const rest = parts.pop() ?? '';
    // 过滤空行 -- 协议容错(对齐 IpcProtocolReader 空行忽略)
    const lines = parts.filter((l) => l.length > 0);
    return { lines, rest };
}

// ============================================================
// 类型守卫 & 反序列化
// ============================================================

/** 顶层 type 字段是否在已知事件列表里。 */
function isKnownEventType(t: unknown): t is EventType {
    if (typeof t !== 'string') return false;
    const known: EventType[] = [
        'hello_ack',
        'chunk',
        'trace',
        'session_saved',
        'sessions_listed',
        'session_resumed',
        'checkpoint_written',
        'compacted',
        'result',
        'error',
        'wakeup_event',
    ];
    return known.includes(t as EventType);
}

/** 顶层 type 字段是否在已知请求列表里。 */
function isKnownRequestType(t: unknown): t is RequestType {
    if (typeof t !== 'string') return false;
    const known: RequestType[] = [
        'hello',
        'send',
        'cancel',
        'reset',
        'approve',
        'save',
        'resume',
        'list_sessions',
        'checkpoint',
        'compact',
        'shutdown',
    ];
    return known.includes(t as RequestType);
}

/**
 * 反序列化单行 JSON -> IpcEvent。
 * 不认识 type 走抛 ProtocolParseError,让调用方决定走 bad_json error 还是直接忽略。
 */
export function decodeEvent(line: string): IpcEvent {
    let raw: unknown;
    try {
        raw = JSON.parse(line);
    } catch (ex) {
        throw new ProtocolParseError(`bad JSON: ${(ex as Error).message}`, line);
    }
    if (!raw || typeof raw !== 'object') {
        throw new ProtocolParseError('top-level value is not an object', line);
    }
    const t = (raw as { type?: unknown }).type;
    if (!isKnownEventType(t)) {
        throw new ProtocolParseError(`unknown event type: ${String(t)}`, line);
    }
    // 已知 type -> 直接断言。运行时未知字段忽略(JSON 默认行为),可选字段走可选读写。
    return raw as IpcEvent;
}

// ============================================================
// ID-based promise matching(§3 实现约束第 4 条)
// ============================================================

/**
 * 维护 outbound request id -> Promise 的映射。
 *
 * 协议规则(对齐 docs/ipc-protocol.md §3 + C# IpcProtocolWriter/IpcLoop):
 *   - 发送端 send() 给每条请求生成 id(下游调用方可显式传或让生成器自增)
 *   - 接收端收到 result(id=...) 时按 id 查找回调 Promise 并 resolve/reject
 *   - 流式事件不带 id,通过 onStreamEvent 直接派发
 *   - error 不带 id,表示协议级错误,踢所有 pending 或派发给 onProtocolError
 *
 * 超时(默认 60s)未回 result 自动 reject -- 防止插件漏接死等。
 */
export interface PendingRequestError extends Error {
    /** 是否 fatal 错误(L3 决策:fatal -> 触发重启,否则只提示用户)。 */
    fatal: boolean;
    /** 错误 code(对齐 ErrorCode);无则给 'internal_error'。 */
    code: string;
}

export class RequestTimeoutError extends Error {
    readonly code = 'request_timeout';
    readonly fatal = false;
    constructor(message: string) {
        super(message);
        this.name = 'RequestTimeoutError';
    }
}

/** 给 IpcRequest 注入 id 字段(返回新对象,不修改入参)。 */
export function withId<T extends IpcRequestBase>(req: Omit<T, 'id'>, id: string): T {
    return { ...(req as object), id } as T;
}

/** 生成自增 id(可换 UUID:UUID 也行,但自增更易 debug)。 */
let _seq = 0;
export function nextRequestId(prefix = 'req'): string {
    _seq += 1;
    // 时间戳 + 序号,避免重启后撞 id
    return `${prefix}-${Date.now()}-${_seq}`;
}

/**
 * request matcher:每次 send 时把对应 Promise 注册上,
 * 收到 result(id=...) 时按 id 找到并 resolve/reject。
 *
 * 关闭时清理所有未决 Promise(用 ProcessExitError 拒绝,避免 webview 死等)。
 */
export class RequestMatcher {
    private readonly pending = new Map<string, { resolve: (v: IpcEvent) => void; reject: (e: PendingRequestError) => void; timer: NodeJS.Timeout }>();
    private nextTimer: NodeJS.Timeout | null = null;

    constructor(
        private readonly timeoutMs: number = 60_000,
        /** 周期性清理过期 timer(默认 5s 一次);测试可设 0 关闭。 */
        private readonly sweeperMs: number = 5_000,
    ) {
        if (this.sweeperMs > 0) {
            this.nextTimer = setInterval(() => this.sweep(), this.sweeperMs);
            // 不阻塞进程退出
            if (typeof this.nextTimer.unref === 'function') this.nextTimer.unref();
        }
    }

    /** 注册新请求,返回 Promise<T>。 */
    register<T extends IpcEvent>(id: string): Promise<T> {
        return new Promise<T>((resolve, reject) => {
            const timer = setTimeout(() => {
                if (this.pending.delete(id)) {
                    const err = new RequestTimeoutError(`request ${id} timed out after ${this.timeoutMs}ms`);
                    reject(err as unknown as PendingRequestError);
                }
            }, this.timeoutMs);
            // 不阻塞进程退出(timer 触发由 setTimeout 自身计时,无需阻塞主事件循环)
            if (typeof timer.unref === 'function') timer.unref();
            this.pending.set(id, {
                resolve: resolve as (v: IpcEvent) => void,
                reject: reject as (e: PendingRequestError) => void,
                timer,
            });
        });
    }

    /**
     * 把 inbound result 路由给对应 pending Promise。
     * - ok=true -> resolve(result)
     * - ok=false 且 error.code 已知 -> reject(以 error.code/message 作 PendingRequestError)
     * - 未找到 id -> 静默丢弃(已经过期 / 取消 / 别的通道重复到达)
     */
    routeResult(result: IpcEvent & { type: 'result' }): boolean {
        const entry = this.pending.get(result.id);
        if (!entry) return false;
        this.pending.delete(result.id);
        clearTimeout(entry.timer);
        if (result.ok) {
            entry.resolve(result);
        } else {
            const detail = result.error ?? { code: 'internal_error', message: 'unknown error', fatal: false };
            const err = new Error(detail.message) as PendingRequestError;
            err.code = detail.code;
            err.fatal = detail.fatal;
            err.name = 'RequestError';
            entry.reject(err);
        }
        return true;
    }

    /** 主动取消某个请求(用于 send cancel)。已结束/未注册的静默返回 false。 */
    cancel(id: string, code = 'canceled', message = 'request canceled', fatal = false): boolean {
        const entry = this.pending.get(id);
        if (!entry) return false;
        this.pending.delete(id);
        clearTimeout(entry.timer);
        const err = new Error(message) as PendingRequestError;
        err.code = code;
        err.fatal = fatal;
        err.name = 'RequestCanceledError';
        entry.reject(err);
        return true;
    }

    /** 进程退出 / matcher 销毁时清空所有未决 Promise。返回被清理的条目数。 */
    disposeAll(reasonCode = 'process_exited', reasonMessage = 'CLI process exited'): number {
        const count = this.pending.size;
        for (const [, entry] of this.pending) {
            clearTimeout(entry.timer);
            const err = new Error(reasonMessage) as PendingRequestError;
            err.code = reasonCode;
            err.fatal = true;
            err.name = 'ProcessExitedError';
            entry.reject(err);
        }
        this.pending.clear();
        if (this.nextTimer) {
            clearInterval(this.nextTimer);
            this.nextTimer = null;
        }
        return count;
    }

    /** 当前未决请求数(测试用)。 */
    get pendingCount(): number {
        return this.pending.size;
    }

    /**
     * 显式遍历所有过期 timer 清除 -- 默认 sweeper interval 已覆盖,
     * 这里只是给测试 / 手动 flush 用。
     * 当前实现是 no-op(timer 由 setTimeout 自然触发),保留接口供未来扩展。
     */
    sweep(): number {
        return 0;
    }
}

/**
 * 协议解析错误的特定子类。
 * 抛出后调用方可以决定:
 *   - 当作 bad_json error 上报给用户并跳过该行(容错)
 *   - 触发 fatal 重启 CLI
 */
export class ProtocolParseError extends Error {
    constructor(message: string, public readonly rawLine: string) {
        super(message);
        this.name = 'ProtocolParseError';
    }
}

/**
 * 把多行 NDJSON 文本逐行反序列化成 IpcEvent。
 * 遇到解析错误走 onError 回调,继续处理下一行(对齐 IpcProtocolReader 容错)。
 */
export function decodeStream(
    text: string,
    onError: (err: ProtocolParseError) => void = () => { /* swallow */ },
): IpcEvent[] {
    const events: IpcEvent[] = [];
    const lines = text.split('\n');
    for (const line of lines) {
        if (line.length === 0) continue;
        try {
            events.push(decodeEvent(line));
        } catch (err) {
            if (err instanceof ProtocolParseError) {
                onError(err);
                continue;
            }
            throw err;
        }
    }
    return events;
}

/** 给定事件 type 是否为带 id 的回执(result)。 */
export function isAckEvent(evt: IpcEvent): evt is IpcEvent & { id: string } {
    if (evt.type !== 'result') return false;
    const id = (evt as unknown as { id?: unknown }).id;
    return typeof id === 'string' && id.length > 0;
}

/**
 * 给 hello 请求构造客户端能力声明(目前为 {},后续可扩展)。
 */
export function emptyClientCapabilities(): object {
    return {};
}

/** 占位导出,让外部消费者能复用 isKnownRequestType(测试用)。 */
export { isKnownEventType, isKnownRequestType };
