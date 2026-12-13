/**
 * 轻小说 OPDS 源（wol.moe）的目录抓取与 Atom 解析。
 * WebView 直接 fetch 外部域名会被 CORS 拦截，原生环境统一走 CapacitorHttp。
 */
import { CapacitorHttp } from '@capacitor/core';
import { apiGet, apiPost, mediaUrl } from './api';
import { IS_NATIVE } from './native';

export const OPDS_UA =
  'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Mobile Safari/537.36';

const DEFAULT_BASE = 'https://opds.wol.moe/zh_CN';
/** 手机本地默认队列：主入口 + 根入口备用 */
const DEFAULT_BASES = ['https://opds.wol.moe/zh_CN', 'https://opds.wol.moe'];
const BASE_KEY = 'nc.opds.base';
const LOCAL_BASES_KEY = 'nc.opds.local.bases';

/**
 * 手机本地缓存的站点队列：电脑在线时同步它的「主源 + 子源」，
 * 电脑离线时按这份顺序直连，手机也能自己刷目录。
 */
function localBases(): string[] {
  try {
    const raw = localStorage.getItem(LOCAL_BASES_KEY);
    if (raw) {
      const list = JSON.parse(raw) as string[];
      if (Array.isArray(list) && list.length > 0) return list;
    }
  } catch {
    /* 隐私模式 */
  }
  return DEFAULT_BASES;
}

function saveLocalBases(bases: string[]): void {
  try {
    const clean = bases.filter((item) => /^https?:\/\//i.test(item));
    if (clean.length > 0) localStorage.setItem(LOCAL_BASES_KEY, JSON.stringify(clean));
  } catch {
    /* 隐私模式 */
  }
}

/**
 * 封面统一走电脑代理：手机常常连不上 opds.wol.moe（海外镜像），
 * 电脑能连，由 `/api/opds_cover` 取回再转给手机。
 */
export function opdsCoverUrl(url: string): string {
  const raw = (url || '').trim();
  if (!raw) return '';
  return mediaUrl(`/api/opds_cover?url=${encodeURIComponent(raw)}`);
}

export interface OpdsFeed {
  key: string;
  label: string;
  url: string;
}

/** 开发者选项可覆盖目录源；未设置时用默认 wol.moe。 */
export function getOpdsBase(): string {
  try {
    const custom = localStorage.getItem(BASE_KEY)?.trim();
    if (custom) return custom.replace(/\/+$/, '');
  } catch {
    /* 隐私模式 */
  }
  return DEFAULT_BASE;
}

export function setOpdsBase(url: string): void {
  try {
    const normalized = url.trim().replace(/\/+$/, '');
    if (!normalized || normalized === DEFAULT_BASE) localStorage.removeItem(BASE_KEY);
    else localStorage.setItem(BASE_KEY, normalized);
  } catch {
    /* 隐私模式 */
  }
}

export function isOpdsBaseCustom(): boolean {
  try {
    return Boolean(localStorage.getItem(BASE_KEY)?.trim());
  } catch {
    return false;
  }
}

export function opdsBaseHost(): string {
  const base = getOpdsBase();
  try {
    return new URL(base).host;
  } catch {
    return base;
  }
}

/**
 * 目录路径相对 OPDS 根：实际地址由电脑的站点队列（主源 + 子源）拼出，
 * 手机不再保存 base，也就不会因为源站换域名而失效。
 */
export function opdsFeeds(): OpdsFeed[] {
  return [
    { key: 'latest', label: '最新', url: '/lastUpdate.xml' },
    { key: 'month', label: '月榜', url: '/monthVisit.xml' },
    { key: 'all', label: '总榜', url: '/allVisit.xml' },
    { key: 'done', label: '完结', url: '/fullFlag.xml' },
  ];
}

export function opdsSearchUrl(query: string): string {
  return `/search.opds?q=${encodeURIComponent(query)}`;
}

/** OPDS 站点队列：主源 + 子源，配置存在电脑上，手机与电脑共用。 */
export interface OpdsSources {
  active: string;
  bases: string[];
  default?: string;
}

export async function fetchOpdsSources(): Promise<OpdsSources> {
  const data = await apiGet<OpdsSources>('/api/opds_sources');
  saveLocalBases(data.bases);
  return data;
}

export async function saveOpdsSources(bases: string[], active?: string): Promise<OpdsSources> {
  const data = await apiPost<OpdsSources>('/api/opds_sources', {
    bases,
    active: active || '',
  });
  saveLocalBases(data.bases);
  return data;
}

export function testOpdsSource(
  base: string,
): Promise<{ ok: boolean; items?: number; ms?: number; error?: string }> {
  return apiPost('/api/opds_sources_test', { base });
}

export interface OpdsEntry {
  id: string;
  title: string;
  author: string;
  summary: string;
  cover: string;
  epub: string;
  href: string;
  updated: string;
}

export interface OpdsCatalog {
  entries: OpdsEntry[];
  next: string;
}

function resolveHref(base: string, href: string): string {
  if (!href) return '';
  try {
    return new URL(href, base).toString();
  } catch {
    return href;
  }
}

function nodeText(parent: Element, tag: string): string {
  const el = parent.getElementsByTagName(tag)[0] || null;
  return (el?.textContent || '').replace(/\s+/g, ' ').trim();
}

function directLinks(parent: Element): Element[] {
  return Array.from(parent.children).filter((child) => child.tagName === 'link');
}

function findLink(parent: Element, match: (link: Element) => boolean): string {
  for (const link of directLinks(parent)) {
    if (match(link)) return link.getAttribute('href') || '';
  }
  return '';
}

export function parseCatalog(xml: string, baseUrl: string): OpdsCatalog {
  const doc = new DOMParser().parseFromString(xml, 'application/xml');
  if (doc.getElementsByTagName('parsererror').length) {
    throw new Error('目录内容解析失败');
  }
  const entries: OpdsEntry[] = [];
  for (const el of Array.from(doc.getElementsByTagName('entry'))) {
    const epub = findLink(el, (link) => {
      const type = link.getAttribute('type') || '';
      const href = link.getAttribute('href') || '';
      return type === 'application/epub+zip' || /\.epub(\?|$)/i.test(href);
    });
    // 只收录有 EPUB 可下载的条目，纯导航/不可下载条目直接跳过
    if (!epub) continue;
    const cover = findLink(el, (link) => {
      const rel = link.getAttribute('rel') || '';
      return (
        rel === 'http://opds-spec.org/image' ||
        rel === 'http://opds-spec.org/image/thumbnail' ||
        rel === 'http://opds-spec.org/cover'
      );
    });
    const authorEl = el.getElementsByTagName('author')[0];
    const authorName = authorEl?.getElementsByTagName('name')[0];
    entries.push({
      id: nodeText(el, 'id') || epub,
      title: nodeText(el, 'title') || '未命名',
      author: (authorName?.textContent || '').replace(/\s+/g, ' ').trim(),
      summary: nodeText(el, 'summary'),
      cover: resolveHref(baseUrl, cover),
      epub: resolveHref(baseUrl, epub),
      href: resolveHref(baseUrl, epub),
      updated: nodeText(el, 'updated'),
    });
  }
  const next = resolveHref(
    baseUrl,
    findLink(doc.documentElement, (link) => link.getAttribute('rel') === 'next'),
  );
  return { entries, next };
}

interface RawOpdsItem {
  id?: string;
  href?: string;
  title?: string;
  author?: string;
  summary?: string;
  cover?: string;
  epub?: string;
  updated?: string;
  is_nav?: boolean;
}

function mapCatalogItems(items: RawOpdsItem[]): OpdsEntry[] {
  const entries: OpdsEntry[] = [];
  for (const item of items) {
    if (!item.epub) continue;
    entries.push({
      id: item.id || item.epub,
      title: item.title || '未命名',
      author: item.author || '',
      summary: item.summary || '',
      cover: item.cover || '',
      epub: item.epub,
      href: item.href || item.epub,
      updated: item.updated || '',
    });
  }
  return entries;
}

async function httpGetText(url: string): Promise<string> {
  if (IS_NATIVE) {
    const res = await CapacitorHttp.get({
      url,
      headers: {
        'User-Agent': OPDS_UA,
        Accept: 'application/atom+xml,application/xml;q=0.9,*/*;q=0.8',
      },
      responseType: 'text',
      connectTimeout: 15000,
      readTimeout: 30000,
    });
    if (res.status >= 400) throw new Error(`目录请求失败（HTTP ${res.status}）`);
    return typeof res.data === 'string' ? res.data : '';
  }
  const res = await fetch(url, { headers: { Accept: 'application/atom+xml' } });
  if (!res.ok) throw new Error(`目录请求失败（HTTP ${res.status}）`);
  return res.text();
}

/** 电脑离线时的兜底：按手机本地队列逐个直连。 */
async function fetchCatalogDirect(path: string, serverError: unknown): Promise<OpdsCatalog> {
  let last: unknown = serverError;
  for (const base of localBases()) {
    const url = path.startsWith('http') ? path : `${base}${path}`;
    try {
      const xml = await httpGetText(url);
      return parseCatalog(xml, url);
    } catch (cause) {
      last = cause;
    }
  }
  throw last instanceof Error ? last : new Error('目录加载失败');
}

/**
 * 目录优先由电脑抓（电脑有站点队列、能过部分网络限制）；
 * 电脑不在线时退回手机本地队列直连，保证手机能独立刷目录。
 */
export async function fetchCatalog(url: string): Promise<OpdsCatalog> {
  try {
    const data = await apiGet<{ ok?: boolean; error?: string; items?: RawOpdsItem[] }>(
      '/api/opds',
      { url },
    );
    if (data.error) throw new Error(data.error);
    return { entries: mapCatalogItems(data.items || []), next: '' };
  } catch (serverError) {
    return fetchCatalogDirect(url, serverError);
  }
}

function base64ToBytes(base64: string): Uint8Array {
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i += 1) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

/** 拉取 EPUB 字节(在线阅读用):原生端 arraybuffer 会以 base64 字符串返回。 */
export async function fetchEpubFile(url: string, fileName: string): Promise<File> {
  if (!IS_NATIVE) throw new Error('在线阅读需在 App 内使用');
  const res = await CapacitorHttp.get({
    url,
    headers: {
      'User-Agent': OPDS_UA,
      Accept: 'application/epub+zip, application/octet-stream, */*',
    },
    responseType: 'arraybuffer',
    connectTimeout: 15000,
    readTimeout: 60000,
  });
  if (res.status >= 400) throw new Error(`EPUB 请求失败（HTTP ${res.status}）`);
  const data: unknown = res.data;
  const bytes =
    typeof data === 'string' ? base64ToBytes(data) : new Uint8Array(data as ArrayBuffer);
  if (bytes.length < 2 || bytes[0] !== 0x50 || bytes[1] !== 0x4b) {
    throw new Error('返回内容不是有效的 EPUB');
  }
  const buffer = bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer;
  return new File([buffer], fileName, { type: 'application/epub+zip' });
}

/** 把下载/打开失败翻译成一句人话：源站 5xx、地址失效、断网分别给不同提示。 */
export function describeOpdsError(cause: unknown): string {
  const raw = cause instanceof Error ? cause.message : String(cause ?? '');
  if (/\(5\d\d\)|HTTP 5\d\d|Internal Server Error/i.test(raw)) {
    return '轻小说源暂时不可用（站点 5xx），稍后重试或换个榜单';
  }
  if (/\(404\)|HTTP 404/.test(raw)) return '这本书的下载地址已失效，换一本试试';
  if (/Failed to fetch|NetworkError|Load failed|net::ERR/i.test(raw)) {
    return '网络不通，检查手机网络后重试';
  }
  const text = raw
    .replace(/<[^>]+>/g, ' ')
    .replace(/&[a-z]+;/gi, ' ')
    .replace(/\s+/g, ' ')
    .trim();
  return text ? text.slice(0, 120) : '操作失败，请重试';
}
