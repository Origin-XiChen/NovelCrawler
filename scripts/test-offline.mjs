// Build NovelCrawler.Tests first to reuse the backend's Playwright installation.
import { build } from 'esbuild';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const require = createRequire(import.meta.url);
const { chromium } = require('../spike/csharp-webview2/NovelCrawler.Tests/bin/Debug/net10.0/.playwright/package');
const root = fileURLToPath(new URL('../web-mobile/src/lib/offline/', import.meta.url));
const work = await mkdtemp(join(tmpdir(), 'novel-offline-'));
process.env.NOVEL_DATA_DIR = process.env.NOVEL_USER_DATA_DIR = work;
let browser;
try {
  const bundle = await build({
    stdin: {
      resolveDir: root,
      contents: `
        import * as db from './db';
        import * as reading from './reading';
        import * as local from './localImport';
        import * as sync from './sync';
        import * as upload from './upload';
        import * as transfer from './transfer';
        import { saveServer } from '../connection';
        import { apiUpload as tryUpload } from '../api.ts';
        import JSZip from 'jszip';
        window.test = { db, reading, local, sync, upload, transfer, saveServer, tryUpload, JSZip };
      `,
    },
    bundle: true,
    write: false,
    define: { 'process.env.NODE_ENV': '"production"' },
    plugins: [{
      name: 'local-only',
      setup(b) {
        b.onResolve({ filter: /\/(api|background-download)$/ }, ({ path }) => ({ path, namespace: 'mock' }));
        b.onLoad({ filter: /.*/, namespace: 'mock' }, () => ({ contents: `
          export class ApiError extends Error {}
          export const apiGet = (path, query) => window.readRemote(query);
          export const apiPost = (path, body) => window.send(body);
          export const apiUpload = () => window.send({});
          export const BACKGROUND_DOWNLOAD_AVAILABLE = true;
          export const hasActiveBackgroundDownload = () => false;
          export const listBackgroundDownloads = () => window.items;
          export const readBackgroundDownload = path => window.backgroundFile(path);
          export const removeBackgroundDownload = id => window.removed.push(id);
          export const downloadRequest = () => null;
          export const apiDownload = () => window.download();
          export const downloadInBackground = () => { throw new Error('unexpected native call'); };
        ` }));
      },
    }],
  });
  browser = await chromium.launch({ channel: 'msedge', chromiumSandbox: true });
  const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
  await page.route('**/*', route => route.fulfill({ contentType: 'text/html', body: '<!doctype html>' }));
  await page.goto('http://127.0.0.1/');
  await page.addScriptTag({ content: bundle.outputFiles[0].text });
  const results = await page.evaluate(async () => {
    const { db, reading, local, sync, upload, transfer, saveServer, tryUpload, JSZip } = window.test;
    const results = [];
    const check = (ok, error) => { if (!ok) throw new Error(error); };
    const sample = (text = 'Original text') => new File([text], 'Sample.txt');
    const asZip = async zip => new File([await zip.generateAsync({ type: 'blob' })], 'fixture.zip');
    const connect = (id = 'fixture') => saveServer({
      id, name: id, token: crypto.randomUUID(), baseUrl: `http://${id}.invalid`,
      candidates: ['http://alternate.invalid'],
    });
    async function test(name, body) {
      await db.clearAllLocalData();
      connect();
      window.readRemote = async () => ({ records: {} });
      window.send = async () => ({});
      const book = await local.importLocalFile(sample());
      const write = ch => reading.writeLocalProgress(book, { ch, total: 10, chapters: { [ch]: 1 } });
      try {
        await body(book, write);
        results.push(`PASS ${name}`);
      } catch (e) {
        results.push(`FAIL ${name}: ${e.message}`);
      }
    }
    await test('concurrent reading updates merge chapters', async (book, write) => {
      await Promise.all([write(1), write(2)]);
      const rec = await db.getProgress(book.id);
      check(rec.chapters[1] && rec.chapters[2], 'one chapter lost');
    });
    await test('late response cannot clear a new page', async (book, write) => {
      await write(1);
      window.send = async () => { await write(2); return {}; };
      await sync.syncProgress();
      const rec = await db.getProgress(book.id);
      check(rec.ch === 2 && rec.dirty, 'newer change overwritten or marked synced');
    });
    await test('server merge is reflected locally', async (book, write) => {
      await write(1);
      window.send = async body => ({
        record: { ...body, ch: 3, chapterTitle: 'Three', chapters: { 1: 1, 3: .5 } },
      });
      await sync.syncProgress();
      const rec = await db.getProgress(book.id);
      check(rec.ch === 3 && rec.chapter === 'Three' && !rec.dirty, 'server reply ignored');
    });
    await test('delete while uploading progress', async (book, write) => {
      await write(1);
      window.send = async () => { await db.removeBookData(book.id); return {}; };
      await sync.syncProgress();
      check(!await db.getProgress(book.id), 'orphan record recreated');
    });
    await test('delete while uploading original', async book => {
      window.send = async () => { await db.removeBookData(book.id); return { ok: true }; };
      await upload.pushBookToServer(book);
      check(!await db.getBook(book.id), 'deleted book recreated');
    });
    await test('switching computers cancels the pending upload request', async book => {
      window.readRemote = async () => {
        connect('other');
        return { requested: true };
      };
      let sent = 0;
      window.send = async () => { sent++; return { ok: true }; };
      await upload.syncImportedBooks();
      check(!sent && (await db.getBook(book.id)).syncState === 'pending', 'uploaded to a different computer');
    });
    await test('switching computers during upload never sends a stray acknowledgment', async book => {
      window.readRemote = async () => ({ requested: true });
      let sent = 0;
      window.send = async () => { sent++; connect('other'); return { ok: true }; };
      await upload.syncImportedBooks();
      check(sent === 1 && (await db.getBook(book.id)).syncState === 'pending', 'unexpected ack or sync state');
    });
    await test('automatic retries stay on the original computer', async () => {
      const original = window.fetch;
      let switchServer = false;
      const sent = [];
      window.fetch = async url => {
        const { hostname, pathname } = new URL(url);
        if (hostname === 'fixture.invalid') throw new TypeError('offline');
        if (pathname === '/api/mobile/ping') {
          if (switchServer) connect('other');
        } else sent.push(hostname);
        return Response.json({ ok: true });
      };
      try {
        await tryUpload('/upload', sample());
        check(sent.length === 1 && sent[0] === 'alternate.invalid', 'same-computer retry failed');
        connect();
        switchServer = true;
        let stopped = false;
        try { await tryUpload('/upload', sample()); } catch { stopped = true; }
        check(stopped && sent.length === 1, 'retry forwarded to a different computer');
      } finally { window.fetch = original; }
    });
    await test('re-pairing the same device stops the pending upload', async book => {
      window.readRemote = async () => { connect(); return { requested: true }; };
      let sent = 0;
      window.send = async () => { sent++; return { ok: true }; };
      await upload.syncImportedBooks();
      check(!sent && (await db.getBook(book.id)).syncState === 'pending', 'old request used new pairing');
    });
    await test('re-pairing the same device cancels progress push', async (book, write) => {
      await write(1);
      window.readRemote = async () => { connect(); return { records: {} }; };
      let sent = 0;
      window.send = async () => { sent++; return {}; };
      await sync.syncProgress();
      check(!sent && (await db.getProgress(book.id)).dirty, 'old progress sent to new pairing');
    });
    await test('background book recovery leaves installers and unrelated tasks alone', async () => {
      const zip = new JSZip();
      zip.file('manifest.json', JSON.stringify({ kind: 'txt', file: 'Recovery.txt', total: 1 }));
      zip.file('chapters/00001.json', JSON.stringify({ text: 'Recovered' }));
      window.items = ['NovelCrawler-x.apk.zip', 'Book.epub.zip', 'bundle-123.zip'].map(fileName => ({
        state: 'done', path: fileName, id: fileName, fileName,
      }));
      window.removed = [];
      window.backgroundFile = async () => asZip(zip);
      const count = await transfer.recoverFinishedDownloads();
      check(count === 1 && window.removed.join() === 'bundle-123.zip', 'wrong downloads consumed');
      check((await db.getBook('novel:Recovery.txt')).total === 1, 'book not restored');
    });
    await test('failed replacement rolls back content and source', async book => {
      const put = IDBObjectStore.prototype.put;
      let failed = false;
      IDBObjectStore.prototype.put = function (...args) {
        if (this.name === 'books') throw new DOMException('test quota', 'QuotaExceededError');
        return put.apply(this, args);
      };
      try { await local.importLocalFile(sample('New text')); }
      catch { failed = true; }
      finally { IDBObjectStore.prototype.put = put; }
      check(failed, 'import reported success');
      check((await reading.readLocalChapter(book, 1)).text === 'Original text', 'ZIP replaced');
      check(await (await db.loadSource(book.id)).text() === 'Original text', 'source replaced');
    });
    await test('offline pull is not reported as success', async () => {
      window.readRemote = async () => { throw new Error('offline'); };
      const last = sync.lastSyncAt();
      const result = await sync.syncProgress();
      check(result.failed && sync.lastSyncAt() === last, 'failed pull silently accepted');
    });
    await test('snapshot keeps equals signs in HTML and filenames', async () => {
      const name = '100%=test.epub';
      const zip = new JSZip();
      const html = '<p class="body">a=b</p>';
      zip.file('manifest.json', JSON.stringify({
        kind: 'snapshot', books: [{ file: name, data: `data/${encodeURIComponent(name)}.js` }],
      }));
      zip.file(`data/${name}.js`, 'window.__SNAP_DATA__ = window.__SNAP_DATA__ || {};' +
        `window.__SNAP_DATA__[${JSON.stringify(name)}] = ${JSON.stringify({ chapters: [{ html }] })};`);
      const book = await local.importLocalFile(await asZip(zip));
      check(book.format === 'epub' && (await reading.readLocalChapter(book, 1)).html === html, 'snapshot corrupted');
    });
    await test('incomplete bundle cannot replace a local book', async book => {
      await db.markUploaded(book);
      const zip = new JSZip();
      zip.file('manifest.json', JSON.stringify({ kind: 'txt', file: book.file, total: 2 }));
      zip.file('chapters/00001.json', JSON.stringify({ text: 'Replacement' }));
      let refused = false;
      try { await local.importLocalFile(await asZip(zip)); } catch { refused = true; }
      check(refused && (await reading.readLocalChapter(book, 1)).text === 'Original text', 'bad bundle accepted');
    });
    await test('a valid bundle must not discard a pending original', async (book, write) => {
      await write(1);
      const zip = new JSZip();
      zip.file('manifest.json', JSON.stringify({ kind: 'txt', file: book.file, total: 1 }));
      zip.file('chapters/00001.json', JSON.stringify({ text: 'Replacement' }));
      const bundle = await asZip(zip);
      let refused = false;
      try { await local.importLocalFile(bundle); } catch { refused = true; }
      check(refused && (await db.getBook(book.id)).syncState === 'pending', 'original replaced');
      check(await (await db.loadSource(book.id)).text() === 'Original text', 'source lost');
      check((await db.getProgress(book.id)).dirty, 'progress lost');
      check((await reading.readLocalChapter(book, 1)).text === 'Original text', 'content lost');
      await db.markUploaded(book);
      await local.importLocalFile(bundle);
      check((await reading.readLocalChapter(book, 1)).text === 'Replacement', 'retry after upload failed');
    });
    await test('preview never hides the original', async book => {
      const opened = await local.importLocalFile(sample('Preview'), { online: true });
      check(opened.origin === 'import' && (await db.getBook(book.id)).origin === 'import', 'book hidden');
      check((await reading.readLocalChapter(book, 1)).text === 'Original text', 'book replaced');
    });
    await test('short preface and CR-only line endings', async () => {
      const chapters = local.parseTxtChapters('Preface\rChapter 1\rOne\rChapter 2\rTwo', 'Fixture');
      check(chapters.map(c => c.text).join('/') === 'Preface/One/Two', 'missing content');
    });
    await test('large shelf batches progress and shares concurrent sync', async book => {
      const chunk = await db.loadChunk(book.id);
      for (let i = 0; i < 20; i++) {
        await db.storeBundle({ ...book, id: `novel:${'样书'.repeat(30)}${i}.txt` }, chunk);
      }
      const seen = [];
      window.readRemote = async query => {
        const ids = query.book;
        check(ids.reduce((n, id) => n + encodeURIComponent(id).length + 6, 0) <= 6000, 'request too long');
        seen.push(...ids);
        return { records: {} };
      };
      await Promise.all([sync.syncProgress(), sync.syncProgress()]);
      check(seen.length === 21 && new Set(seen).size === 21, 'missing or duplicate requests');
    });
    return results;
  });
  for (const result of results) console.log(result);
  if (results.some(result => result.startsWith('FAIL'))) process.exitCode = 1;
} finally {
  await browser?.close();
  await rm(work, { recursive: true });
}
