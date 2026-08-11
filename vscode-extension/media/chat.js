/**
 * Phase 4 + 5:webview 端聊天 UI 逻辑。
 *
 * 流程:
 *   1. 加载完成后通过 acquireVsCodeApi 拿到 vscode 引用
 *   2. 监听 message 事件(来自 extension host)更新 DOM
 *   3. 用户点发送按钮 -> postMessage({kind:'send', message}) 给 extension host
 *
 * 渲染规则:
 *   - chunk kind=text -> 追加到当前 agent 消息气泡
 *   - chunk kind=reasoning -> 折叠展示(Phase 4 简化为前置"思考:"前缀)
 *   - chunk kind=tool_call -> Phase 5:卡片化展示(工具名 + 参数摘要 + View Diff 按钮)
 *   - chunk kind=tool_result -> 显示工具结果
 *   - chunk kind=usage -> 显示 token 用量(底部状态)
 *   - chunk kind=turn_complete -> 关闭 streaming 光标,允许再次发送
 *   - chunk kind=auto_retry -> 显示 "[Auto-Retry]" 提示
 *   - chunk kind=input_request -> Phase 5:不再渲染(由 approval_card 消息渲染审批卡片)
 *   - approval_card -> Phase 5:展示审批卡片(工具名 + 参数 + Approve/Always/Deny 按钮)
 *   - tool_call_card -> Phase 5:展示工具调用卡片(独立于 chunk.tool_call 透传)
 *   - approval_resolved -> Phase 5:更新审批卡片状态(已批准/已拒绝/错误)
 *   - state -> 更新状态条
 *   - wakeup_event -> Phase 11:渲染非侵入 banner(⏰ / 🔥 header + prompt 预览,不抢焦点)
 *
 * 状态机(approval_card):
 *   pending -> 用户点按钮 -> 本地乐观更新(禁用按钮 + 显示"已批准"/"已拒绝")
 *                         -> postMessage({kind:'approve', ...}) 给 host
 *   pending -> approval_resolved outcome=error -> 恢复 pending 态(允许重试)
 */

// webview 环境,VSCode 注入 acquireVsCodeApi 全局
// 注意:本文件是纯 JS(浏览器直加载),不要在这里写 TypeScript 语法
const vscode = acquireVsCodeApi();

// DOM 引用
const messagesEl = document.getElementById('messages');
const statusEl = document.getElementById('status');
const statusProgressEl = document.getElementById('statusProgress');
const contextStatusEl = document.getElementById('contextStatus');
const inputEl = document.getElementById('input');
const sendBtn = document.getElementById('sendBtn');
const cancelBtn = document.getElementById('cancelBtn');
const resetBtn = document.getElementById('resetBtn');
const historyBtn = document.getElementById('historyBtn');
const composerEl = document.getElementById('composer');

// 状态
let currentAgentMsgEl = null; // 当前 agent 消息气泡(用于流式追加)
let isStreaming = false;       // 是否正在流式输出中

/*
 * 流式进度反馈状态机 -- 让用户看到"对话在动"。
 *
 * 三重信号(对齐主流聊天工具 / Claude Code / Cursor):
 *   1) #statusProgress 进度条(2px,横向循环滑动,CSS animation,无需 JS)
 *   2) #status 文字("🤔 思考中... 3s" / "✍️ 生成中... 12s · 5 块")
 *   3) agent 消息气泡的 .msg-agent-streaming::after ▋ 闪烁光标(已存在)
 *
 * 状态变量:
 *   - streamStartAt:本轮 send 起始时间戳(用于计算已等待秒数)
 *   - streamChunkCount:本轮已收到的 text/reasoning chunk 数(用于显示进度)
 *   - hasFirstTextChunk:false = 思考中(LLM 还没产出第一个 text token),
 *                          true = 生成中(已有 token 进来,显示"生成中")
 *   - streamTimerId:setInterval id(200ms 刷新一次文字)
 *
 * 反模式:
 *   - 不要在 usage chunk 里覆盖状态文字(usage 只是 token 摘要,会让进度条消失感)
 *   - 不要在 input 框做加载动画(已经 disabled 反馈足够,加 spinner 反而乱)
 *   - 不要把进度条做得太显眼(2px 高刚刚好,不抢消息内容)
 */

// Phase 5:审批卡片状态 -- requestId -> { cardEl, status }
// status: 'pending' | 'approved' | 'denied' | 'error'
const approvalCards = new Map();

// ============================================================
// 出站:webview -> extension host
// ============================================================

function postSend(message) {
    if (!message || !message.trim()) return;
    vscode.postMessage({ kind: 'send', message });
    // 立即在 UI 上展示用户消息(不等回执,降低感知延迟)
    appendUserMessage(message);
    inputEl.value = '';
    setStreaming(true);
}

function postCancel() {
    vscode.postMessage({ kind: 'cancel' });
}

function postReset() {
    vscode.postMessage({ kind: 'reset' });
    // 清空消息区
    messagesEl.innerHTML = '';
    currentAgentMsgEl = null;
    approvalCards.clear();
}

// 新会话切换:用户点"历史"按钮 -> 弹 QuickPick 选会话,选完 host 发 session_loaded -> 这里清空
function postOpenHistory() {
    vscode.postMessage({ kind: 'open_history' });
}

// Phase 5:用户点审批按钮 -- 本地乐观更新 + postMessage
function postApprove(requestId, decision) {
    const entry = approvalCards.get(requestId);
    if (!entry || entry.status !== 'pending') {
        // 防重复点击 -- 已 resolved 的卡片忽略
        return;
    }
    // 本地乐观更新:立即禁用按钮 + 显示状态
    const outcome = decision === 'deny' ? 'denied' : 'approved';
    const label = decision === 'deny' ? '已拒绝' : (decision === 'always' ? '已永久批准' : '已批准');
    entry.status = outcome;
    updateApprovalCardUi(requestId, outcome, label);
    // 通知 host
    vscode.postMessage({ kind: 'approve', requestId, decision });
}

// Phase 5:用户点 View Diff 按钮 -- 通知 host 调 vscode.diff
function postViewDiff(toolName, argsJson) {
    vscode.postMessage({ kind: 'view_diff', toolName, argsJson });
}

// ============================================================
// 入站:extension host -> webview
// ============================================================

window.addEventListener('message', (event) => {
    const msg = event.data;
    if (!msg || typeof msg !== 'object') return;
    switch (msg.kind) {
        case 'state':
            updateStatus(msg.state);
            break;
        case 'hello_ack':
            onHelloAck(msg.snapshot);
            break;
        case 'chunk':
            onChunk(msg.chunk);
            break;
        case 'result':
            onResult(msg.result);
            break;
        case 'error':
            onError(msg.error);
            break;
        case 'stderr':
            // Phase 4 不在 UI 上展示 stderr,可在 Output Channel 看
            break;
        case 'approval_card':
            onApprovalCard(msg.card);
            break;
        case 'tool_call_card':
            onToolCallCard(msg.card);
            break;
        case 'approval_resolved':
            onApprovalResolved(msg.requestId, msg.outcome, msg.message);
            break;
        case 'context_status':
            onContextStatus(msg.text, msg.selectionText);
            break;
        case 'wakeup_event':
            // Phase 11:渲染非侵入 banner(⏰ / 🔥 + prompt 预览,不抢焦点,不阻塞)
            onWakeupBanner(msg.evt);
            break;
        case 'session_loaded':
            // 用户在 QuickPick 选了历史会话并 resume 成功 -> 清空消息区 + 渲染历史消息
            renderResumedSession(msg);
            break;
        default:
            console.warn('[ClawCode chat.js] unknown message:', msg);
            break;
    }
});

/**
 * Phase 6:更新 context 状态条 -- 显示当前编辑器文件 + 行范围 + 选区预览。
 *
 * 显示规则:
 *   - text 为 '(无活动文件)' 时 -> 隐藏 contextStatus(让出空间)
 *   - 否则 -> 显示 "Context: <text>" + 可选选区预览(最多 1 行,过长截断)
 */
function onContextStatus(text, selectionText) {
    if (!contextStatusEl) return;
    if (!text || text === '(无活动文件)') {
        contextStatusEl.hidden = true;
        contextStatusEl.classList.add('context-status-empty');
        return;
    }
    contextStatusEl.hidden = false;
    contextStatusEl.classList.remove('context-status-empty');
    // 清空再重建(避免 textContent 累积)
    contextStatusEl.innerHTML = '';
    const prefix = document.createElement('span');
    prefix.className = 'context-status-prefix';
    prefix.textContent = 'Context: ';
    const body = document.createElement('span');
    body.className = 'context-status-body';
    body.textContent = text;
    contextStatusEl.appendChild(prefix);
    contextStatusEl.appendChild(body);
    // 选区预览(若 host 推了 selectionText)
    if (selectionText && selectionText.length > 0) {
        const preview = document.createElement('div');
        preview.className = 'context-status-preview';
        // 截断到 80 字符 + 替换换行符
        const truncated = selectionText.length > 80
            ? selectionText.slice(0, 80) + '…'
            : selectionText;
        preview.textContent = truncated.replace(/\n/g, ' ⏎ ');
        contextStatusEl.appendChild(preview);
    }
}

function updateStatus(state) {
    statusEl.className = `status-${state}`;
    // 按钮可用性:只有 ready 状态才允许发送/操作历史/重置
    // - 修复 process state=starting 时点"历史"按钮触发 not_ready reject 的 bug
    // - cancel 按钮特殊:仅在流式输出中可用(跟之前一致)
    // - sendBtn / inputEl / historyBtn / resetBtn 在 ready 前必须 disabled,避免未握手完成就触发 IPC
    const canSend = state === 'ready' && !isStreaming;
    inputEl.disabled = !canSend;
    sendBtn.disabled = !canSend;
    cancelBtn.disabled = !isStreaming;
    if (historyBtn) historyBtn.disabled = !canSend;
    if (resetBtn) resetBtn.disabled = !canSend;
    // 流式生成中:状态文字由 writeStreamStatus 管,不要让 process state 覆盖
    // 例:用户在等 chunk 时,host 推 'ready' 事件不应让 #status 回到"已就绪"
    if (isStreaming) {
        return;
    }
    statusEl.textContent = stateLabel(state);
}

function stateLabel(state) {
    const map = {
        idle: '未启动',
        starting: '启动中...',
        ready: '已就绪',
        restarting: '重启中...',
        shutting_down: '关闭中...',
        crashed: 'CLI 异常,请重启',
        disposed: '已关闭',
    };
    return map[state] ?? state;
}

function onHelloAck(snapshot) {
    const meta = snapshot?.agentConfigSnapshot;
    if (meta) {
        appendInfoMessage(`已连接: model=${meta.model} endpoint=${meta.endpoint || '(default)'} hasApiKey=${meta.hasApiKey}`);
    }
}

function onChunk(chunk) {
    if (!chunk || typeof chunk !== 'object') return;
    // 推进流式进度反馈(必须在 switch 之前,确保 usage 也能触发 timer 重置?)
    // 注:noteStreamChunk 内部已经做了 isStreaming 守卫 + kind 白名单
    noteStreamChunk(chunk.kind);
    switch (chunk.kind) {
        case 'text':
            ensureAgentMsg();
            appendText(currentAgentMsgEl, chunk.content || '');
            break;
        case 'reasoning':
            // Phase 4 简化:reasoning 当作 italic 文本追加
            ensureAgentMsg();
            appendText(currentAgentMsgEl, `_[思考] ${chunk.content || ''}_\n`);
            break;
        case 'usage':
            // usage chunk 不写 #status -- 避免覆盖进度文字
            // 进度反馈由 setStreaming + writeStreamStatus 管着,跟 usage 互不干扰
            break;
        case 'tool_call':
            // Phase 5:不再用纯文本展示,改由 tool_call_card 消息渲染卡片
            // 这里仍追加一条简短文本(防止消息流断裂,若 tool_call_card 消息丢失有兜底)
            ensureAgentMsg();
            appendText(currentAgentMsgEl, `\n[Tool Call] ${chunk.toolName || '?'}\n`);
            break;
        case 'tool_result':
            ensureAgentMsg();
            const success = chunk.isSuccess ? 'OK' : 'FAIL';
            appendText(currentAgentMsgEl, `[Tool Result ${success}] ${chunk.toolName || '?'}: ${(chunk.resultText || '').slice(0, 500)}\n`);
            break;
        case 'turn_complete':
            finishStreaming();
            break;
        case 'auto_retry':
            appendInfoMessage(`[Auto-Retry] ${chunk.reason || ''}`);
            break;
        case 'input_request':
            // Phase 5:不再渲染提示,审批 UI 由 approval_card 消息驱动
            // (避免双重展示 -- host 端会发 approval_card)
            break;
        default:
            console.warn('[ClawCode chat.js] unknown chunk kind:', chunk.kind);
            break;
    }
    scrollToBottom();
}

function onResult(result) {
    if (!result.ok) {
        const err = result.error || {};
        appendErrorMessage(`请求失败 [${err.code || 'unknown'}]: ${err.message || ''}${err.fatal ? ' (致命)' : ''}`);
    }
    // result 到达意味着本轮结束,关 streaming
    setStreaming(false);
}

function onError(error) {
    appendErrorMessage(`[${error.code || 'error'}] ${error.message || ''}${error.fatal ? ' (致命,请重启 CLI)' : ''}`);
    if (error.fatal) {
        setStreaming(false);
    }
}

// ============================================================
// Phase 5:审批卡片 + 工具调用卡片渲染
// ============================================================

/**
 * 渲染审批卡片 -- 独立于 chunk 流,作为独立 UI 块插入 messages 区。
 *
 * 卡片结构:
 *   <div class="approval-card" data-request-id="...">
 *     <div class="card-header">审批请求: <span class="tool-name">EditFileTool</span></div>
 *     <div class="card-summary">primary 文本</div>
 *     <div class="card-secondary">secondary 文本(若有)</div>
 *     <div class="card-prompt">promptText(若有)</div>
 *     <div class="approval-actions">
 *       <button data-decision="approve">Approve</button>
 *       <button data-decision="always">Always</button>
 *       <button data-decision="deny">Deny</button>
 *       <button class="diff-btn">View Diff</button> (仅 supportsDiff=true)
 *     </div>
 *     <div class="card-status"></div>
 *   </div>
 */
function onApprovalCard(card) {
    if (!card || !card.requestId) return;
    // 若已存在同 requestId 的卡片(理论上不会,但兜底),先移除
    const existing = approvalCards.get(card.requestId);
    if (existing) {
        existing.cardEl.remove();
    }
    const cardEl = document.createElement('div');
    cardEl.className = 'approval-card';
    cardEl.dataset.requestId = card.requestId;

    // header
    const header = document.createElement('div');
    header.className = 'card-header';
    header.textContent = '审批请求: ';
    const toolNameSpan = document.createElement('span');
    toolNameSpan.className = 'tool-name';
    toolNameSpan.textContent = card.toolName || '(unknown)';
    header.appendChild(toolNameSpan);
    cardEl.appendChild(header);

    // summary primary
    const summary = card.summary || {};
    if (summary.primary) {
        const prim = document.createElement('div');
        prim.className = 'card-summary';
        prim.textContent = summary.primary;
        cardEl.appendChild(prim);
    }
    // summary secondary
    if (summary.secondary) {
        const sec = document.createElement('div');
        sec.className = 'card-secondary';
        sec.textContent = summary.secondary;
        cardEl.appendChild(sec);
    }
    // promptText
    if (card.promptText) {
        const prompt = document.createElement('div');
        prompt.className = 'card-prompt';
        prompt.textContent = card.promptText;
        cardEl.appendChild(prompt);
    }

    // actions
    const actions = document.createElement('div');
    actions.className = 'approval-actions';
    // Approve / Always / Deny 三个按钮(按验收标准)
    const approveBtn = makeActionButton('Approve', 'approve', card.requestId);
    const alwaysBtn = makeActionButton('Always', 'always', card.requestId);
    const denyBtn = makeActionButton('Deny', 'deny', card.requestId);
    actions.appendChild(approveBtn);
    actions.appendChild(alwaysBtn);
    actions.appendChild(denyBtn);
    // View Diff 按钮(仅 supportsDiff=true)
    if (card.supportsDiff) {
        const diffBtn = document.createElement('button');
        diffBtn.className = 'diff-btn';
        diffBtn.textContent = 'View Diff';
        diffBtn.addEventListener('click', () => {
            postViewDiff(card.toolName, card.summary?.argsJson || '');
        });
        actions.appendChild(diffBtn);
    }
    cardEl.appendChild(actions);

    // status(初始空,点按钮后填充)
    const status = document.createElement('div');
    status.className = 'card-status';
    cardEl.appendChild(status);

    // 插入到 messages 区(独立块,不附到 agent 消息气泡 -- 避免被 text 流覆盖)
    messagesEl.appendChild(cardEl);
    approvalCards.set(card.requestId, { cardEl, status: 'pending' });
    scrollToBottom();
}

/** 创建审批按钮 -- 绑定 click 事件 */
function makeActionButton(label, decision, requestId) {
    const btn = document.createElement('button');
    btn.textContent = label;
    btn.dataset.decision = decision;
    btn.className = `action-btn action-${decision}`;
    btn.addEventListener('click', () => {
        postApprove(requestId, decision);
    });
    return btn;
}

/**
 * 渲染工具调用卡片(非审批场景,只是展示)。
 * 比 approval_card 简单:无按钮,只展示工具名 + 参数 + 可选 View Diff 按钮。
 */
function onToolCallCard(card) {
    if (!card || !card.toolName) return;
    const cardEl = document.createElement('div');
    cardEl.className = 'tool-call-card';

    const header = document.createElement('div');
    header.className = 'card-header';
    header.textContent = '工具调用: ';
    const toolNameSpan = document.createElement('span');
    toolNameSpan.className = 'tool-name';
    toolNameSpan.textContent = card.toolName;
    header.appendChild(toolNameSpan);
    cardEl.appendChild(header);

    const summary = card.summary || {};
    if (summary.primary) {
        const prim = document.createElement('div');
        prim.className = 'card-summary';
        prim.textContent = summary.primary;
        cardEl.appendChild(prim);
    }
    if (summary.secondary) {
        const sec = document.createElement('div');
        sec.className = 'card-secondary';
        sec.textContent = summary.secondary;
        cardEl.appendChild(sec);
    }
    if (card.supportsDiff) {
        const actions = document.createElement('div');
        actions.className = 'approval-actions';
        const diffBtn = document.createElement('button');
        diffBtn.className = 'diff-btn';
        diffBtn.textContent = 'View Diff';
        diffBtn.addEventListener('click', () => {
            postViewDiff(card.toolName, card.summary?.argsJson || '');
        });
        actions.appendChild(diffBtn);
        cardEl.appendChild(actions);
    }

    messagesEl.appendChild(cardEl);
    scrollToBottom();
}

/**
 * 更新审批卡片 UI -- 点按钮后乐观更新 + host 回执后兜底。
 *
 * outcome: 'approved' | 'denied' | 'error'
 * label: 显示在 card-status 里的文本
 */
function updateApprovalCardUi(requestId, outcome, label) {
    const entry = approvalCards.get(requestId);
    if (!entry) return;
    entry.status = outcome;
    // 禁用所有 action 按钮(防重复点击)
    const buttons = entry.cardEl.querySelectorAll('.action-btn');
    buttons.forEach((btn) => {
        btn.disabled = true;
    });
    // 更新状态文本
    const status = entry.cardEl.querySelector('.card-status');
    if (status) {
        status.textContent = label;
        status.className = `card-status status-${outcome}`;
    }
    // 整张卡片加 resolved class(让 CSS 改变边框等)
    entry.cardEl.classList.add('resolved');
    entry.cardEl.classList.add(`resolved-${outcome}`);
}

/**
 * host 推 approval_resolved -- 通常只在 outcome=error 时到达(恢复卡片为 pending)。
 * outcome=approved/denied 时 host 不推(让本地乐观更新生效)。
 */
function onApprovalResolved(requestId, outcome, message) {
    const entry = approvalCards.get(requestId);
    if (!entry) return;
    if (outcome === 'error') {
        // 恢复 pending 态 -- 允许用户重试
        entry.status = 'pending';
        const buttons = entry.cardEl.querySelectorAll('.action-btn');
        buttons.forEach((btn) => {
            btn.disabled = false;
        });
        const status = entry.cardEl.querySelector('.card-status');
        if (status) {
            status.textContent = `错误: ${message || '审批失败,请重试'}`;
            status.className = 'card-status status-error';
        }
        entry.cardEl.classList.remove('resolved', 'resolved-approved', 'resolved-denied');
    } else {
        // host 主动通知 approved/denied(理论上不会,但兜底)
        const label = outcome === 'approved' ? '已批准' : '已拒绝';
        updateApprovalCardUi(requestId, outcome, label);
    }
}

// ============================================================
// Phase 11:wakeup_event banner 渲染(非侵入,跟 TUI ⏰ 横幅对齐)
// ============================================================

/**
 * Phase 11:渲染 wakeup_event 通知 banner -- append 到 #messages,不抢焦点。
 *
 * 设计原则(对齐方案 A):
 *   - 非交互:不显示按钮(操作走 vscode 系统通知 + host sendMessage)
 *   - 视觉区分:kind=cron 用 🔥,kind=wakeup 用 ⏰,CSS 用不同边框色
 *   - 截断:prompt 超过 100 字显示省略号
 *   - 兜底:kind 未知时按 wakeup 处理(蓝色),不抛错
 *   - 跟 TUI ⏰ 横幅对齐 -- 用户跨插件行为一致
 */
function onWakeupBanner(evt) {
    if (!evt || typeof evt !== 'object') return;
    // 字段兜底:host 端已校验,这里再做一道防御
    const prompt = typeof evt.prompt === 'string' ? evt.prompt : '';
    const sourceId = typeof evt.sourceId === 'string' ? evt.sourceId : '';
    const kind = (typeof evt.kind === 'string' ? evt.kind : 'wakeup');
    // 容器 -- 非交互 banner,无按钮、无 hover 效果
    const banner = document.createElement('div');
    banner.className = 'wakeup-banner';
    banner.dataset.kind = kind;       // CSS 用 [data-kind="..."] 区分颜色
    banner.dataset.sourceId = sourceId;  // 调试 / 单元测试用
    // header:icon + 类型 + sourceId(短后缀)
    const header = document.createElement('div');
    header.className = 'wakeup-banner-header';
    const icon = document.createElement('span');
    icon.className = 'wakeup-banner-icon';
    icon.textContent = kind === 'cron' ? '🔥' : '⏰';
    const label = document.createElement('span');
    label.className = 'wakeup-banner-label';
    label.textContent = kind === 'cron' ? '定时任务' : '唤醒任务';
    const idSpan = document.createElement('span');
    idSpan.className = 'wakeup-banner-source';
    // sourceId 形如 "cron-a1b2c3",只显示后缀 6 位(对齐 CLI 6 位 base36 约定)
    idSpan.textContent = sourceId ? ` · ${shortenSourceId(sourceId)}` : '';
    header.appendChild(icon);
    header.appendChild(label);
    header.appendChild(idSpan);
    banner.appendChild(header);
    // prompt 预览(>100 字截断 + 省略号;空 prompt 不渲染)
    if (prompt) {
        const preview = document.createElement('div');
        preview.className = 'wakeup-banner-preview';
        const MAX = 100;
        preview.textContent = prompt.length > MAX
            ? prompt.slice(0, MAX) + '…'
            : prompt;
        banner.appendChild(preview);
    }
    // append 到 #messages(非侵入,不抢焦点)
    messagesEl.appendChild(banner);
    scrollToBottom();
}

/** 从 sourceId 提取短后缀(cron-a1b2c3 -> a1b2c3),无 - 则原值。 */
function shortenSourceId(sourceId) {
    if (!sourceId) return '';
    const idx = sourceId.lastIndexOf('-');
    return idx >= 0 ? sourceId.slice(idx + 1) : sourceId;
}

// ============================================================
// DOM 辅助
// ============================================================

function ensureAgentMsg() {
    if (currentAgentMsgEl) return;
    const div = document.createElement('div');
    div.className = 'msg msg-agent msg-agent-streaming';
    messagesEl.appendChild(div);
    currentAgentMsgEl = div;
}

function appendText(el, text) {
    if (!el || !text) return;
    // 用 textContent 而非 innerHTML,防 XSS(对齐 CSP 策略)
    el.textContent += text;
}

function appendUserMessage(text) {
    const div = document.createElement('div');
    div.className = 'msg msg-user';
    div.textContent = text;
    messagesEl.appendChild(div);
    currentAgentMsgEl = null; // 重置 agent 消息槽
    scrollToBottom();
}

function appendInfoMessage(text) {
    const div = document.createElement('div');
    div.className = 'msg msg-info';
    div.textContent = text;
    messagesEl.appendChild(div);
    scrollToBottom();
}

/**
 * 历史会话恢复:清空消息区 + 渲染历史消息 + 顶部加"已加载"提示。
 *
 * 渲染策略:
 *   - role=user    -> 复用 .msg.msg-user(与新发用户消息视觉一致)
 *   - role=assistant -> 复用 .msg.msg-agent(与 agent 流式输出视觉一致)
 *   - role=system / tool / other -> 用 .msg.msg-info 灰条展示
 *   - 内容用 textContent(防 XSS);空白内容跳过(空消息占位无意义)
 *
 * 反模式:
 *   - 不要用 innerHTML(用户可能粘贴了 HTML 片段,直接当文本展示更安全)
 *   - 不要调用 ensureAgentMsg()(它会创建新的 streaming 元素,跟静态历史渲染冲突)
 *   - 不在最后追加 "已加载" 信息后,自动 focus input(让用户自己点输入框)
 *
 * 没有 messages 字段时(例如新会话路径)走回退:只显示 "已加载会话 xxx"。
 */
function renderResumedSession(msg) {
    // 1) 清空(对齐 postReset 的清理范围)
    messagesEl.innerHTML = '';
    currentAgentMsgEl = null;
    approvalCards.clear();
    // 2) 顶部 "已加载会话" 提示
    const idText = (msg.sessionId || '').slice(0, 12);
    const nameText = msg.name ? ` (${msg.name})` : '';
    appendInfoMessage(`已加载会话 ${idText}${nameText}`);
    // 3) 渲染历史消息(无 messages 或空数组 -> 只显示提示即可)
    if (!msg.messages || !Array.isArray(msg.messages) || msg.messages.length === 0) {
        return;
    }
    msg.messages.forEach((m) => {
        if (!m || typeof m !== 'object') return;
        const text = typeof m.content === 'string' ? m.content : '';
        if (!text) return; // 跳过空白消息
        switch (m.role) {
            case 'user': {
                const div = document.createElement('div');
                div.className = 'msg msg-user';
                div.textContent = text;
                messagesEl.appendChild(div);
                break;
            }
            case 'assistant': {
                const div = document.createElement('div');
                div.className = 'msg msg-agent';
                div.textContent = text;
                messagesEl.appendChild(div);
                break;
            }
            default: {
                // system / tool / other -- 用 info 灰条展示,带角色前缀便于辨识
                const roleLabel = m.role || 'other';
                const div = document.createElement('div');
                div.className = 'msg msg-info';
                div.textContent = `[${roleLabel}] ${text}`;
                messagesEl.appendChild(div);
                break;
            }
        }
    });
    // 4) 历史消息渲染完,加一个分隔提示(让用户视觉上区分"历史"和"新发")
    appendInfoMessage('— 以上为历史消息 —');
    scrollToBottom();
}

function appendErrorMessage(text) {
    const div = document.createElement('div');
    div.className = 'msg msg-error';
    div.textContent = text;
    messagesEl.appendChild(div);
    scrollToBottom();
}

function finishStreaming() {
    if (currentAgentMsgEl) {
        currentAgentMsgEl.classList.remove('msg-agent-streaming');
    }
    currentAgentMsgEl = null;
    setStreaming(false);
}

// 流式进度反馈状态变量
let streamStartAt = 0;
let streamChunkCount = 0;
let hasFirstTextChunk = false;
let streamTimerId = null;

// 流式进度文案更新间隔(200ms,够流畅又不耗 CPU)
const STREAM_TICK_MS = 200;

function setStreaming(streaming) {
    isStreaming = streaming;
    if (streaming) {
        // 进入 streaming:启动进度反馈(进度条 + 状态文字 + 计时器)
        startStreamProgress();
        cancelBtn.disabled = false;
        sendBtn.disabled = true;
        inputEl.disabled = true;
        // streaming 期间不允许切会话/重置(避免打断当前 LLM 调用)
        if (historyBtn) historyBtn.disabled = true;
        if (resetBtn) resetBtn.disabled = true;
    } else {
        // 退出 streaming:关闭进度反馈
        stopStreamProgress();
        cancelBtn.disabled = true;
        // 只有 ready 状态才允许再次发送 / 切历史 / 重置
        if (statusEl.classList.contains('status-ready')) {
            sendBtn.disabled = false;
            inputEl.disabled = false;
            if (historyBtn) historyBtn.disabled = false;
            if (resetBtn) resetBtn.disabled = false;
            inputEl.focus();
        }
    }
}

/**
 * 启动流式进度反馈:显示进度条 + 重置状态变量 + 启动 200ms 计时器。
 * 调用时机:setStreaming(true) / 用户点发送按钮。
 */
function startStreamProgress() {
    streamStartAt = Date.now();
    streamChunkCount = 0;
    hasFirstTextChunk = false;
    // 显示进度条
    if (statusProgressEl) statusProgressEl.hidden = false;
    // 立即写一次文字(0s,免得用户看到空白)
    writeStreamStatus();
    // 启动 200ms 计时器刷新已等待秒数
    if (streamTimerId !== null) {
        clearInterval(streamTimerId);
    }
    streamTimerId = setInterval(writeStreamStatus, STREAM_TICK_MS);
    if (typeof streamTimerId.unref === 'function') streamTimerId.unref();
}

/**
 * 停止流式进度反馈:隐藏进度条 + 清计时器 + 恢复 #status 文字到 process state。
 *
 * 注意:状态文字恢复依赖 statusEl 上挂的 status-XXX class(由 updateStatus 写入)。
 * 不能在 setStreaming(false) 之前调,否则 updateStatus 因为 isStreaming=true 会跳过文字。
 */
function stopStreamProgress() {
    if (statusProgressEl) statusProgressEl.hidden = true;
    if (streamTimerId !== null) {
        clearInterval(streamTimerId);
        streamTimerId = null;
    }
    // 从 className 推回 process state,刷新文字
    const m = statusEl.className.match(/status-(\w+)/);
    if (m) {
        statusEl.textContent = stateLabel(m[1]);
    }
}

/**
 * 写当前流式状态到 #status(计时器每 200ms + 收 chunk 时调用)。
 *
 * 文案分两阶段:
 *   - 思考中(还没收到第一个 text chunk):🤔 思考中... Xs
 *   - 生成中(已收到 text chunk):✍️ 生成中... Xs · N 块
 *
 * 故意只显示"块"数(不显示字符数 / token 数 -- 那需要另外统计,容易跳变),
 * 够用就好。token 数仍由 usage chunk 单独发(toggle 覆盖会丢失,这里不抢)。
 */
function writeStreamStatus() {
    const elapsed = Math.max(0, Math.floor((Date.now() - streamStartAt) / 1000));
    if (hasFirstTextChunk) {
        statusEl.textContent = `✍️ 生成中... ${elapsed}s · ${streamChunkCount} 块`;
    } else {
        statusEl.textContent = `🤔 思考中... ${elapsed}s`;
    }
}

/** chunk 处理回调 -- 用来推进"已生成 N 块"计数 + 切到生成中文案。 */
function noteStreamChunk(kind) {
    if (!isStreaming) return;
    // 只统计 text / reasoning(用户可见的"内容"块)
    // tool_call / tool_result / usage 不算(它们是元数据,不该覆盖进度)
    if (kind === 'text' || kind === 'reasoning') {
        if (kind === 'text' && !hasFirstTextChunk) {
            // 第一个 text chunk 到达:从"思考中"切到"生成中"
            hasFirstTextChunk = true;
        }
        streamChunkCount += 1;
        // 立即刷新一次文字(不等 200ms 计时器,降感知延迟)
        writeStreamStatus();
    }
}

function scrollToBottom() {
    messagesEl.scrollTop = messagesEl.scrollHeight;
}

// ============================================================
// 事件绑定
// ============================================================

composerEl.addEventListener('submit', (e) => {
    e.preventDefault();
    postSend(inputEl.value);
});

inputEl.addEventListener('keydown', (e) => {
    // Enter 发送,Shift+Enter 换行
    if (e.key === 'Enter' && !e.shiftKey) {
        e.preventDefault();
        postSend(inputEl.value);
    }
});

cancelBtn.addEventListener('click', () => {
    postCancel();
});

resetBtn.addEventListener('click', () => {
    if (confirm('清空当前会话历史?')) {
        postReset();
    }
});

if (historyBtn) {
    historyBtn.addEventListener('click', () => {
        postOpenHistory();
    });
}

// Phase 6:@file 引用提示 -- 监听输入框内容,检测到 @file: 时显示提示
inputEl.addEventListener('input', () => {
    updateFileRefHint(inputEl.value);
});

/**
 * Phase 6:扫描输入框里的 @file: 引用,在输入区上方显示提示。
 *
 * 提示样式:简短文本"已引用 N 个文件:file1, file2, ..."
 * 反模式:不读文件内容(只解析路径);不去重(host 端 parseFileReferences 负责去重)
 */
function updateFileRefHint(text) {
    let hintEl = document.getElementById('fileRefHint');
    const refs = parseFileRefSuggestions(text);
    if (refs.length === 0) {
        if (hintEl) hintEl.hidden = true;
        return;
    }
    if (!hintEl) {
        hintEl = document.createElement('div');
        hintEl.id = 'fileRefHint';
        hintEl.className = 'file-ref-hint';
        // 插到 composer 顶部(textarea 之前)
        composerEl.insertBefore(hintEl, composerEl.firstChild);
    }
    hintEl.hidden = false;
    hintEl.innerHTML = '';
    const label = document.createElement('span');
    label.className = 'file-ref-hint-label';
    label.textContent = `已引用 ${refs.length} 个文件:`;
    hintEl.appendChild(label);
    refs.forEach((ref) => {
        const chip = document.createElement('span');
        chip.className = 'file-ref-chip';
        chip.textContent = ref;
        hintEl.appendChild(chip);
    });
}

/** 简单扫描 @file: 引用,返回路径数组(不做绝对路径解析,host 端会再处理一次)。 */
function parseFileRefSuggestions(text) {
    if (!text) return [];
    const regex = /@file:(?:"([^"]+)"|'([^']+)'|(\S+))/g;
    const refs = [];
    let match;
    while ((match = regex.exec(text)) !== null) {
        const raw = match[1] ?? match[2] ?? match[3];
        if (raw) {
            // 只取 basename 显示,避免提示过长
            const sep = Math.max(raw.lastIndexOf('/'), raw.lastIndexOf('\\'));
            refs.push(sep >= 0 ? raw.slice(sep + 1) : raw);
        }
    }
    return refs;
}

// 加载完成通知 extension host
vscode.postMessage({ kind: 'ready' });

// 初始状态
updateStatus('idle');
inputEl.focus();
