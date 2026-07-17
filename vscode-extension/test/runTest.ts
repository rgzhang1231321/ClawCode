/**
 * Mocha 测试入口 -- 跑所有 test/*.test.ts 编译后的 .js。
 *
 * 不依赖 @vscode/test-electron(那是 e2e 测试,需要 VSCode 实例);
 * Phase 4 只测协议层 + mock child_process,纯 Node 即可。
 */

import * as path from 'node:path';
import Mocha from 'mocha';
import * as fs from 'node:fs';

export function run(): Promise<void> {
    const mocha = new Mocha({
        ui: 'bdd',
        color: true,
        timeout: 10_000,
    });
    const testsRoot = __dirname;  // out/test/
    return new Promise((resolve, reject) => {
        // 加载所有 *.test.js(由 tsc 编译生成)
        fs.readdir(testsRoot, (err: NodeJS.ErrnoException | null, files: string[]) => {
            if (err) {
                reject(err);
                return;
            }
            for (const f of files) {
                if (f.endsWith('.test.js')) {
                    mocha.addFile(path.resolve(testsRoot, f));
                }
            }
            try {
                mocha.run((failures: number) => {
                    if (failures > 0) {
                        reject(new Error(`${failures} tests failed`));
                    } else {
                        resolve();
                    }
                });
            } catch (err) {
                reject(err);
            }
        });
    });
}

// 直接 node ./out/test/runTest.js 时跑
if (require.main === module) {
    run().then(
        () => { process.exit(0); },
        (err) => {
            console.error(err);
            process.exit(1);
        },
    );
}
