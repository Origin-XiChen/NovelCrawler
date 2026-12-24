// npm run test:ui builds both sites and ApiDev before running these loopback checks.
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { resolve, join } from 'node:path';

const api = '../spike/csharp-webview2/NovelCrawler.ApiDev/bin/Debug/net10.0';
const { chromium } = createRequire(import.meta.url)(`${api}/.playwright/package`);
const work = await mkdtemp(join(tmpdir(), 'novel-ui-'));
const txt = '【章节】第1章\r\n== 起点 ==\r\n第一章测试正文\r\n\r\n【章节】第2章\r\n== 终点 ==\r\n第二章测试正文';
const errors = [];
let child, exited, browser;
try {
  const dest = join(work, 'downloads/novel');
  await mkdir(dest, { recursive: true });
  await writeFile(join(dest, '样书[甲].txt'), txt);
  await writeFile(join(work, 'bookshelf.json'), JSON.stringify([
    { title: '样书', source: '甲', url: 'https://example.invalid/one', dl_format: 'txt', dl_state: 'done', dl_total: 2 },
    { title: '样书', source: '乙', url: 'https://example.invalid/two', dl_state: 'paused', dl_total: 5, dl_written: 2 },
    { title: '已移除', url: 'file:missing.txt', source: '本地上传' },
  ]));

  const probe = createServer();
  probe.listen(0, '127.0.0.1');
  await once(probe, 'listening');
  const port = probe.address().port;
  await new Promise(resolve => probe.close(resolve));
  const url = `http://127.0.0.1:${port}`;
  child = spawn(process.argv[2] || 'dotnet', [
    resolve('scripts', api, 'NovelCrawler.ApiDev.dll'),
    '--port', String(port), '--web-root', resolve('static'), '--data-dir', work,
  ], {
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'inherit'],
    env: { ...process.env, NOVEL_DATA_DIR: work, NOVEL_USER_DATA_DIR: work },
  });
  exited = once(child, 'exit');
  await Promise.race([
    once(child.stdout, 'data', { signal: AbortSignal.timeout(20000) }),
    exited.then(() => { throw new Error('ApiDev exited before startup'); }),
  ]);
  child.stdout.resume();
  browser = await chromium.launch({ channel: 'msedge', chromiumSandbox: true });
  async function open(width, height, path) {
    const tab = await browser.newPage({ viewport: { width, height } });
    tab.setDefaultTimeout(10000);
    tab.on('pageerror', e => errors.push(e.message));
    await tab.route('**/*', route => route.request().url().startsWith(url + '/') ? route.continue() : route.abort());
    await tab.goto(url + path);
    return tab;
  }

  const desktop = await open(1300, 860, '/app/#/shelf');
  await desktop.getByText('已暂停 · 缺 3 章').waitFor();
  await desktop.getByText('文件不存在').waitFor();
  if (await desktop.locator('.shelf-card').count() !== 3) throw new Error('missing book');
  await desktop.getByRole('button', { name: '阅读', exact: true }).click();
  await desktop.getByText('第一章测试正文').first().waitFor();
  console.log('PASS desktop shelf and lazy reader');
  for (const [path, name] of [['comic', '漫画'], ['mobile', '手机连接']]) {
    await desktop.goto(`${url}/app/#/${path}`);
    await desktop.getByRole('heading', { name, exact: true, level: 1 }).waitFor();
    console.log('PASS desktop lazy ' + path);
  }

  const mobile = await open(390, 844, '/m/#/shelf');
  await mobile.locator('input[type=file]').setInputFiles({
    name: '手机样书.txt', mimeType: 'text/plain', buffer: Buffer.from(txt),
  });
  await mobile.locator('.shelf-row__main').click();
  await mobile.getByRole('button', { name: '开始阅读' }).click();
  await mobile.getByText('第一章测试正文').first().waitFor();
  console.log('PASS mobile file picker -> detail -> local reader');
  if (errors.length) throw new Error(errors.join('\n'));
} finally {
  await browser?.close().catch(() => {});
  if (child?.pid) {
    child.kill();
    await exited;
  }
  await rm(work, { recursive: true, maxRetries: 3 });
}
