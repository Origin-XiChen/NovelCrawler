/**
 * 本地内容存储(IndexedDB)
 * ==========================
 * 手机 App 的离线书架落在浏览器 IndexedDB 上,四张表:
 *   books    一本书的元数据 + 章节目录 + 资源映射(来自离线包 manifest.json)
 *   chunks   整本离线包 ZIP 原样存一份 Blob,读章节/取图都从这里现解
 *   progress 本地阅读进度,联网时按设备回传电脑
 *   sources  本地导入的原文件，用于回传和重新分章
 */
import JSZip from 'jszip';
import { clearAssets } from './assetCache';

const DB_NAME = 'nc-offline';
const DB_VERSION = 2;
const STORE_BOOKS = 'books';
const STORE_CHUNKS = 'chunks';
const STORE_PROGRESS = 'progress';
const STORE_SOURCES = 'sources';

export interface ChapterRef {
  idx: number;
  title: string;
  volume?: string;
  path?: string;
}

export interface LocalBook {
  id: string;
  kind: 'novel' | 'comic';
  format: 'txt' | 'epub' | 'comic';
  title: string;
  file: string;
  total: number;
  chapters: ChapterRef[];
  /** EPUB 内部资源路径 → 包内 assets/xxx 归档名 */
  assets: Record<string, string>;
  coverArc: string;
  /** 离线包 ZIP 体积 */
  size: number;
  /** 电脑上源文件的 mtime/大小,用于判断"这本书有没有更新" */
  srcMtime: number;
  srcSize: number;
  importedAt: number;
  /** 下载来源,便于提示"来自哪台电脑" */
  serverId: string;
  serverName: string;
  /** 书籍简介(OPDS 等外部元数据) */
  description?: string;
  /** download=从电脑下载,import=手机本地导入(可同步回电脑),online=在线阅读缓存(不进书架) */
  origin?: 'download' | 'import' | 'online';
  /** 本地导入的书是否已经回传给电脑 */
  syncState?: 'pending' | 'done';
}

export interface LocalProgress {
  bookId: string;
  kind: 'novel' | 'comic';
  title: string;
  /** 章节标题原文,回传电脑后电脑能显示"读到第 X 章 标题" */
  chapter: string;
  ch: number;
  total: number;
  scroll: number;
  /** 每章完成比例;缺省时按"从第 1 章连续读到 ch"补出 */
  chapters?: Record<string, number>;
  ts: number;
  /** 本地改过、还没成功回传电脑 */
  dirty: boolean;
}

let dbPromise: Promise<IDBDatabase> | null = null;

function openDb(): Promise<IDBDatabase> {
  if (dbPromise) return dbPromise;
  dbPromise = new Promise((resolve, reject) => {
    if (typeof indexedDB === 'undefined') {
      reject(new Error('这台设备不支持本地存储'));
      return;
    }
    const request = indexedDB.open(DB_NAME, DB_VERSION);
    request.onupgradeneeded = () => {
      const db = request.result;
      if (!db.objectStoreNames.contains(STORE_BOOKS)) db.createObjectStore(STORE_BOOKS, { keyPath: 'id' });
      if (!db.objectStoreNames.contains(STORE_CHUNKS)) db.createObjectStore(STORE_CHUNKS, { keyPath: 'id' });
      if (!db.objectStoreNames.contains(STORE_PROGRESS)) db.createObjectStore(STORE_PROGRESS, { keyPath: 'bookId' });
      if (!db.objectStoreNames.contains(STORE_SOURCES)) db.createObjectStore(STORE_SOURCES, { keyPath: 'id' });
    };
    request.onblocked = () => reject(new Error('本地书库被其他页面占用,请关闭旧的标签页'));
    request.onerror = () => reject(request.error || new Error('本地书库打开失败'));
    request.onsuccess = () => {
      const db = request.result;
      db.onversionchange = () => {
        db.close();
        dbPromise = null;
      };
      resolve(db);
    };
  });
  dbPromise.catch(() => { dbPromise = null; });
  return dbPromise;
}

function read<T>(store: string, body: (s: IDBObjectStore) => IDBRequest): Promise<T> {
  return openDb().then(
    (db) =>
      new Promise<T>((resolve, reject) => {
        const tx = db.transaction(store, 'readonly');
        const request = body(tx.objectStore(store));
        request.onsuccess = () => resolve(request.result as T);
        request.onerror = () => reject(request.error || new Error('本地存储读写失败'));
      }),
  );
}

// 请求成功不代表事务已提交。同步异常（例如 Blob 复制失败）也要回滚已排队的写入。
async function write(stores: string[], body: (tx: IDBTransaction) => void): Promise<void> {
  const db = await openDb();
  return new Promise<void>((resolve, reject) => {
    const tx = db.transaction(stores, 'readwrite');
    tx.oncomplete = () => resolve();
    tx.onabort = () => reject(tx.error || new Error('本地存储写入被中断'));
    try {
      body(tx);
    } catch (error) {
      tx.abort();
      reject(error);
    }
  });
}

/**
 * Android WebView 默认会把 IndexedDB 当可回收缓存清掉(存储紧张时)。
 * 申请持久化配额,离线书才不会"某天突然没了"。失败不影响功能,只是不再可靠。
 */
export async function ensurePersistence(): Promise<boolean> {
  try {
    if (navigator.storage?.persist) {
      if (await navigator.storage.persisted?.()) return true;
      return await navigator.storage.persist();
    }
  } catch {
    // ignore
  }
  return false;
}

export async function storageQuota(): Promise<{ used: number; quota: number } | null> {
  try {
    const est = await navigator.storage?.estimate?.();
    if (!est) return null;
    return { used: est.usage || 0, quota: est.quota || 0 };
  } catch {
    return null;
  }
}

export function getBook(id: string): Promise<LocalBook | undefined> {
  return read(STORE_BOOKS, s => s.get(id));
}

export function allBooks(): Promise<LocalBook[]> {
  return read(STORE_BOOKS, s => s.getAll());
}

/** 在同一事务里读取最新记录并合并，避免翻页与同步响应相互覆盖或复活已删的书。 */
export async function updateProgress(
  id: string,
  update: (current: LocalProgress | undefined) => LocalProgress | undefined,
): Promise<boolean> {
  let changed = false;
  await write([STORE_BOOKS, STORE_PROGRESS], tx => {
    const exists = tx.objectStore(STORE_BOOKS).getKey(id);
    const store = tx.objectStore(STORE_PROGRESS);
    const request = store.get(id);
    request.onsuccess = () => {
      if (exists.result === undefined) return;
      const next = update(request.result);
      if (!next) return;
      store.put(next);
      changed = true;
    };
  });
  return changed;
}

export function getProgress(bookId: string): Promise<LocalProgress | undefined> {
  return read(STORE_PROGRESS, s => s.get(bookId));
}

export function allProgress(): Promise<LocalProgress[]> {
  return read(STORE_PROGRESS, s => s.getAll());
}

export async function markUploaded(book: LocalBook): Promise<LocalBook | undefined> {
  let saved: LocalBook | undefined;
  await write([STORE_BOOKS], tx => {
    const store = tx.objectStore(STORE_BOOKS);
    const request = store.get(book.id);
    request.onsuccess = () => {
      const current: LocalBook | undefined = request.result;
      if (!current || current.importedAt !== book.importedAt) return;
      saved = { ...current, syncState: 'done' };
      store.put(saved);
    };
  });
  return saved;
}

const BOOK_STORES = [STORE_BOOKS, STORE_CHUNKS, STORE_PROGRESS, STORE_SOURCES];

/** 同一本书的目录、正文、原文件和重排后的进度必须一起提交。 */
export async function storeBundle(
  book: LocalBook,
  data: Blob,
  options: { source?: Blob; remap?: (old: LocalProgress) => LocalProgress } = {},
): Promise<LocalBook> {
  const { id } = book;
  let saved = book;
  let conflict = '';
  await write(BOOK_STORES, tx => {
    const books = tx.objectStore(STORE_BOOKS);
    const request = books.get(id);
    request.onsuccess = () => {
      const current: LocalBook | undefined = request.result;
      if (book.origin === 'online' && current && current.origin !== 'online') {
        saved = current;
        return;
      }
      if (options.remap && (!current || current.importedAt !== book.importedAt)) {
        conflict = '书籍已被删除或替换，无法重新分章';
        return;
      }
      if (!options.source && !options.remap && current?.syncState === 'pending') {
        conflict = `《${current.title}》的原文件尚未回传，请先回传电脑或确认备份后移除同名书`;
        return;
      }
      tx.objectStore(STORE_CHUNKS).put({ id, data });
      if (options.remap) {
        saved = { ...book, syncState: current?.syncState };
        const progress = tx.objectStore(STORE_PROGRESS);
        const previous = progress.get(id);
        const remap = options.remap;
        previous.onsuccess = () => {
          if (previous.result) progress.put(remap(previous.result));
        };
      } else if (options.source) {
        tx.objectStore(STORE_SOURCES).put({ id, data: options.source });
      } else {
        tx.objectStore(STORE_SOURCES).delete(id);
      }
      // importedAt 也用于识别晚到的上传回执，同一毫秒内重导入仍需区分两份原件。
      if (current && !options.remap && book.importedAt <= current.importedAt) {
        saved = { ...book, importedAt: current.importedAt + 1 };
      }
      books.put(saved);
    };
  });
  if (conflict) throw new Error(conflict);
  if (book.origin !== 'online' || saved.origin === 'online') releaseZip(id);
  return saved;
}

/** 删掉一本书:内容 ZIP、原始文件、进度一起走,不留孤儿数据。 */
export async function removeBookData(id: string): Promise<void> {
  await write(BOOK_STORES, tx => {
    for (const store of BOOK_STORES) tx.objectStore(store).delete(id);
  });
  releaseZip(id);
}

/** 清空本机全部离线数据(书/内容/进度/原始文件),开发者重置用。 */
export async function clearAllLocalData(): Promise<void> {
  await write(BOOK_STORES, tx => {
    for (const store of BOOK_STORES) tx.objectStore(store).clear();
  });
  zipCache.clear();
  clearAssets();
}

/** 本地导入时保留原始 EPUB/TXT,同步回电脑时上传的就是它 */
export async function loadSource(id: string): Promise<Blob | null> {
  const row = await read<{ id: string; data: Blob } | undefined>(
    STORE_SOURCES,
    (s) => s.get(id),
  );
  return row?.data || null;
}

export async function loadChunk(id: string): Promise<Blob | null> {
  const row = await read<{ id: string; data: Blob } | undefined>(STORE_CHUNKS, (s) => s.get(id));
  return row?.data || null;
}

// ---------------- ZIP 常驻缓存 ----------------
const zipCache = new Map<string, Promise<JSZip>>();

/** 一本书的 ZIP 只解一次;并发调用共享同一个解包 Promise。 */
export function zipOf(id: string): Promise<JSZip> {
  const cached = zipCache.get(id);
  if (cached) return cached;
  const next = loadChunk(id).then((blob) => {
    if (!blob) throw new Error('本地内容已丢失,请重新下载');
    return JSZip.loadAsync(blob);
  });
  zipCache.set(id, next);
  next.catch(() => {
    if (zipCache.get(id) === next) zipCache.delete(id);
  });
  return next;
}

function releaseZip(id: string): void {
  zipCache.delete(id);
  clearAssets(id);
}
