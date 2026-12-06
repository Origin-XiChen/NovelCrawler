/**
 * 手机端书签:本地优先(离线也能用),在线书同时镜像到电脑端 /api/notes。
 *
 * 电脑端书签按"文件路径/URL"存,手机在线阅读的 file 参数与电脑端一致,
 * 因此同一本书在两端的在线书签会自动合并;离线包则用 mobile-local::<bookId> 单独存。
 */
import { apiGet, apiPost } from './api';

export interface Bookmark {
  ch: number;
  scroll: number;
  name: string;
  chapter: string;
  ts: number;
}

const STORE_KEY = 'novelist_mobile_bookmarks_v1';

type Store = Record<string, Bookmark[]>;

function normalize(item: unknown): Bookmark | null {
  if (!item || typeof item !== 'object') return null;
  const raw = item as Record<string, unknown>;
  const ch = Number(raw.ch);
  if (!Number.isFinite(ch) || ch <= 0) return null;
  const scroll = Number(raw.scroll);
  return {
    ch: Math.round(ch),
    scroll: Number.isFinite(scroll) ? Math.min(1, Math.max(0, scroll)) : 0,
    name: String(raw.name || '').slice(0, 80),
    chapter: String(raw.chapter || '').slice(0, 200),
    ts: Number(raw.ts) || 0,
  };
}

function sortMarks(list: Bookmark[]): Bookmark[] {
  return [...list].sort((a, b) => a.ch - b.ch);
}

function readStore(): Store {
  try {
    const parsed = JSON.parse(localStorage.getItem(STORE_KEY) || '{}');
    if (!parsed || typeof parsed !== 'object') return {};
    const store: Store = {};
    for (const [key, value] of Object.entries(parsed as Record<string, unknown>)) {
      if (!Array.isArray(value)) continue;
      const marks = value.map(normalize).filter((item): item is Bookmark => Boolean(item));
      if (marks.length) store[key] = sortMarks(marks);
    }
    return store;
  } catch {
    return {};
  }
}

function writeStore(store: Store) {
  try {
    localStorage.setItem(STORE_KEY, JSON.stringify(store));
  } catch {
    /* 存储满/隐私模式:书签退化为本次会话可用 */
  }
}

export function bookmarksKey(mode: 'online' | 'local', file: string, bookId: string): string {
  return mode === 'online' ? file : `mobile-local::${bookId}`;
}

export function listLocal(bookKey: string): Bookmark[] {
  return sortMarks(readStore()[bookKey] || []);
}

/** 本地新增或移除当前章节书签,返回最新列表。 */
export function toggleLocal(bookKey: string, mark: Bookmark): Bookmark[] {
  const store = readStore();
  const current = store[bookKey] || [];
  const exists = current.some((item) => item.ch === mark.ch);
  const next = exists
    ? current.filter((item) => item.ch !== mark.ch)
    : sortMarks([...current, mark]);
  store[bookKey] = next;
  writeStore(store);
  return next;
}

export function removeLocal(bookKey: string, ch: number): Bookmark[] {
  const store = readStore();
  const next = (store[bookKey] || []).filter((item) => item.ch !== ch);
  store[bookKey] = next;
  writeStore(store);
  return next;
}

export function renameLocal(bookKey: string, ch: number, name: string): Bookmark[] {
  const store = readStore();
  const next = (store[bookKey] || []).map((item) =>
    item.ch === ch ? { ...item, name: name.slice(0, 80) } : item,
  );
  store[bookKey] = next;
  writeStore(store);
  return sortMarks(next);
}

/** 用本地列表覆盖某个 key(服务端返回后做合并用)。 */
export function replaceLocal(bookKey: string, marks: Bookmark[]): Bookmark[] {
  const store = readStore();
  store[bookKey] = sortMarks(marks);
  writeStore(store);
  return store[bookKey];
}

/** 合并本地与服务端书签:同一章以服务端为准。 */
export function mergeBookmarks(local: Bookmark[], server: Bookmark[]): Bookmark[] {
  const byCh = new Map<number, Bookmark>();
  local.forEach((item) => byCh.set(item.ch, item));
  server.forEach((item) => byCh.set(item.ch, item));
  return sortMarks([...byCh.values()]);
}

function mapServer(data: unknown): Bookmark[] | null {
  if (!data || typeof data !== 'object') return null;
  const raw = (data as { marks?: unknown }).marks;
  if (!Array.isArray(raw)) return null;
  return sortMarks(raw.map(normalize).filter((item): item is Bookmark => Boolean(item)));
}

/** 读取电脑端书签;未连接/失败返回 null。 */
export async function fetchServer(bookKey: string): Promise<Bookmark[] | null> {
  try {
    const data = await apiGet<unknown>('/api/notes', { key: bookKey });
    return mapServer(data);
  } catch {
    return null;
  }
}

/** 在电脑端新增书签,返回电脑端最新列表。 */
export async function addServer(
  bookKey: string,
  mark: Bookmark,
  bookTitle: string,
): Promise<Bookmark[] | null> {
  try {
    const data = await apiPost<unknown>('/api/notes', {
      key: bookKey,
      action: 'bookmark_toggle',
      ch: mark.ch,
      scroll: mark.scroll,
      name: mark.name,
      chapter: mark.chapter,
      book: bookTitle,
      mode: 'online',
    });
    return mapServer(data);
  } catch {
    return null;
  }
}

export async function removeServer(bookKey: string, ch: number): Promise<Bookmark[] | null> {
  try {
    const data = await apiPost<unknown>('/api/notes', {
      key: bookKey,
      action: 'bookmark_del',
      ch,
    });
    return mapServer(data);
  } catch {
    return null;
  }
}

export async function renameServer(
  bookKey: string,
  ch: number,
  name: string,
): Promise<Bookmark[] | null> {
  try {
    const data = await apiPost<unknown>('/api/notes', {
      key: bookKey,
      action: 'bookmark_rename',
      ch,
      name,
    });
    return mapServer(data);
  } catch {
    return null;
  }
}
