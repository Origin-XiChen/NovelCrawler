/**
 * 本地导入:手机自己选中的 EPUB/TXT 在浏览器里解析成与电脑端离线包
 * 相同的结构(manifest + chapters + assets),旧离线 ZIP 则原样入库。
 * 读章节/图片仍然只走 db.ts + reading.ts,不另开一套阅读逻辑。
 */
import JSZip from 'jszip';
import { checkBundle } from './bundle';
import {
  getBook,
  loadSource,
  storeBundle,
  type ChapterRef,
  type LocalBook,
} from './db';
import { announceLibraryChange } from './useLibrary';

export const BUNDLE_VERSION = 2;

/** 与 reading.ts 的 ASSET_RE 同一条规则 */
const ASSET_RE = /\/api\/epub_asset\?[^"'()\s]*?[&?]path=([^"'()\s)]+)/g;

interface BundleManifest {
  bundle_version: number;
  kind: 'txt' | 'epub' | 'comic' | 'snapshot';
  id: string;
  title: string;
  file: string;
  chapters: ChapterRef[];
  total: number;
  assets: Record<string, string>;
  cover: string;
  src_size: number;
  src_mtime: number;
  generated: number;
  num_pages?: number;
  /** 书籍简介(来自 OPDS summary 等外部元数据) */
  description?: string;
  meta?: unknown;
  /** kind==="snapshot":电脑端「整包离线」里装了多本书 */
  books?: SnapshotBook[];
  /** 同一个包里附带的漫画(按页图打包) */
  comics?: SnapshotComic[];
}

interface SnapshotComic {
  title: string;
  /** 包内目录,形如 comics/<URL编码标题> */
  dir: string;
  pages: number;
  /** 每话起始页(1 基)与页数,供目录/按话跳转 */
  chapters?: { label: string; from: number; pages: number }[];
}

interface SnapshotBook {
  file: string;
  title?: string;
  size?: number;
  chapters?: number;
  has_data?: boolean;
  data: string;
  /** 包内封面路径(covers/xxx),没有则由 App 用首字渐变兜底 */
  cover?: string;
}

export interface LocalImportProgress {
  /** 当前第几个文件(从 1 开始) */
  index: number;
  total: number;
  name: string;
  detail: string;
}

export interface LocalImportOutcome {
  imported: LocalBook[];
  failed: { name: string; error: string }[];
}

export async function importLocalFiles(
  files: File[],
  onProgress?: (p: LocalImportProgress) => void,
): Promise<LocalImportOutcome> {
  const outcome: LocalImportOutcome = { imported: [], failed: [] };
  const usable = files.filter((file) => file && file.size > 0);
  for (let i = 0; i < usable.length; i += 1) {
    const file = usable[i];
    onProgress?.({
      index: i + 1,
      total: usable.length,
      name: file.name,
      detail: `正在解析 ${i + 1}/${usable.length}`,
    });
    try {
      outcome.imported.push(await importLocalFile(file));
    } catch (cause) {
      outcome.failed.push({
        name: file.name,
        error: cause instanceof Error ? cause.message : String(cause),
      });
    }
  }
  return outcome;
}

export interface LocalImportOptions {
  /** true=在线缓存:可阅读但不进书架(再点「下载」会转正) */
  online?: boolean;
  /** 外部元数据里的书名(OPDS 标题),优先于 EPUB 内嵌标题 */
  title?: string;
  /** 书籍简介,写进 manifest 供详情页展示 */
  description?: string;
}

export function importLocalFile(file: File, options: LocalImportOptions = {}): Promise<LocalBook> {
  const name = file.name.toLowerCase();
  if (name.endsWith('.zip')) return importBundleZip(file);
  if (name.endsWith('.epub')) return importEpub(file, options);
  if (name.endsWith('.txt')) return importTxt(file, options);
  return Promise.reject(new Error('只支持 EPUB、TXT 和 NovelCrawler 离线 ZIP'));
}

// ---------------- 旧离线 ZIP:已经是目标结构,直接入库 ----------------

async function importBundleZip(file: File): Promise<LocalBook> {
  let zip: JSZip;
  try {
    zip = await JSZip.loadAsync(file);
  } catch {
    throw new Error('ZIP 解析失败,文件可能已损坏');
  }
  const manifestFile = zip.file('manifest.json');
  if (!manifestFile) {
    throw new Error('这个 ZIP 里没有 manifest.json,不是 NovelCrawler 离线包');
  }
  let manifest: BundleManifest;
  try {
    manifest = JSON.parse(await manifestFile.async('string')) as BundleManifest;
  } catch {
    throw new Error('manifest.json 内容损坏');
  }
  // 整包快照走自己的 schema,不受 bundle_version 约束 —— 它只是"一包多本"的容器。
  // 这一步必须放在版本校验之前,否则 pack 端写了更高版本号就会被误判为"包太新"。
  if (manifest.kind === 'snapshot') {
    // 电脑端整包快照:多本书共用一个 zip,章节在 data/<书名>.json 里。
    // 这里按 App 的 bundle 布局(chapters/NNNNN.json)给每本书重新打包一份,
    // 之后的阅读/进度逻辑与普通导入完全一致。
    const imported = await importSnapshotZip(zip, manifest);
    if (!imported.length) throw new Error('离线包里没有可导入的书');
    // 包里可能附带了原文件(EPUB/PDF),App 只读正文与页图,这里只是让用户知道体积花在哪
    if (Object.keys(zip.files).some((name) => name.startsWith('files/'))) {
      console.info('[import] 离线包包含原文件目录 files/,已忽略(仅内置 HTML 阅读器使用)');
    }
    return imported[0];
  }
  if ((manifest.bundle_version || 0) > BUNDLE_VERSION) {
    throw new Error(
      `离线包版本过新（包 v${manifest.bundle_version}，App 支持 v${BUNDLE_VERSION}）：` +
        '请把手机 App 升级到最新版后再导入',
    );
  }
  if (!manifest.kind || !manifest.file) throw new Error('manifest.json 缺少必要字段');

  const comic = manifest.kind === 'comic';
  const id = comic
    ? manifest.id || `comic:${manifest.title}/${manifest.file}`
    : `novel:${manifest.file}`;
  const total = checkBundle(zip, manifest);

  const title =
    manifest.title ||
    (comic ? manifest.file : manifest.file.replace(/\.[^.]+$/, ''));
  const book: LocalBook = {
    id,
    kind: comic ? 'comic' : 'novel',
    format: manifest.kind,
    title,
    file: manifest.file,
    total,
    chapters: manifest.chapters || [],
    assets: manifest.assets || {},
    coverArc: manifest.cover || '',
    description: manifest.description,
    size: file.size,
    srcMtime: Math.round(manifest.src_mtime || 0),
    srcSize: manifest.src_size || 0,
    importedAt: Date.now(),
    serverId: '',
    serverName: '本地导入',
    origin: 'import',
  };
  return storeBundle(book, file);
}

// ---------------- EPUB:浏览器内解析,重建离线包 ----------------

async function importEpub(file: File, options: LocalImportOptions = {}): Promise<LocalBook> {
  const zip = await JSZip.loadAsync(file);
  const containerFile = zip.file('META-INF/container.xml');
  if (!containerFile) throw new Error('不是有效的 EPUB(缺少 META-INF/container.xml)');
  const container = parseXml(await containerFile.async('string'));
  const rootfile = elements(container, 'rootfile')[0];
  const opfPath = normalizePath(rootfile?.getAttribute('full-path') || '');
  const opfFile = opfPath ? zip.file(opfPath) : null;
  if (!opfFile) throw new Error('EPUB 的 OPF 文件缺失或损坏');

  const opf = parseXml(await opfFile.async('string'));
  const base = posixDir(opfPath);
  const items = elements(opf, 'item');
  const manifest = new Map<string, { path: string; properties: string }>();
  for (const item of items) {
    const id = item.getAttribute('id');
    const href = item.getAttribute('href');
    if (!id || !href) continue;
    manifest.set(id, {
      path: resolvePath(base, href),
      properties: item.getAttribute('properties') || '',
    });
  }
  const spine = elements(opf, 'itemref')
    .map((item) => item.getAttribute('idref') || '')
    .filter(Boolean);

  const rawChapters: { path: string; raw: string }[] = [];
  for (const idref of spine) {
    const entry = manifest.get(idref);
    if (!entry) continue;
    const chapterFile = zip.file(entry.path);
    if (!chapterFile) continue;
    rawChapters.push({ path: entry.path, raw: await decodeZipText(chapterFile) });
  }
  if (!rawChapters.length) throw new Error('EPUB 里没有可读的正文章节');

  const output = new JSZip();
  const assets: Record<string, string> = {};
  const chapters: ChapterRef[] = [];
  const pendingAssets: { path: string; arc: string }[] = [];

  const addAsset = (path: string): string => {
    const existing = assets[path];
    if (existing) return existing;
    if (!zip.file(path)) return ''; // 资源缺失:正文照读,坏图由阅读器兜底
    const ext = assetExt(path);
    const arc = `assets/${String(Object.keys(assets).length + 1).padStart(4, '0')}${ext}`;
    assets[path] = arc;
    pendingAssets.push({ path, arc });
    return arc;
  };

  const writeChapter = (idx: number, title: string, html: string, text: string) => {
    output.file(
      chapterName(idx),
      JSON.stringify({ idx, title, html, text }),
    );
    chapters.push({ idx, title });
  };

  let cover = '';
  const titleTag = elements(opf, 'title')[0]?.textContent?.trim() || '';

  // 单文件 EPUB(旧版导出)按 <h2 id="cN"> 锚点分章,与电脑端规则一致
  if (rawChapters.length === 1) {
    const single = rawChapters[0];
    const anchors = [...single.raw.matchAll(/<h2[^>]*id=["']c\d+["'][^>]*>([\s\S]*?)<\/h2>/gi)];
    if (anchors.length > 1) {
      const starts = anchors.map((a) => a.index || 0);
      for (let k = 0; k < anchors.length; k += 1) {
        const segment = single.raw.slice(starts[k], starts[k + 1] ?? single.raw.length);
        const heading = stripTags(anchors[k][1]).trim();
        const chapterTitle = heading || `第${k + 1}章`;
        const html = await processEpubChapter(segment, single.path, zip);
        collectAssets(html, addAsset);
        // 锚点为空时是自动章节名，与正文无关，去重可能误删正文标题 —— 跳过
        const clean = heading
          ? dedupeTitle(html, stripHtml(segment), chapterTitle)
          : { html, text: stripHtml(segment) };
        writeChapter(k + 1, chapterTitle, clean.html, clean.text);
      }
      rawChapters.length = 0;
    }
  }

  for (const chapter of rawChapters) {
    const titleMatch = /<title[^>]*>([^<]+)<\/title>/i.exec(chapter.raw);
    const realTitle = titleMatch?.[1]?.trim() || '';
    const title = realTitle || `第${chapters.length + 1}章`;
    const html = await processEpubChapter(chapter.raw, chapter.path, zip);
    collectAssets(html, addAsset);
    if (!cover) {
      const first = [...html.matchAll(ASSET_RE)]
        .map((m) => safeDecode(m[1]))
        .find((p) => /\.(jpe?g|png|gif|webp|bmp)$/i.test(p) && /cover/i.test(p));
      if (first) cover = addAsset(first);
    }
    // 只有 EPUB 自带真实标题才去重；缺标题的章节是「第N章」自动名，
    // 与正文无关，去重可能误删正文里的真标题 —— 宁可不删
    const clean = realTitle
      ? dedupeTitle(html, stripHtml(chapter.raw), title)
      : { html, text: stripHtml(chapter.raw) };
    writeChapter(chapters.length + 1, title, clean.html, clean.text);
  }

  const coverPath = epubCoverPath(opf, manifest, base);
  if (coverPath && !assets[coverPath]) {
    const arc = addAsset(coverPath);
    if (!cover) cover = arc;
  }

  for (const asset of pendingAssets) {
    const entry = zip.file(asset.path);
    if (!entry) continue;
    output.file(asset.arc, await entry.async('uint8array'), { compression: 'STORE' });
  }

  const title = options.title?.trim() || titleTag || fileTitle(file.name);
  const manifestData: BundleManifest = {
    bundle_version: BUNDLE_VERSION,
    kind: 'epub',
    id: `novel:${file.name}`,
    title,
    file: file.name,
    chapters,
    total: chapters.length,
    assets,
    cover,
    src_size: file.size,
    src_mtime: Math.round((file.lastModified || Date.now()) / 1000),
    generated: Math.floor(Date.now() / 1000),
    description: options.description?.trim() || undefined,
  };
  output.file('manifest.json', JSON.stringify(manifestData, null, 2));
  const blob = await output.generateAsync({ type: 'blob', compression: 'DEFLATE' });
  return persistBundle(manifestData, blob, file, options);
}

function parseXml(text: string): Document {
  const doc = new DOMParser().parseFromString(text, 'application/xml');
  if (doc.getElementsByTagName('parsererror').length) {
    throw new Error('EPUB 的 XML 格式损坏');
  }
  return doc;
}

/** 按 localName 取元素,兼容各家不规范的命名空间写法 */
function elements(root: Document | Element, localName: string): Element[] {
  const out: Element[] = [];
  const walk = (node: Element) => {
    for (const child of Array.from(node.children)) {
      if (child.localName === localName) out.push(child);
      walk(child);
    }
  };
  if (root.nodeType === 9) {
    const doc = root as Document;
    if (doc.documentElement) walk(doc.documentElement);
  } else {
    walk(root as Element);
  }
  return out;
}

async function decodeZipText(file: JSZip.JSZipObject): Promise<string> {
  const bytes = await file.async('uint8array');
  try {
    return new TextDecoder('utf-8', { fatal: true }).decode(bytes);
  } catch {
    return new TextDecoder('gb18030').decode(bytes);
  }
}

function stripTags(html: string): string {
  return html.replace(/<[^>]+>/g, '');
}

/** HTML 片段 → 归一化纯文本(解实体,仅用于标题比对) */
function plainText(html: string): string {
  const doc = new DOMParser().parseFromString(`<body>${html}</body>`, 'text/html');
  return (doc.body.textContent || '').replace(/\s+/g, ' ').trim();
}

/**
 * EPUB 正文常自带与章节标题相同的首个标题元素(如 <h2>第一话 神隐</h2>),
 * 阅读器本身会渲染章节标题,这里去掉正文里的重复一份。
 */
function dedupeTitle(html: string, text: string, title: string): { html: string; text: string } {
  const key = plainText(title);
  if (!key) return { html, text };
  let nextHtml = html;
  const match = /<(h[1-6])\b[^>]*>([\s\S]*?)<\/\1>/i.exec(html);
  if (match && plainText(match[2]) === key) {
    nextHtml = html.slice(0, match.index) + html.slice(match.index + match[0].length);
  }
  const lines = text.split('\n');
  const first = lines.findIndex((line) => line.trim());
  if (first >= 0 && plainText(lines[first]) === key) lines.splice(first, 1);
  return { html: nextHtml, text: lines.join('\n') };
}

function posixDir(path: string): string {
  const slash = path.lastIndexOf('/');
  return slash >= 0 ? path.slice(0, slash) : '';
}

function normalizePath(path: string): string {
  const parts: string[] = [];
  for (const part of path.replace(/\\/g, '/').split('/')) {
    if (!part || part === '.') continue;
    if (part === '..') parts.pop();
    else parts.push(part);
  }
  return parts.join('/');
}

function resolvePath(baseDir: string, href: string): string {
  const clean = href.split('#')[0];
  return normalizePath(baseDir ? `${baseDir}/${clean}` : clean);
}

/** 与电脑端 quote() 一致:括号/单引号也编码,避免打断阅读器的资源地址正则 */
function assetUrl(path: string): string {
  return `/api/epub_asset?file=local&path=${encodeURIComponent(path).replace(
    /[()']/g,
    (c) => `%${c.charCodeAt(0).toString(16).toUpperCase()}`,
  )}`;
}

function assetExt(path: string): string {
  const match = /(\.[^./\\]{1,6})$/.exec(path);
  return match ? match[1].toLowerCase() : '.bin';
}

function isExternal(src: string): boolean {
  return /^(data:|https?:|\/\/|blob:)/i.test(src);
}

function safeDecode(value: string): string {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

function collectAssets(html: string, add: (path: string) => string): void {
  for (const match of html.matchAll(ASSET_RE)) add(safeDecode(match[1]));
}

function replaceAttr(attrs: string, attr: string, value: string): string {
  const re = new RegExp(`(${attr}\\s*=\\s*)("([^"]*)"|'([^']*)'|([^\\s>]+))`, 'i');
  const match = re.exec(attrs);
  if (!match) return attrs;
  return attrs.slice(0, match.index) + `${attr}="${value}"` + attrs.slice(match.index + match[0].length);
}

function rewriteSrc(attrs: string, chapterPath: string, attr = 'src'): string {
  const re = new RegExp(`(?:^|\\s)${attr}\\s*=\\s*("([^"]*)"|'([^']*)'|([^\\s>]+))`, 'i');
  const match = re.exec(attrs);
  if (!match) return attrs;
  const src = (match[2] ?? match[3] ?? match[4] ?? '').trim();
  if (!src || isExternal(src)) return attrs;
  const full = resolvePath(posixDir(chapterPath), src);
  return replaceAttr(attrs, attr, assetUrl(full));
}

function rewriteCssUrls(css: string, cssPath: string): string {
  const base = posixDir(cssPath);
  return css.replace(/url\(\s*(['"]?)([^'")\s]*)\1\s*\)/gi, (whole, quote: string, inner: string) => {
    const value = (inner || '').trim();
    if (!value || isExternal(value) || value.startsWith('/')) return whole;
    return `url(${quote}${assetUrl(resolvePath(base, value))}${quote})`;
  });
}

async function processEpubChapter(raw: string, chapterPath: string, zip: JSZip): Promise<string> {
  const styleBlocks = [...raw.matchAll(/<style[^>]*>([\s\S]*?)<\/style>/gi)].map((m) => m[1]);
  for (const link of raw.matchAll(
    /<link[^>]*rel\s*=\s*["']stylesheet["'][^>]*href\s*=\s*["']([^"']+)["'][^>]*\/?>/gi,
  )) {
    const href = link[1];
    if (isExternal(href)) continue;
    const cssPath = resolvePath(posixDir(chapterPath), href);
    const cssFile = zip.file(cssPath);
    if (!cssFile) continue;
    const css = rewriteCssUrls(await decodeZipText(cssFile), cssPath);
    styleBlocks.push(css);
  }

  let html = raw.replace(/<(script|head|nav)[\s\S]*?<\/\1>/gi, '');
  if (styleBlocks.length) {
    const safe = styleBlocks
      .join('\n')
      .replace(/@import[^;]*;?/gi, '')
      .replace(/\bfont-family\s*:\s*[^;}]+;?/gi, '')
      .replace(/(?<![\w-])\bfont\s*:\s*[^;}]+;?/gi, '');
    html = `<style>${safe}</style>\n${html}`;
  }
  html = html.replace(/<\/?(html|body)[^>]*>/gi, '');
  html = html.replace(/<img([^>]*)>/gi, (_whole, attrs: string) => `<img${rewriteSrc(attrs, chapterPath)}>`);
  html = html.replace(/<audio([^>]*)>/gi, (_whole, attrs: string) => `<audio${rewriteSrc(attrs, chapterPath)}>`);
  html = html.replace(/<video([^>]*)>/gi, (_whole, attrs: string) => `<video${rewriteSrc(attrs, chapterPath)}>`);
  html = html.replace(/<source([^>]*)>/gi, (_whole, attrs: string) => `<source${rewriteSrc(attrs, chapterPath)}>`);
  html = html.replace(/<image([^>]*)>/gi, (_whole, attrs: string) => {
    const attr = /\bxlink:href\s*=/i.test(attrs) ? 'xlink:href' : 'href';
    return `<image${rewriteSrc(attrs, chapterPath, attr)}>`;
  });
  html = html.replace(/\son\w+\s*=\s*("[^"]*"|'[^']*'|[^\s>]+)/gi, '');
  html = html.replace(/href\s*=\s*("([^"]*)"|'([^']*)'|([^\s>]+))/gi, (whole, _a, double, single, bare) => {
    const value = String(double ?? single ?? bare ?? '').trim().toLowerCase();
    return value.startsWith('javascript:') || value.startsWith('vbscript:') ? '' : whole;
  });
  return html;
}

function stripHtml(html: string): string {
  const withBreaks = html
    .replace(/<(script|style|head|nav)[\s\S]*?<\/\1>/gi, '')
    .replace(/<br[^>]*>/gi, '\n')
    .replace(/<\/(p|div|h[1-6]|li)>/gi, '\n')
    .replace(/<[^>]+>/g, '');
  const doc = new DOMParser().parseFromString(`<body>${withBreaks}</body>`, 'text/html');
  const text = doc.body.textContent || '';
  return text
    .split('\n')
    .map((line) => line.trim())
    .filter(Boolean)
    .join('\n')
    .replace(/\n{3,}/g, '\n\n');
}

function epubCoverPath(
  opf: Document,
  manifest: Map<string, { path: string; properties: string }>,
  base: string,
): string {
  const coverItem = elements(opf, 'item').find((item) =>
    (item.getAttribute('properties') || '').split(/\s+/).includes('cover-image'),
  );
  if (coverItem) {
    const href = coverItem.getAttribute('href');
    if (href) return resolvePath(base, href);
  }
  const meta = elements(opf, 'meta').find((item) => item.getAttribute('name') === 'cover');
  const refId = meta?.getAttribute('content')?.trim();
  return refId ? manifest.get(refId)?.path || '' : '';
}

// ---------------- TXT:识别电脑端章节标记,没有标记就整本当一章 ----------------

/** UTF-8 优先，出现替换符再按 GB18030 试一次（中文 TXT 两种编码都常见）。 */
async function decodeTxt(file: Blob): Promise<string> {
  const bytes = await file.arrayBuffer();
  let text = new TextDecoder('utf-8').decode(bytes);
  if (text.includes('\uFFFD') || looksGarbled(text)) {
    try {
      text = new TextDecoder('gb18030').decode(bytes);
    } catch {
      // UTF-8 结果已经是最好的一版
    }
  }
  return text.replace(/^\uFEFF/, '');
}

async function importTxt(file: File, options: LocalImportOptions): Promise<LocalBook> {
  const text = await decodeTxt(file);
  const title = options.title || fileTitle(file.name);
  const chapters = parseTxtChapters(text, title);
  if (!chapters.length) throw new Error('TXT 里没有找到正文');

  const output = new JSZip();
  const toc: ChapterRef[] = [];
  chapters.forEach((chapter, index) => {
    const idx = index + 1;
    output.file(chapterName(idx), JSON.stringify({ idx, title: chapter.title, text: chapter.text }));
    toc.push({ idx, title: chapter.title });
  });
  const manifestData: BundleManifest = {
    bundle_version: BUNDLE_VERSION,
    kind: 'txt',
    id: `novel:${file.name}`,
    title,
    file: file.name,
    chapters: toc,
    total: toc.length,
    assets: {},
    cover: '',
    src_size: file.size,
    src_mtime: Math.round((file.lastModified || Date.now()) / 1000),
    generated: Math.floor(Date.now() / 1000),
  };
  output.file('manifest.json', JSON.stringify(manifestData, null, 2));
  const blob = await output.generateAsync({ type: 'blob', compression: 'DEFLATE' });
  return persistBundle(manifestData, blob, file, options);
}

/** 在线缓存:可读但不占书架,不保存原文件,也不回传电脑 */
async function persistBundle(
  manifest: BundleManifest,
  blob: Blob,
  file: File,
  options: LocalImportOptions = {},
): Promise<LocalBook> {
  const online = Boolean(options.online);
  const id = `novel:${manifest.file}`;
  const book: LocalBook = {
    id,
    kind: 'novel',
    format: manifest.kind === 'epub' ? 'epub' : 'txt',
    title: manifest.title,
    file: manifest.file,
    total: manifest.total,
    chapters: manifest.chapters,
    assets: manifest.assets,
    coverArc: manifest.cover,
    description: manifest.description,
    size: blob.size,
    srcMtime: Math.round((file.lastModified || Date.now()) / 1000),
    srcSize: file.size,
    importedAt: Date.now(),
    serverId: '',
    serverName: online ? '在线缓存' : '本地导入',
    origin: online ? 'online' : 'import',
    syncState: online ? undefined : 'pending',
  };
  return storeBundle(book, blob, { source: online ? undefined : file });
}

/** 解出来大量替换符通常是编码猜错了,给 GB18030 一次机会 */
function looksGarbled(text: string): boolean {
  const sample = text.slice(0, 4000);
  if (!sample) return false;
  let bad = 0;
  for (const char of sample) {
    if (char === '\uFFFD') bad += 1;
  }
  return bad / sample.length > 0.005;
}

/**
 * 手机端分章必须比电脑端激进：一章塞进多栏 DOM 后，浏览器要为整章算换行，
 * 几十万字会让 WebView 主线程卡死。所以除了识别常见章节标题，还会把超长章
 * 按段落二次切开——宁可目录多几段，也不能有一章大到滑不动。
 */
const CHAPTER_TARGET_CHARS = 9000;
const CHAPTER_MAX_CHARS = 14000;

const CN_NUM = '[零〇一二三四五六七八九十百千两0-9]+';
const LATIN_NUM = '[0-9IVXLC]+';
const HEADING_RE = new RegExp(
  '^[【\\[（(]?\\s*(?:' +
    `第\\s*${CN_NUM}\\s*[章节回卷部篇集折幕出]\\s*(?:[：:、.．\\-—]?\\s*.{0,22})?` +
    `|(?:chapter|volume|vol\\.?|part|section|book)\\s+${LATIN_NUM}\\s*(?:[：:、.．\\-—]?\\s*.{0,22})?` +
    '|(?:序章|序言|自序|楔子|引子|序|尾声|终章|结局|大结局|后记|后序|后传|番外(?:篇)?|外传|结语|附录)' +
    '(?:\\s*[：:、.．\\-—]\\s*.{0,22})?' +
  ')\\s*[】\\])）]?\\s*$',
  'i',
);

/** 返回这一行作为章节标题时的文字，否则 null。 */
function headingOf(raw: string): string | null {
  const line = raw.trim();
  if (!line || line.length > 40) return null;
  // 目录里的点线、正文里的句号/问号都不是标题
  if (/[…]{2,}|\.{3,}/.test(line)) return null;
  if (/[。！？!?；;]/.test(line)) return null;
  return HEADING_RE.test(line) ? line : null;
}

/** 把超长正文按段落边界切成若干段，单段实在太长再按字数硬切。 */
function chunkText(text: string, target: number): string[] {
  const parts: string[] = [];
  let buf = '';
  const flush = () => {
    if (buf.trim()) parts.push(buf.trim());
    buf = '';
  };
  for (const para of text.split(/\r?\n/)) {
    if (buf && buf.length >= target && !para.trim()) {
      flush(); // 空行是天然分段点
      continue;
    }
    if (buf && buf.length + para.length + 1 > target) flush();
    buf += (buf ? '\n' : '') + para;
    while (buf.length > target * 1.5) {
      const cut = buf.lastIndexOf('\n', target);
      const pos = cut > target / 2 ? cut : target;
      parts.push(buf.slice(0, pos).trim());
      buf = buf.slice(pos).replace(/^\r?\n/, '');
    }
  }
  flush();
  return parts;
}

function splitOversized(
  chapters: { title: string; text: string }[],
  fallbackTitle: string,
): { title: string; text: string }[] {
  const out: { title: string; text: string }[] = [];
  for (const chapter of chapters) {
    const text = chapter.text.trim();
    if (!text) continue;
    const title = chapter.title.trim() || fallbackTitle;
    if (text.length <= CHAPTER_MAX_CHARS) {
      out.push({ title, text });
      continue;
    }
    const parts = chunkText(text, CHAPTER_TARGET_CHARS);
    parts.forEach((part, index) => {
      out.push({
        title: parts.length > 1 ? `${title}（${index + 1}/${parts.length}）` : title,
        text: part,
      });
    });
  }
  return out;
}

export function parseTxtChapters(text: string, fallbackTitle: string): { title: string; text: string }[] {
  const lines = text.split(/\r\n?|\n/);

  // 1) 本项目导出的 TXT 有自己的分章标记，优先按它切，标题沿用 == 标题 ==
  const nativeMark = /^【章节】第(?:\d+|[一二三四五六七八九十百千零两]+)章$/;
  if (lines.some((raw) => nativeMark.test(raw.trim()))) {
    const chapters: { title: string; text: string }[] = [];
    let current: { title: string; lines: string[] } | null = null;
    const close = () => {
      if (current) chapters.push({ title: current.title, text: current.lines.join('\n').trim() });
    };
    for (const raw of lines) {
      const line = raw.trim();
      if (nativeMark.test(line)) {
        close();
        current = { title: '', lines: [] };
        continue;
      }
      if (!current) continue;
      const head = /^==\s*(.+?)\s*==$/.exec(line);
      if (head && !current.title) {
        current.title = head[1].trim();
        continue;
      }
      current.lines.push(raw);
    }
    close();
    const result = splitOversized(chapters, fallbackTitle);
    if (result.length) return result;
  }

  // 2) 普通 TXT：认「第 N 章 / Chapter N / 序章」这类独占一行的标题。
  //    只有一个候选多半是正文里的巧合，不拿它当分章依据。
  const candidates: { index: number; title: string }[] = [];
  lines.forEach((raw, index) => {
    const title = headingOf(raw);
    if (title) candidates.push({ index, title });
  });
  if (candidates.length >= 2) {
    const chapters: { title: string; text: string }[] = [];
    candidates.forEach((candidate, i) => {
      const end = i + 1 < candidates.length ? candidates[i + 1].index : lines.length;
      const body = lines.slice(candidate.index + 1, end).join('\n').trim();
      if (body) chapters.push({ title: candidate.title, text: body });
    });
    // 标题前面的正文（比如开篇引言）单独成章，别丢掉
    const preamble = lines.slice(0, candidates[0].index).join('\n').trim();
    if (preamble) chapters.unshift({ title: fallbackTitle, text: preamble });
    const result = splitOversized(chapters, fallbackTitle);
    if (result.length >= 2) return result;
  }

  // 3) 找不到章节标题（或标题太稀疏）：按字数主动分段，保证永远不会有单章卡死。
  return splitOversized([{ title: fallbackTitle, text: text.trim() }], fallbackTitle);
}

/**
 * 给已经导入的大 TXT 重新分章：用保留的原文件重跑解析，并尽量把阅读进度
 * 按章节标题映射到新目录（标题对不上就回到第 1 章，但书不会丢）。
 */
export async function rechapterLocalBook(id: string): Promise<{ chapters: number }> {
  const [book, source] = await Promise.all([getBook(id), loadSource(id)]);
  if (!book || book.kind !== 'novel' || book.format !== 'txt') {
    throw new Error('只有本地 TXT 可以重新分章');
  }
  if (!source) throw new Error('这本书的原文件已不在手机里，请从书架删除后重新导入');

  const title = book.title || fileTitle(book.file);
  const chapters = parseTxtChapters(await decodeTxt(source), title);
  if (!chapters.length) throw new Error('没能从原文件里解析出正文');

  const output = new JSZip();
  const toc: ChapterRef[] = [];
  chapters.forEach((chapter, index) => {
    const idx = index + 1;
    output.file(chapterName(idx), JSON.stringify({ idx, title: chapter.title, text: chapter.text }));
    toc.push({ idx, title: chapter.title });
  });
  output.file(
    'manifest.json',
    JSON.stringify({
      bundle_version: BUNDLE_VERSION,
      kind: 'txt',
      id: book.id,
      title: book.title,
      file: book.file,
      chapters: toc,
      total: toc.length,
      assets: {},
      cover: '',
      src_size: book.srcSize || source.size,
      src_mtime: book.srcMtime || Math.round(Date.now() / 1000),
      generated: Math.floor(Date.now() / 1000),
      description: book.description,
    }),
  );
  const blob = await output.generateAsync({ type: 'blob', compression: 'DEFLATE' });
  // 同名章节按出现顺序一一对应，避免分章后沿用旧序号把进度套到另一章。
  const byTitle = new Map<string, number[]>();
  for (const item of toc) {
    const title = item.title.trim();
    if (!byTitle.has(title)) byTitle.set(title, []);
    byTitle.get(title)!.push(item.idx);
  }
  const mapping = new Map<number, number>();
  for (const item of book.chapters) {
    const idx = byTitle.get(item.title.trim())?.shift();
    if (idx) mapping.set(item.idx, idx);
  }
  await storeBundle({ ...book, total: toc.length, chapters: toc, size: blob.size }, blob, {
    remap(old) {
      const ch = mapping.get(old.ch);
      const fractions: Record<string, number> = {};
      for (const [idx, ratio] of Object.entries(old.chapters || {})) {
        const mapped = mapping.get(Number(idx));
        if (mapped) fractions[mapped] = ratio;
      }
      return {
        ...old,
        ch: ch ?? 1,
        total: toc.length,
        chapter: toc[(ch ?? 1) - 1].title,
        scroll: ch ? old.scroll : 0,
        chapters: fractions,
        dirty: true,
        ts: Math.max(Date.now(), old.ts + 1),
      };
    },
  });
  announceLibraryChange();
  return { chapters: toc.length };
}

function fileTitle(name: string): string {
  return name.replace(/\.[^.]+$/, '');
}

function chapterName(idx: number): string {
  return `chapters/${String(idx).padStart(5, '0')}.json`;
}

// ---------------- 电脑端整包快照:一包多本,拆成各自的 bundle ----------------

function decodedName(value: string): string {
  try { return decodeURIComponent(value); }
  catch { return value; }
}

function snapshotChapters(name: string, raw: string): { title?: string; text?: string; html?: string }[] {
  let text = raw;
  if (/\.js$/i.test(name)) {
    // 只跳过生成器写出的赋值前缀，文件名及正文（特别是 HTML）本身都可能含有等号。
    const prefix = /window\.__SNAP_DATA__\s*\[\s*"(?:[^"\\]|\\.)*"\s*\]\s*=\s*/.exec(raw);
    if (!prefix) return [];
    text = raw.slice(prefix.index + prefix[0].length).replace(/;\s*$/, '');
  }
  const payload = JSON.parse(text);
  return Array.isArray(payload?.chapters) ? payload.chapters : [];
}

async function importSnapshotZip(zip: JSZip, manifest: BundleManifest): Promise<LocalBook[]> {
  const out: LocalBook[] = [];
  for (const item of manifest.books || []) {
    if (!item?.file || !item?.data) continue;
    // 包内文件名有两套写法:ZIP 条目用原始文件名,manifest 里是 URL 编码的。
    // 两种都试一遍(并且 .json / .js 都试),否则会「一条都没匹配上」。
    let entry: JSZip.JSZipObject | null = null;
    const seen = new Set<string>();
    for (const base of [item.data, decodedName(item.data)]) {
      for (const name of [base, base.replace(/\.json$/i, '.js'), base.replace(/\.js$/i, '.json')]) {
        if (!name || seen.has(name)) continue;
        seen.add(name);
        const hit = zip.file(name);
        if (hit) { entry = hit; break; }
      }
      if (entry) break;
    }
    if (!entry) continue;
    let chapters: { title?: string; text?: string; html?: string }[] = [];
    try {
      chapters = snapshotChapters(entry.name, await entry.async('string'));
    } catch {
      continue;
    }
    if (!chapters.length) continue;

    // 格式必须按真实内容判断:EPUB 的章节只有 html 没有 text,
    // 若一律标成 txt,阅读器会渲染 text → 整页空白(真实事故)。
    const isEpub = /\.epub$/i.test(item.file) || chapters.some((c) => !!c.html);
    const fmt: 'txt' | 'epub' = isEpub ? 'epub' : 'txt';
    const id = `novel:${item.file}`;
    // 封面:整包里自带 covers/xxx,先读出来,后面写内层 manifest 时要引用它
    let coverBytes: Uint8Array | null = null;
    let coverArc = '';
    if (item.cover) {
      const coverFile = zip.file(item.cover) || zip.file(decodedName(item.cover));
      if (coverFile) {
        coverBytes = await coverFile.async('uint8array');
        coverArc = 'cover.jpg';
      }
    }
    // 重新打包成 App 认的布局:manifest.json + chapters/00001.json
    const bundle = new JSZip();
    bundle.file('manifest.json', JSON.stringify({
      bundle_version: 1,
      kind: fmt,
      id,
      title: item.title || item.file.replace(/\.[^.]+$/, ''),
      file: item.file,
      chapters: chapters.map((c, i) => ({ idx: i + 1, title: c.title || `第${i + 1}章` })),
      total: chapters.length,
      assets: {},
      cover: coverArc,
      src_size: item.size || 0,
      src_mtime: 0,
      generated: Math.floor(Date.now() / 1000),
    }));
    if (coverBytes) bundle.file('cover.jpg', coverBytes);
    chapters.forEach((c, i) => {
      bundle.file(`chapters/${String(i + 1).padStart(5, '0')}.json`, JSON.stringify(c));
    });
    const blob = await bundle.generateAsync({ type: 'blob' });

    const book: LocalBook = {
      id,
      kind: 'novel',
      format: fmt,
      title: item.title || item.file.replace(/\.[^.]+$/, ''),
      file: item.file,
      total: chapters.length,
      chapters: chapters.map((c, i) => ({ idx: i + 1, title: c.title || `第${i + 1}章` })),
      assets: {},
      coverArc,
      size: blob.size,
      srcMtime: 0,
      srcSize: item.size || 0,
      importedAt: Date.now(),
      serverId: '',
      serverName: '本地导入',
      origin: 'import',
    };
    await storeBundle(book, blob);
    out.push(book);
  }
  // ---- 漫画:整包里是 comics/<标题>/pages/NNNN.jpg,拆成 comic bundle ----
  for (const comic of manifest.comics || []) {
    if (!comic?.title || !comic?.dir) continue;
    const prefix = `${comic.dir.replace(/\/+$/, '')}/pages/`;
    const pages = Object.keys(zip.files)
      .filter((n) => n.startsWith(prefix) && !zip.files[n].dir)
      .sort((a, b) => a.localeCompare(b, undefined, { numeric: true }));
    if (!pages.length || (comic.pages && pages.length !== comic.pages)) continue;

    const id = `comic:${comic.title}`;
    const bundle = new JSZip();
    bundle.file('manifest.json', JSON.stringify({
      bundle_version: 1,
      kind: 'comic',
      id,
      title: comic.title,
      file: `${comic.title}/`,
      chapters: (comic.chapters || []).map((ch, i) => ({
        idx: i + 1,
        title: ch.label,
        path: `pages/${String(ch.from).padStart(4, '0')}.jpg`,
      })),
      total: pages.length,
      num_pages: pages.length,
      assets: {},
      cover: 'pages/0001.jpg',
      src_size: 0,
      src_mtime: 0,
      generated: Math.floor(Date.now() / 1000),
    }));
    for (let i = 0; i < pages.length; i += 1) {
      const pageFile = zip.file(pages[i]);
      if (!pageFile) continue;
      bundle.file(`pages/${String(i + 1).padStart(4, '0')}.jpg`, await pageFile.async('uint8array'));
    }
    const blob = await bundle.generateAsync({ type: 'blob' });

    const book: LocalBook = {
      id,
      kind: 'comic',
      format: 'comic',
      title: comic.title,
      file: `${comic.title}/`,
      total: pages.length,
      chapters: (comic.chapters || []).map((ch, i) => ({
        idx: i + 1,
        title: ch.label,
        path: `pages/${String(ch.from).padStart(4, '0')}.jpg`,
      })),
      assets: {},
      coverArc: 'pages/0001.jpg',
      size: blob.size,
      srcMtime: 0,
      srcSize: 0,
      importedAt: Date.now(),
      serverId: '',
      serverName: '本地导入',
      origin: 'import',
    };
    await storeBundle(book, blob);
    out.push(book);
  }

  // 兜底:manifest 缺 books 或名字全对不上时,直接扫 data/ 目录按文件名恢复。
  // 宁可多一次遍历,也不要让用户看到「没有可导入的书」。
  if (!out.length) {
    const names = Object.keys(zip.files).filter(
      (n) => /^data\/[^/]+\.(json|js)$/i.test(n) && !zip.files[n].dir,
    );
    const grouped = new Map<string, string>();
    for (const n of names) {
      const key = n.replace(/\.(json|js)$/i, '');
      if (!grouped.has(key) || /\.json$/i.test(n)) grouped.set(key, n);
    }
    for (const [key, entryName] of grouped) {
      const entry = zip.file(entryName);
      if (!entry) continue;
      let chapters: { title?: string; text?: string; html?: string }[] = [];
      try {
        chapters = snapshotChapters(entry.name, await entry.async('string'));
      } catch {
        continue;
      }
      if (!chapters.length) continue;
      const fileName = decodedName(key.split('/').pop() || key);
      const format = /\.epub$/i.test(fileName) || chapters.some(c => c.html) ? 'epub' : 'txt';
      const id = `novel:${fileName}`;
      const bundle = new JSZip();
      bundle.file('manifest.json', JSON.stringify({
        bundle_version: 1, kind: format, id, title: fileName.replace(/\.[^.]+$/, ''),
        file: fileName,
        chapters: chapters.map((c, i) => ({ idx: i + 1, title: c.title || `第${i + 1}章` })),
        total: chapters.length, assets: {}, cover: '', src_size: 0, src_mtime: 0,
        generated: Math.floor(Date.now() / 1000),
      }));
      chapters.forEach((c, i) => {
        bundle.file(`chapters/${String(i + 1).padStart(5, '0')}.json`, JSON.stringify(c));
      });
      const blob = await bundle.generateAsync({ type: 'blob' });
      const book: LocalBook = {
        id, kind: 'novel', format, title: fileName.replace(/\.[^.]+$/, ''),
        file: fileName, total: chapters.length,
        chapters: chapters.map((c, i) => ({ idx: i + 1, title: c.title || `第${i + 1}章` })),
        assets: {}, coverArc: '', size: blob.size, srcMtime: 0, srcSize: 0,
        importedAt: Date.now(), serverId: '', serverName: '本地导入', origin: 'import',
      };
      await storeBundle(book, blob);
      out.push(book);
    }
  }
  return out;
}
