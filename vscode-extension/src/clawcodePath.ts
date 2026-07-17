import * as path from 'node:path';
import * as fs from 'node:fs';

/**
 * Phase 7:CLI 可执行文件路径发现。
 *
 * 解析顺序:
 *   1. workspace config clawcode.executablePath(用户显式配置 -- 最高优先级)
 *   2. process.env.CLAWCODE_PATH(环境变量 -- CI / 脚本注入)
 *   3. PATH 查找(clawcode / clawcode.exe -- 默认安装后)
 *   4. 兜底:null(让 caller 决定怎么提示用户配置)
 *
 * 注意:本函数不抛异常,找不到就返回 null。caller 要处理 null 分支(弹配置提示 / 报错)。
 */

/** 路径发现结果 -- found 为 false 时 reason 给出原因(供 UI 展示)。 */
export interface ResolveResult {
    found: boolean;
    path: string | null;
    reason: ResolveFailureReason | null;
}

export type ResolveFailureReason =
    | 'config_empty'          // 配置为空 + PATH 找不到
    | 'config_not_exists'     // 配置的路径文件不存在
    | 'config_not_file'      // 配置的路径不是文件(可能是目录)
    | 'env_not_exists'        // CLAWCODE_PATH 环境变量指向的路径不存在
    | 'path_not_found';       // PATH 里没 clawcode

export interface ResolveOptions {
    /** workspace config clawcode.executablePath 的值。 */
    configPath?: string;
    /** process.env.CLAWCODE_PATH。 */
    envPath?: string;
    /** process.env.PATH(默认用 process.env.PATH)。 */
    envPathKey?: string;
    /** 当前平台(默认 process.platform)。 */
    platform?: NodeJS.Platform;
    /** fs.existsSync 注入(测试用)。 */
    existsFn?: (p: string) => boolean;
    /** fs.statSync 注入(测试用)。 */
    statFn?: (p: string) => { isFile: () => boolean };
    /** PATH 拆分时的分隔符(默认根据 platform 选 : 或 ;)。 */
    pathSeparator?: string;
    /** PATH 拆分时是否要拼 .exe(只在 win32 才加,默认 true)。 */
    appendExeOnWindows?: boolean;
}

const DEFAULT_OPTS: Required<Omit<ResolveOptions, 'configPath' | 'envPath'>> = {
    envPathKey: 'PATH',
    platform: process.platform,
    existsFn: (p) => fs.existsSync(p),
    statFn: (p) => fs.statSync(p),
    pathSeparator: path.delimiter,
    appendExeOnWindows: true,
};

/** 主入口:解析 CLI 可执行文件路径。 */
export function resolveClawCodeExecutable(userOpts?: ResolveOptions): ResolveResult {
    const opts = { ...DEFAULT_OPTS, ...userOpts } as Required<ResolveOptions>;
    const isWin = opts.platform === 'win32';

    // 1. workspace config 优先级最高
    if (userOpts?.configPath && userOpts.configPath.trim().length > 0) {
        const result = checkFile(userOpts.configPath, opts);
        if (result) {
            return { found: true, path: result, reason: null };
        }
        // config 给了但文件不存在 -- 不继续 fallback,直接报错(避免用户以为在用配置的)
        const exists = opts.existsFn(userOpts.configPath);
        if (!exists) {
            return { found: false, path: null, reason: 'config_not_exists' };
        }
        return { found: false, path: null, reason: 'config_not_file' };
    }

    // 2. CLAWCODE_PATH 环境变量
    if (userOpts?.envPath && userOpts.envPath.trim().length > 0) {
        const result = checkFile(userOpts.envPath, opts);
        if (result) {
            return { found: true, path: result, reason: null };
        }
        return { found: false, path: null, reason: 'env_not_exists' };
    }

    // 3. PATH 查找
    const pathFromEnv = process.env[opts.envPathKey] ?? '';
    const found = findInPath(pathFromEnv, isWin, opts);
    if (found) {
        return { found: true, path: found, reason: null };
    }

    return { found: false, path: null, reason: 'path_not_found' };
}

function checkFile(p: string, opts: Required<ResolveOptions>): string | null {
    if (!opts.existsFn(p)) return null;
    try {
        const stat = opts.statFn(p);
        if (!stat.isFile()) return null;
    } catch {
        return null;
    }
    return p;
}

function findInPath(pathEnv: string, isWin: boolean, opts: Required<ResolveOptions>): string | null {
    if (!pathEnv) return null;
    const candidates = isWin ? ['clawcode.exe', 'clawcode.cmd', 'clawcode.bat', 'clawcode'] : ['clawcode'];
    const dirs = pathEnv.split(opts.pathSeparator).filter(d => d.length > 0);
    for (const dir of dirs) {
        for (const candidate of candidates) {
            const full = path.join(dir, candidate);
            if (checkFile(full, opts)) return full;
        }
    }
    return null;
}

/** 给 UI 用的友好提示 -- 根据 reason 返回中文文案。 */
export function formatResolveFailure(reason: ResolveFailureReason): string {
    switch (reason) {
        case 'config_not_exists':
            return '配置的 clawcode.executablePath 文件不存在,请在 settings.json 里修正路径。';
        case 'config_not_file':
            return '配置的 clawcode.executablePath 指向的不是文件(可能是目录)。';
        case 'env_not_exists':
            return '环境变量 CLAWCODE_PATH 指向的路径不存在。';
        case 'path_not_found':
            return 'PATH 中找不到 clawcode 可执行文件。请在 settings.json 配置 clawcode.executablePath,或把 clawcode 加到 PATH。';
        case 'config_empty':
            return '未配置 clawcode.executablePath,且 PATH 中找不到 clawcode。';
    }
}
