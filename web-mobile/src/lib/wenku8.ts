/**
 * 手机端直接抓取轻小说文库（wenku8 镜像），不依赖电脑。
 *
 * 源站 www.wenku8.net 被 Cloudflare 挑战，镜像 www.wenku8.cc 正常；
 * 页面是 GBK，用 arraybuffer + TextDecoder('gbk') 解码。
 * 每抓完一章写 localStorage 断点，中断后再点「继续」只补缺的章节。
 */
import { CapacitorHttp } from '@capacitor/core';
import { IS_NATIVE } from './native';

const UA =
  'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Mobile Safari/537.36';

/** 主站优先，失败自动切镜像；成功的站点记住。 */
const SITES = ['https://www.wenku8.cc', 'https://www.wenku8.net'];
let siteIndex = 0;

const WORKERS = 4;
const PARTIAL_PREFIX = 'nc.wenku8.partial.';

export interface Wenku8Chapter {
  title: string;
  volume: string;
  url: string;
}

export interface Wenku8Section {
  title: string;
  volume: string;
  paragraphs: string[];
}

export interface Wenku8Book {
  title: string;
  author: string;
  cover?: Uint8Array;
  coverType?: string;
  sections: Wenku8Section[];
}

export interface Wenku8Progress {
  stage: 'toc' | 'chapter' | 'build' | 'done';
  done: number;
  total: number;
  title?: string;
}

function base64ToBytes(base64: string): Uint8Array {
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i += 1) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

function decodeGbk(bytes: Uint8Array): string {
  try {
    return new TextDecoder('gbk').decode(bytes);
  } catch {
    return new TextDecoder('utf-8').decode(bytes);
  }
}

async function fetchBytes(url: string): Promise<Uint8Array> {
  const site = SITES[siteIndex];
  const origin = SITES.find((item) => url.startsWith(item)) || site;
  if (IS_NATIVE) {
    const res = await CapacitorHttp.get({
      url,
      headers: {
        'User-Agent': UA,
        Referer: `${origin}/`,
        Accept: 'text/html,application/xhtml+xml,image/*,*/*;q=0.8',
      },
      responseType: 'arraybuffer',
      connectTimeout: 15000,
      readTimeout: 40000,
    });
    if (res.status >= 400) throw new Error(`HTTP ${res.status}`);
    const data: unknown = res.data;
    return typeof data === 'string' ? base64ToBytes(data) : new Uint8Array(data as ArrayBuffer);
  }
  const res = await fetch(url, { headers: { Referer: `${origin}/` } });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  return new Uint8Array(await res.arrayBuffer());
}

/** 抓文本；当前站点失败时切下一个镜像再试。 */
async function fetchText(path: string): Promise<string> {
  let last: unknown;
  for (let step = 0; step < SITES.length; step += 1) {
    const index = (siteIndex + step) % SITES.length;
    const url = path.startsWith('http') ? rebase(path, SITES[index]) : SITES[index] + path;
    try {
      const text = decodeGbk(await fetchBytes(url));
      siteIndex = index;
      return text;
    } catch (cause) {
      last = cause;
    }
  }
  throw last instanceof Error ? last : new Error('文库请求失败');
}

function rebase(url: string, site: string): string {
  return url.replace(/^https?:\/\/(?:www\.)?wenku8\.(?:net|cc)/i, site);
}

/** 从 epub / 书页链接里取书号。 */
export function wenku8BookId(url: string): string | null {
  const match = /(?:epub\/|book\/)(\d+)(?:\.epub|\.htm)?/i.exec(url || '');
  return match ? match[1] : null;
}

async function fetchBookMeta(bookId: string): Promise<{ title: string; author: string; cover?: string }> {
  const html = await fetchText(`/book/${bookId}.htm`);
  const doc = new DOMParser().parseFromString(html, 'text/html');
  const title =
    doc.querySelector('#title')?.textContent?.trim() ||
    doc.title.replace(/-.*$/, '').trim();
  const author =
    doc.querySelector('#info > p > a')?.textContent?.trim() ||
    doc.querySelector('meta[name="author"]')?.getAttribute('content')?.trim() ||
    '';
  const cover = doc.querySelector('#pic > img, .bookimg img, img[src*="/cover/"]')?.getAttribute('src') || '';
  return {
    title,
    author,
    cover: cover ? new URL(cover, SITES[siteIndex]).toString() : undefined,
  };
}

async function fetchToc(bookId: string): Promise<Wenku8Chapter[]> {
  const html = await fetchText(`/novel/1/${bookId}/index.htm`);
  const doc = new DOMParser().parseFromString(html, 'text/html');
  const chapters: Wenku8Chapter[] = [];
  let volume = '';
  for (const cell of Array.from(doc.querySelectorAll('td.vcss, td.ccss'))) {
    if (cell.classList.contains('vcss')) {
      volume = cell.textContent?.trim() || '';
      continue;
    }
    const anchor = cell.querySelector('a[href]');
    const href = anchor?.getAttribute('href') || '';
    const title = anchor?.textContent?.replace(/\s+/g, ' ').trim() || '';
    if (!href || !title || title.includes('举报')) continue;
    if (chapters.some((item) => item.url.endsWith(href))) continue;
    chapters.push({
      title,
      volume,
      url: new URL(href, `${SITES[siteIndex]}/novel/1/${bookId}/`).toString(),
    });
  }
  return chapters;
}

/** 正文：div#content 按 <br> 切段，去掉广告行。 */
async function fetchSection(chapter: Wenku8Chapter): Promise<Wenku8Section> {
  const html = await fetchText(chapter.url);
  const doc = new DOMParser().parseFromString(html, 'text/html');
  const content = doc.getElementById('content');
  if (!content) return { title: chapter.title, volume: chapter.volume, paragraphs: [] };
  content.querySelector('#contentdp')?.remove();
  const paragraphs: string[] = [];
  let buffer = '';
  const flush = () => {
    const text = buffer.replace(/\s+/g, ' ').trim();
    buffer = '';
    if (!text) return;
    if (/本文来自|轻小说文库|www\.wenku8|手机用户请|最新最快/.test(text)) return;
    paragraphs.push(text);
  };
  const walk = (node: Node) => {
    if (node.nodeType === Node.TEXT_NODE) {
      buffer += node.textContent || '';
      return;
    }
    if (node.nodeType !== Node.ELEMENT_NODE) return;
    const element = node as Element;
    if (element.tagName === 'BR') {
      flush();
      return;
    }
    if (element.tagName === 'P' || element.tagName === 'DIV') {
      flush();
      element.childNodes.forEach(walk);
      flush();
      return;
    }
    element.childNodes.forEach(walk);
  };
  content.childNodes.forEach(walk);
  flush();
  return { title: chapter.title, volume: chapter.volume, paragraphs };
}

interface PartialState {
  chapters: Record<string, Wenku8Section>;
}

function readPartial(bookId: string): PartialState {
  try {
    const raw = localStorage.getItem(PARTIAL_PREFIX + bookId);
    if (!raw) return { chapters: {} };
    const data = JSON.parse(raw) as PartialState;
    return data && data.chapters ? data : { chapters: {} };
  } catch {
    return { chapters: {} };
  }
}

function writePartial(bookId: string, state: PartialState): void {
  try {
    localStorage.setItem(PARTIAL_PREFIX + bookId, JSON.stringify(state));
  } catch {
    // 配额不足时放弃断点，不影响本次下载
  }
}

export function clearWenku8Partial(bookId: string): void {
  try {
    localStorage.removeItem(PARTIAL_PREFIX + bookId);
  } catch {
    // ignore
  }
}

export function wenku8PartialCount(bookId: string): number {
  return Object.keys(readPartial(bookId).chapters).length;
}

/**
 * 抓取整本：先目录，再 4 并发抓正文，每 5 章落一次断点。
 * 失败章节自动重试 2 次，仍失败则跳过并在结果里标记空正文。
 */
export async function wenku8Download(
  bookId: string,
  options: {
    title?: string;
    onProgress?: (progress: Wenku8Progress) => void;
    signal?: AbortSignal;
  } = {},
): Promise<Wenku8Book> {
  const { onProgress, signal } = options;
  const meta = await fetchBookMeta(bookId);
  const toc = await fetchToc(bookId);
  if (toc.length === 0) throw new Error('目录为空，可能被站点拦截了');
  onProgress?.({ stage: 'toc', done: 0, total: toc.length });

  const partial = readPartial(bookId);
  const sections: Wenku8Section[] = new Array(toc.length);
  let done = 0;
  for (let i = 0; i < toc.length; i += 1) {
    const cached = partial.chapters[toc[i].url];
    if (cached) {
      sections[i] = cached;
      done += 1;
    }
  }
  if (done > 0) onProgress?.({ stage: 'chapter', done, total: toc.length });

  let cursor = 0;
  let savedSince = 0;
  const worker = async () => {
    for (;;) {
      if (signal?.aborted) throw new DOMException('已取消', 'AbortError');
      const index = cursor;
      cursor += 1;
      if (index >= toc.length) return;
      if (sections[index]) continue;
      let lastError: unknown;
      for (let attempt = 0; attempt < 3; attempt += 1) {
        try {
          sections[index] = await fetchSection(toc[index]);
          lastError = undefined;
          break;
        } catch (cause) {
          lastError = cause;
          await new Promise((resolve) => setTimeout(resolve, 800 * (attempt + 1)));
        }
      }
      if (lastError) {
        sections[index] = { title: toc[index].title, volume: toc[index].volume, paragraphs: [] };
      }
      partial.chapters[toc[index].url] = sections[index];
      done += 1;
      savedSince += 1;
      onProgress?.({ stage: 'chapter', done, total: toc.length, title: toc[index].title });
      if (savedSince >= 5) {
        savedSince = 0;
        writePartial(bookId, partial);
      }
      await new Promise((resolve) => setTimeout(resolve, 120));
    }
  };
  await Promise.all(Array.from({ length: Math.min(WORKERS, toc.length) }, worker));
  writePartial(bookId, partial);

  let cover: Uint8Array | undefined;
  let coverType: string | undefined;
  if (meta.cover) {
    try {
      cover = await fetchBytes(meta.cover);
      coverType = /\.png(\?|$)/i.test(meta.cover) ? 'image/png' : 'image/jpeg';
    } catch {
      cover = undefined;
    }
  }

  onProgress?.({ stage: 'build', done: toc.length, total: toc.length });
  return {
    title: options.title?.trim() || meta.title || `wenku8-${bookId}`,
    author: meta.author,
    cover,
    coverType,
    sections,
  };
}
