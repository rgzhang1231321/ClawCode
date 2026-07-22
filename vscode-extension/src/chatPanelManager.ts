/**
 * 多 tab + 历史:多 ChatPanel 管理器。
 *
 * 目标:统一管理所有 ChatPanel 实例,提供 openNew() / getActive() / disposeAll() 接口。
 *
 * 设计要点:
 *   - 每个 panel 一个唯一 id(`panel-<random>`),便于追踪 + 调试
 *   - 跟踪 activeId(用户当前聚焦的 panel),供 statusBar 显示
 *   - disposeAll() 在 extension deactivate 时统一释放
 *
 * 反模式(避免):
 *   - 不要在 manager 里维护 panel 状态(状态都在 ChatPanel 自己里)
 *   - 不要在 panel.onDidChangeViewState 之外的地方更新 activeId
 */

import * as vscode from 'vscode';
import { ChatPanel, ResolvedCli } from './chatPanel';

/** 生成 6 字节随机 id(`panel-<hex>`),避免 UUID 字符串。 */
function randomPanelId(): string {
    // eslint-disable-next-line @typescript-eslint/no-var-requires
    const crypto = require('node:crypto') as typeof import('node:crypto');
    return `panel-${crypto.randomBytes(3).toString('hex')}`;
}

export class ChatPanelManager implements vscode.Disposable {
    private readonly panels = new Map<string, ChatPanel>();
    private activeId: string | null = null;
    private _disposed = false;

    constructor(
        private readonly extensionUri: vscode.Uri,
        private readonly outputChannel: vscode.OutputChannel,
        private readonly getResolvedCli: () => ResolvedCli,
    ) {}

    /** 新建一个独立 panel + 独立 process。 */
    openNew(): ChatPanel {
        if (this._disposed) {
            throw new Error('ChatPanelManager disposed');
        }
        const id = randomPanelId();
        const panel = new ChatPanel({
            extensionUri: this.extensionUri,
            id,
            resolved: this.getResolvedCli(),
            outputChannel: this.outputChannel,
        });
        this.panels.set(id, panel);
        // 追踪 active:用户切换到这个 panel 视图 -> activeId = this id
        panel.panel.onDidChangeViewState((e) => {
            if (e.webviewPanel.active) this.activeId = id;
        });
        // panel 自己 dispose 时从 map 移除(避免泄漏)
        panel.panel.onDidDispose(() => {
            this.panels.delete(id);
            if (this.activeId === id) {
                // 选下一个 panel 作 active(若有)
                const next = this.panels.values().next().value;
                this.activeId = next ? next.id : null;
            }
        });
        this.activeId = id;
        return panel;
    }

    /** 当前用户聚焦的 panel(若只有一个就是它自己)。 */
    getActive(): ChatPanel | null {
        if (!this.activeId) return null;
        return this.panels.get(this.activeId) ?? null;
    }

    /** 列出所有活跃 panel。 */
    list(): ChatPanel[] {
        return [...this.panels.values()];
    }

    /** 当前 panel 数量。 */
    count(): number {
        return this.panels.size;
    }

    /**
     * 释放所有 panel(extension deactivate 时用)。
     * 用 Promise.allSettled 避免某个 panel dispose 抛异常影响其他。
     */
    async disposeAll(): Promise<void> {
        const all = [...this.panels.values()];
        this.panels.clear();
        this.activeId = null;
        await Promise.allSettled(all.map((p) => p.dispose()));
    }

    /** 同步 dispose(给 vscode.ExtensionContext.subscriptions 用)。 */
    dispose(): void {
        if (this._disposed) return;
        this._disposed = true;
        void this.disposeAll();
    }
}
