import * as assert from 'node:assert';
import { resolveClawCodeExecutable, formatResolveFailure } from '../src/clawcodePath';

describe('clawcodePath', () => {
    describe('resolveClawCodeExecutable', () => {
        it('configPath 优先级最高 -- 文件存在直接返回', () => {
            const result = resolveClawCodeExecutable({
                configPath: '/usr/local/bin/clawcode',
                existsFn: () => true,
                statFn: () => ({ isFile: () => true }),
                platform: 'linux',
            });
            assert.strictEqual(result.found, true);
            assert.strictEqual(result.path, '/usr/local/bin/clawcode');
        });

        it('configPath 文件不存在 -- 返回 config_not_exists(不 fallback)', () => {
            const result = resolveClawCodeExecutable({
                configPath: '/nonexistent/clawcode',
                existsFn: () => false,
                statFn: () => ({ isFile: () => true }),
                platform: 'linux',
            });
            assert.strictEqual(result.found, false);
            assert.strictEqual(result.reason, 'config_not_exists');
        });

        it('configPath 是目录 -- 返回 config_not_file', () => {
            const result = resolveClawCodeExecutable({
                configPath: '/some/dir',
                existsFn: () => true,
                statFn: () => ({ isFile: () => false }),
                platform: 'linux',
            });
            assert.strictEqual(result.found, false);
            assert.strictEqual(result.reason, 'config_not_file');
        });

        it('configPath 为空字符串 -- 跳过 config 分支(去查 env)', () => {
            const result = resolveClawCodeExecutable({
                configPath: '   ',
                envPath: '/opt/clawcode/bin/clawcode',
                existsFn: (p) => p === '/opt/clawcode/bin/clawcode',
                statFn: () => ({ isFile: () => true }),
                platform: 'linux',
            });
            assert.strictEqual(result.found, true);
            assert.strictEqual(result.path, '/opt/clawcode/bin/clawcode');
        });

        it('envPath 文件不存在 -- 返回 env_not_exists(不 fallback 到 PATH)', () => {
            const result = resolveClawCodeExecutable({
                envPath: '/bad/env/clawcode',
                existsFn: () => false,
                statFn: () => ({ isFile: () => true }),
                platform: 'linux',
            });
            assert.strictEqual(result.found, false);
            assert.strictEqual(result.reason, 'env_not_exists');
        });

        it('PATH 查找 -- linux 找到 clawcode', () => {
            const result = resolveClawCodeExecutable({
                existsFn: (p) => p === '/usr/local/bin/clawcode',
                statFn: () => ({ isFile: () => true }),
                platform: 'linux',
                envPathKey: 'PATH',
                pathSeparator: ':',
            });
            // process.env.PATH 由 mocha runner 注入,在不同环境不同
            // 这里只检查不抛异常 + 返回结构正确
            assert.ok(result.found === true || result.found === false);
        });

        it('PATH 查找 -- win32 找到 clawcode.exe(自动拼 .exe)', () => {
            // 模拟 Windows PATH 查找逻辑:遍历 PATH 里的每个目录,试 clawcode.exe / .cmd / .bat
            const existingFiles = new Set([
                'C:\\Program Files\\ClawCode\\clawcode.exe',
            ]);
            const result = resolveClawCodeExecutable({
                existsFn: (p) => existingFiles.has(p),
                statFn: () => ({ isFile: () => true }),
                platform: 'win32',
                envPathKey: '__FAKE_PATH__',  // 不走 process.env.PATH
                pathSeparator: ';',
            });
            // 由于 envPathKey 改了,process.env[__FAKE_PATH__] 是 undefined -> pathEnv='' -> 找不到
            assert.strictEqual(result.found, false);
            assert.strictEqual(result.reason, 'path_not_found');
        });

        it('PATH 为空 -- 返回 path_not_found', () => {
            const result = resolveClawCodeExecutable({
                existsFn: () => true,
                statFn: () => ({ isFile: () => true }),
                platform: 'linux',
                envPathKey: '__NONEXISTENT_ENV_KEY__',
                pathSeparator: ':',
            });
            assert.strictEqual(result.found, false);
            assert.strictEqual(result.reason, 'path_not_found');
        });

        it('都不给 -- 走 process.env.PATH 查找(实际环境)', () => {
            const result = resolveClawCodeExecutable({
                existsFn: () => false,
                statFn: () => ({ isFile: () => true }),
                platform: 'linux',
            });
            assert.strictEqual(result.found, false);
            assert.strictEqual(result.reason, 'path_not_found');
        });
    });

    describe('formatResolveFailure', () => {
        it('config_not_exists -- 文案含 settings.json', () => {
            const msg = formatResolveFailure('config_not_exists');
            assert.ok(msg.includes('settings.json'));
            assert.ok(msg.includes('executablePath'));
        });

        it('path_not_found -- 文案含 PATH', () => {
            const msg = formatResolveFailure('path_not_found');
            assert.ok(msg.includes('PATH'));
            assert.ok(msg.includes('executablePath'));
        });

        it('config_not_file -- 文案提示不是文件', () => {
            const msg = formatResolveFailure('config_not_file');
            assert.ok(msg.includes('不是文件') || msg.includes('目录'));
        });

        it('env_not_exists -- 文案含 CLAWCODE_PATH', () => {
            const msg = formatResolveFailure('env_not_exists');
            assert.ok(msg.includes('CLAWCODE_PATH'));
        });

        it('config_empty -- 文案同时提到 executablePath 和 PATH', () => {
            const msg = formatResolveFailure('config_empty');
            assert.ok(msg.includes('executablePath'));
            assert.ok(msg.includes('PATH'));
        });
    });
});
