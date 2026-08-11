/**
 * Phase 4:扩展入口。
 *
 * 职责:
 *   1. activate():注册 ChatViewProvider + 命令 + 配置 schema
 *   2. 启动 ClawCodeProcess + 走 hello 握手
 *   3. 监听 helloAck -> 在状态栏显示 agent 信息(model / endpoint)
 *   4. 监听 fatal error -> 提示用户重启 CLI
 *   5. deactivate():优雅 shutdown ClawCodeProcess(走 §8.3 顺序)
 *
 * 不在本文件职责:
 *   - 审批 UI(留给 Phase 5)
 *   - 编辑器 context 注入(留给 Phase 6)
 *   - trace 面板(留给后续 phase)
 */

import * as vscode from 'vscode';
import { ClawCodeProcess, ProcessState } from './clawcodeProcess';
import { ChatViewProvider } from './chatViewProvider';
import { ChatPanelManager } from './chatPanelManager';
import type { ResolvedCli } from './chatPanel';
import {
    HelloRequest,
    PROTOCOL_VERSION,
    SendRequest,
} from './protocol';
import { nextRequestId } from './ndjsonCodec';
import { resolveClawCodeExecutable, formatResolveFailure } from './clawcodePath';

/** 模块级单例(单 webview + 单 process,Phase 4 不支持多 session)。 */
let clawProcess: ClawCodeProcess | null = null;
let viewProvider: ChatViewProvider | null = null;
let outputChannel: vscode.OutputChannel | null = null;
let statusBarItem: vscode.StatusBarItem | null = null;
let helloDisposables: vscode.Disposable[] = [];

/**
 * 多 tab + 历史:editor tab 面板管理器(独立进程)。
 * 跟 sidebar viewProvider 独立,各跑各的进程。
 */
let panelManager: ChatPanelManager | null = null;

/** 扩展激活入口。 */
export function activate(context: vscode.ExtensionContext): void {
    outputChannel = vscode.window.createOutputChannel('ClawCode Logs');
    context.subscriptions.push(outputChannel);
    outputChannel.appendLine('[activate] ClawCode extension starting');

    // 1) 注册 ChatViewProvider(注册到 viewsContainers.activitybar.clawcode)
    viewProvider = new ChatViewProvider(context.extensionUri);
    context.subscriptions.push(
        vscode.window.registerWebviewViewProvider(ChatViewProvider.viewType, viewProvider, {
            webviewOptions: { retainContextWhenHidden: false },
        }),
    );

    // 2) 注册命令
    context.subscriptions.push(
        vscode.commands.registerCommand('clawcode.openChat', async () => {
            // 打开聊天视图(让 activitybar 上的图标被点击时聚焦到我们的 view)
            await vscode.commands.executeCommand('workbench.view.extension.clawcode');
        }),
        vscode.commands.registerCommand('clawcode.restartCli', async () => {
            if (!clawProcess) {
                // createProcess 失败过(路径找不到)-- 用户改了配置后点 restart 重试
                const next = createProcess();
                if (!next) return;
                clawProcess = next;
            } else {
                outputChannel?.appendLine('[cmd] restartCli requested');
                await clawProcess.dispose();
                clawProcess = createProcess();
                if (!clawProcess) return;
            }
            viewProvider?.bindProcess(clawProcess);
            clawProcess.start();
            await handshake(context);
        }),
        // Phase 6:sendSelection -- 把当前编辑器选区作为消息发给 CLI
        // 无选区时:命令内部弹 warning(对齐验收标准 §2 "无选区时发空消息或弹提示")
        vscode.commands.registerCommand('clawcode.sendSelection', async () => {
            await viewProvider?.sendSelectionFromActiveEditor();
        }),
        // 侧栏太窄时,用户可以用这个命令把聊天开在编辑器 tab(宽版)
        // 跟 openInNewTab 区别:openInEditorTab 复用 sidebar 的 process(单进程多视图);
        // openInNewTab 启动独立 process(多 tab 互不干扰)。
        vscode.commands.registerCommand('clawcode.openInEditorTab', () => {
            viewProvider?.openInEditorTab();
        }),
        // 多 tab + 历史:editor 顶部工具栏按钮,新建独立 ClawCode tab(独立进程)
        vscode.commands.registerCommand('clawcode.openInNewTab', () => {
            if (!panelManager) {
                vscode.window.showErrorMessage('ClawCode: panel manager 未初始化');
                return;
            }
            panelManager.openNew();
        }),
    );

    // 2.0) 多 tab + 历史:初始化 panelManager(走跟 sidebar 一样的 createProcess 解析路径)
    panelManager = new ChatPanelManager(
        context.extensionUri,
        outputChannel!,
        getResolvedCli,
    );
    context.subscriptions.push(panelManager);

    // 2.1) Phase 6:监听 active editor / selection 变化 -> 更新 webview 状态条
    // 反模式:不在 selection 变化时发请求(只更新状态条提示),send 仅由用户主动触发
    context.subscriptions.push(
        vscode.window.onDidChangeActiveTextEditor(() => {
            viewProvider?.updateContextStatus();
        }),
        vscode.window.onDidChangeTextEditorSelection(() => {
            // 选区变化时只更新状态条,不触发 IPC send(对齐验收标准 §4 轻量提示)
            // 注意:事件 kind 可能为 Command / Mouse / Keyboard 等,这里无差别更新
            viewProvider?.updateContextStatus();
        }),
    );

    // 3) 状态栏
    statusBarItem = vscode.window.createStatusBarItem(
        vscode.StatusBarAlignment.Right,
        100,
    );
    statusBarItem.text = '$(comment-discussion) ClawCode';
    statusBarItem.tooltip = 'ClawCode: 未连接';
    statusBarItem.command = 'clawcode.openChat';
    context.subscriptions.push(statusBarItem);
    statusBarItem.show();

    // 4) 启动子进程 + 握手
    clawProcess = createProcess();
    if (!clawProcess) {
        // createProcess 内部已经弹了配置提示 -- 不再尝试握手
        outputChannel?.appendLine('[activate] CLI 可执行文件未找到,等待用户配置');
        return;
    }
    viewProvider.bindProcess(clawProcess);
    clawProcess.start();
    handshake(context).catch((err) => {
        outputChannel?.appendLine(`[handshake] failed: ${(err as Error).message}`);
    });

    // 5) 监听 helloAck -> 更新状态栏
    clawProcess.on('helloAck', (evt) => {
        const snap = evt.agentConfigSnapshot;
        const model = snap.model || '(unknown)';
        const hasKey = snap.hasApiKey ? '🔑' : '🚫';
        statusBarItem!.text = `$(comment-discussion) ClawCode: ${model}`;
        statusBarItem!.tooltip = [
            `ClawCode agent`,
            `Model: ${model}`,
            `Endpoint: ${snap.endpoint || '(default)'}`,
            `API Key: ${snap.hasApiKey ? '已配置' : '未配置'}`,
            `Workspace: ${snap.workspaceRoot}`,
        ].join('\n');
        outputChannel?.appendLine(`[hello_ack] model=${model} hasApiKey=${snap.hasApiKey} workspace=${snap.workspaceRoot}`);
        vscode.window.showInformationMessage(`ClawCode 已连接 (model: ${model} ${hasKey})`);
    });
    clawProcess.on('stateChanged', (state: ProcessState) => {
        outputChannel?.appendLine(`[state] -> ${state}`);
        if (state === 'crashed') {
            vscode.window.showErrorMessage(
                'ClawCode CLI 异常退出,已尝试 3 次重启均失败。请检查 Output > ClawCode Logs。',
            );
            outputChannel?.show();
        } else if (state === 'ready') {
            outputChannel?.appendLine('[state] ready, ready to receive requests');
        }
    });
    clawProcess.on('error', (evt) => {
        outputChannel?.appendLine(`[error] code=${evt.code} fatal=${evt.fatal} msg=${evt.message}`);
        if (evt.fatal) {
            vscode.window.showErrorMessage(`ClawCode 致命错误: ${evt.message}`);
        }
    });
    clawProcess.on('stderr', (line) => {
        // stderr 一行 -> OutputChannel(绝不当作协议解析)
        outputChannel?.appendLine(`[cli] ${line}`);
    });
    clawProcess.on('parseError', (err) => {
        outputChannel?.appendLine(`[parseError] ${err.message} raw=${err.rawLine}`);
    });

    // 多 tab + 历史:状态栏显示当前活跃 panel 数(用户开了几个 tab 一目了然)
    updateStatusBarPanelCount();
}

/**
 * 多 tab + 历史:更新状态栏显示当前活跃 panel 数。
 * panelManager 不存在 -> 不显示附加信息;有 0 个 -> 不附加;>=1 个 -> " (N tabs)"。
 */
function updateStatusBarPanelCount(): void {
    if (!statusBarItem) return;
    const n = panelManager?.count() ?? 0;
    if (n === 0) return; // 状态栏文本已经被 helloAck / 启动时设置好,不打扰
    // 保留原 model 文本,在末尾追加 tab 数
    const cur = statusBarItem.text;
    if (!cur.includes('tabs)')) {
        statusBarItem.text = `${cur} (${n} tab${n > 1 ? 's' : ''})`;
    }
}

/**
 * 创建 ClawCodeProcess,按 configuration 注入。
 *   - clawcode.executablePath:CLI 可执行文件路径(默认 'clawcode')
 *   - clawcode.requestTimeoutMs:单请求超时(默认 300000 = 5 分钟)
 *   - ApiKey 通过环境变量透传(不在 settings 里出现)
 *
 * Phase 7:走 resolveClawCodeExecutable 校验路径 -- 文件不存在 / PATH 找不到时弹友好提示,
 *   避免用户看到晦涩的 spawn ENOENT。
 */
function createProcess(): ClawCodeProcess | null {
    const config = vscode.workspace.getConfiguration('clawcode');
    const configuredPath = config.get<string>('executablePath', 'clawcode');
    const requestTimeoutMs = config.get<number>('requestTimeoutMs', 300_000);
    const restartMax = config.get<number>('restartMaxAttempts', 3);
    const workspaceRoot = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;

    // 路径解析 -- 校验 config 路径文件存在 / fallback 到 CLAWCODE_PATH / PATH 查找
    //   config 默认值 'clawcode' 走 PATH 查找分支;如果用户改成绝对路径,会校验文件存在
    const resolved = resolveClawCodeExecutable({
        configPath: configuredPath,
        envPath: process.env.CLAWCODE_PATH,
    });
    if (!resolved.found) {
        // 路径没找到 -- 弹提示,不再 spawn(否则只看到 ENOENT 不知所以)
        const reason = formatResolveFailure(resolved.reason ?? 'path_not_found');
        outputChannel?.appendLine(`[resolve] ${reason}`);
        void vscode.window.showErrorMessage(
            `ClawCode: ${reason}`,
            '打开设置',
        ).then((choice) => {
            if (choice === '打开设置') {
                void vscode.commands.executeCommand('workbench.action.openSettings', 'clawcode.executablePath');
            }
        });
        return null;
    }

    // 透传环境变量:ClawCode 配置层读 LLM_API_KEY 等变量
    // 不在 settings.json 暴露 ApiKey(对齐反模式 "ApiKey 出现在 settings")
    // 注意:模块级单例叫 clawProcess,不覆盖 Node 全局 process
    const env: NodeJS.ProcessEnv = { ...process.env };

    return new ClawCodeProcess({
        // 走 resolved.path -- 可能是 config 给的绝对路径,也可能是 PATH 找到的全路径
        //   如果是 config='clawcode' 默认值且 PATH 找到 clawcode,resolved.path 是全路径
        //   如果 PATH 没找到但 config 给的绝对路径存在,resolved.path 是那个绝对路径
        executable: resolved.path ?? configuredPath,
        cwd: workspaceRoot,
        requestTimeoutMs,
        maxRestartAttempts: restartMax,
        env,
        logger: outputChannel!,
    });
}

/**
 * 多 tab + 历史:给 ChatPanelManager 用的 ResolvedCli 解析函数。
 * 走跟 createProcess 一样的路径解析,但不构造 ClawCodeProcess(panel 自己构造),
 * 也不弹路径失败提示(panel 失败时单独处理)。
 */
function getResolvedCli(): ResolvedCli {
    const config = vscode.workspace.getConfiguration('clawcode');
    const configuredPath = config.get<string>('executablePath', 'clawcode');
    const requestTimeoutMs = config.get<number>('requestTimeoutMs', 300_000);
    const restartMax = config.get<number>('restartMaxAttempts', 3);
    const workspaceRoot = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
    const resolved = resolveClawCodeExecutable({
        configPath: configuredPath,
        envPath: process.env.CLAWCODE_PATH,
    });
    // 兜底:resolve 失败时仍用 configuredPath(让 panel 自己 spawn 时 ENOENT 报错)
    // 不弹错误 -- sidebar 已经弹过,避免重复打扰
    return {
        path: resolved.path ?? configuredPath,
        cwd: workspaceRoot,
        requestTimeoutMs,
        restartMaxAttempts: restartMax,
        env: { ...process.env },
    };
}

/**
 * Hello 握手(§2.2)。
 * - 生成 hello 请求,protocolVersion=1,clientVersion=扩展版本
 * - send 内部监听 helloAck 事件 resolve(10s 超时)
 * - 状态栏更新由 activate() 里的 helloAck listener 处理,这里只等结果
 */
async function handshake(context: vscode.ExtensionContext): Promise<void> {
    if (!clawProcess) return;
    const clientVersion = context.extension.packageJSON?.version ?? '0.0.0-dev';
    const req: HelloRequest = {
        id: nextRequestId('hello'),
        type: 'hello',
        protocolVersion: PROTOCOL_VERSION,
        clientVersion,
        clientCapabilities: {},
    };
    try {
        await clawProcess.send(req);
        outputChannel?.appendLine('[handshake] hello_ack received');
    } catch (err) {
        outputChannel?.appendLine(`[handshake] failed: ${(err as Error).message}`);
        throw err;
    }
}

/** 扩展停用入口(用户禁用插件 / VSCode 关闭时触发)。 */
export async function deactivate(): Promise<void> {
    outputChannel?.appendLine('[deactivate] ClawCode extension shutting down');
    for (const d of helloDisposables) {
        try { d.dispose(); } catch { /* swallow */ }
    }
    helloDisposables = [];
    // 多 tab + 历史:先释放 panelManager(关掉所有独立 panel + 杀子进程)
    if (panelManager) {
        await panelManager.disposeAll().catch((err: Error) => {
            outputChannel?.appendLine(`[deactivate] panelManager dispose error: ${err.message}`);
        });
        panelManager = null;
    }
    if (clawProcess) {
        await clawProcess.dispose().catch((err) => {
            outputChannel?.appendLine(`[deactivate] process dispose error: ${(err as Error).message}`);
        });
        clawProcess = null;
    }
    // Phase 5:释放 chatViewProvider 的注册资源(diff provider 等)
    viewProvider?.dispose();
    statusBarItem?.dispose();
    statusBarItem = null;
    viewProvider = null;
}

/** Re-export 给测试 / 上层使用。 */
export { ClawCodeProcess, ChatViewProvider };
export type { SendRequest };
