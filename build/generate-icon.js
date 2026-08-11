#!/usr/bin/env node
/**
 * Phase 7:生成 ClawCode 插件图标 PNG。
 *
 * 背景:VSCode Marketplace 不接受 SVG 作为 extension icon(IDE 也会警告),
 * 必须是 PNG(推荐 128x128)。我们手动构造 PNG bytes,不依赖 sharp/canvas
 * (避免给 vscode-extension 增加原生编译依赖)。
 *
 * 图案:深色背景 + 5 个橙色圆点(3 上 + 2 中 + 1 中心)模拟爪子。
 * 跟 media/claw-icon.svg 风格对齐(后续可换成更精致的版本)。
 *
 * 用法:
 *   node build/generate-icon.js
 *   输出:vscode-extension/media/claw-icon.png
 */

const fs = require('node:fs');
const path = require('node:path');
const zlib = require('node:zlib');

const W = 128;
const H = 128;

// RGBA 像素 + 每行 1 个 filter byte(PNG 规范)
const rowSize = 1 + W * 4;
const raw = Buffer.alloc(rowSize * H);

// 深色背景 #1e1e1e(对齐 VSCode dark theme)
const BG_R = 0x1e, BG_G = 0x1e, BG_B = 0x1e, BG_A = 0xff;
// 橙色前景 #f5a623
const FG_R = 0xf5, FG_G = 0xa6, FG_B = 0x23, FG_A = 0xff;

// 填背景
for (let y = 0; y < H; y++) {
    raw[y * rowSize] = 0; // filter byte = None
    for (let x = 0; x < W; x++) {
        const o = y * rowSize + 1 + x * 4;
        raw[o] = BG_R;
        raw[o + 1] = BG_G;
        raw[o + 2] = BG_B;
        raw[o + 3] = BG_A;
    }
}

/** 画一个实心圆(覆盖像素为前景色)。 */
function drawDisc(cx, cy, r) {
    for (let dy = -r; dy <= r; dy++) {
        for (let dx = -r; dx <= r; dx++) {
            if (dx * dx + dy * dy > r * r) continue;
            const x = cx + dx, y = cy + dy;
            if (x < 0 || x >= W || y < 0 || y >= H) continue;
            const o = y * rowSize + 1 + x * 4;
            raw[o] = FG_R;
            raw[o + 1] = FG_G;
            raw[o + 2] = FG_B;
            raw[o + 3] = FG_A;
        }
    }
}

/** 画一条粗线段(用 Bresenham + 厚度扩张)。 */
function drawLine(x0, y0, x1, y1, thickness) {
    const dx = Math.abs(x1 - x0), dy = Math.abs(y1 - y0);
    const sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1;
    let err = dx - dy;
    let x = x0, y = y0;
    while (true) {
        drawDisc(x, y, thickness);
        if (x === x1 && y === y1) break;
        const e2 = 2 * err;
        if (e2 > -dy) { err -= dy; x += sx; }
        if (e2 < dx) { err += dx; y += sy; }
    }
}

// 爪子图案(对齐 claw-icon.svg 的 5 条爪 + 中心圆)
// SVG 是 24x24,这里放大到 128x128 (倍数 5.3)
drawLine(64, 16, 64, 42, 4);   // 上爪
drawLine(28, 36, 48, 60, 4);   // 左上爪
drawLine(100, 36, 80, 60, 4);  // 右上爪
drawLine(16, 76, 44, 70, 3);   // 左下爪
drawLine(112, 76, 84, 70, 3);  // 右下爪
drawDisc(64, 80, 14);           // 中心爪垫
drawLine(64, 94, 64, 112, 4);   // 下方柄

// 压缩 raw pixel 数据
const compressed = zlib.deflateSync(raw);

// CRC32 表(PNG 规范)
const crcTable = (() => {
    const t = new Uint32Array(256);
    for (let n = 0; n < 256; n++) {
        let c = n;
        for (let k = 0; k < 8; k++) {
            c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
        }
        t[n] = c >>> 0;
    }
    return t;
})();

function crc32(buf) {
    let crc = 0xffffffff;
    for (let i = 0; i < buf.length; i++) {
        crc = crcTable[(crc ^ buf[i]) & 0xff] ^ (crc >>> 8);
    }
    return (crc ^ 0xffffffff) >>> 0;
}

function chunk(type, data) {
    const length = Buffer.alloc(4);
    length.writeUInt32BE(data.length, 0);
    const typeBuf = Buffer.from(type, 'ascii');
    const crcBuf = Buffer.alloc(4);
    crcBuf.writeUInt32BE(crc32(Buffer.concat([typeBuf, data])), 0);
    return Buffer.concat([length, typeBuf, data, crcBuf]);
}

const signature = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

const ihdr = Buffer.alloc(13);
ihdr.writeUInt32BE(W, 0);
ihdr.writeUInt32BE(H, 4);
ihdr[8] = 8;   // bit depth
ihdr[9] = 6;   // color type: RGBA
ihdr[10] = 0;  // compression: deflate
ihdr[11] = 0;  // filter: standard
ihdr[12] = 0;  // interlace: none

const png = Buffer.concat([
    signature,
    chunk('IHDR', ihdr),
    chunk('IDAT', compressed),
    chunk('IEND', Buffer.alloc(0)),
]);

const outPath = path.resolve(__dirname, '..', 'vscode-extension', 'media', 'claw-icon.png');
fs.mkdirSync(path.dirname(outPath), { recursive: true });
fs.writeFileSync(outPath, png);
console.log(`[ok] 生成 ${outPath} (${(png.length / 1024).toFixed(1)} KB)`);
