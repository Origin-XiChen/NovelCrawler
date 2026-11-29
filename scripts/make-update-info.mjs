// 为 C# 宿主安装包生成 electron-updater 兼容的 latest.yml 与 .blockmap。
// 1.7.10+ 客户端只读 GitHub 资产的 sha256 digest；1.7.9 及更早仍依赖 latest.yml。
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const { buildBlockMap } = require('app-builder-lib/out/targets/blockmap/blockmap.js');

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const version = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8')).version;
const outDir = path.join(root, 'spike', 'csharp-webview2', 'installer', 'out');
const setupName = `NovelCrawler-Setup-${version}.exe`;
const setupPath = path.join(outDir, setupName);

if (!fs.existsSync(setupPath)) {
    throw new Error(`缺少安装包：${setupPath}（先运行 pack.ps1）`);
}

const blockMapPath = `${setupPath}.blockmap`;
const { sha512 } = await buildBlockMap(setupPath, 'gzip', blockMapPath);
const { size } = fs.statSync(setupPath);

const latest = [
    `version: ${version}`,
    'files:',
    `  - url: ${setupName}`,
    `    sha512: ${sha512}`,
    `    size: ${size}`,
    `path: ${setupName}`,
    `sha512: ${sha512}`,
    `releaseDate: '${new Date().toISOString()}'`,
    '',
].join('\n');

fs.writeFileSync(path.join(outDir, 'latest.yml'), latest);
console.log(`latest.yml 与 blockmap 已生成：${setupName}（${size} 字节）`);