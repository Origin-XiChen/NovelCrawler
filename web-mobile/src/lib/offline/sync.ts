/**
 * 进度双向同步:手机离线阅读的进度在联网时回传电脑,换手机/重装后也能接着读。
 * 电脑端把逐章进度存在共享表里,这里只同步手机上真实存在的书,避免把整张表搬进来。
 */
import { getActiveServer, samePairing } from '../connection';
import type { ServerEntry } from '../types';
import {
  fetchSharedProgress,
  mergeChapterMap,
  pushSharedProgress,
  seedLegacyChapters,
  type SharedProgressRecord,
} from '../reading-progress';
import { allBooks, allProgress, updateProgress, type LocalProgress } from './db';
import { announceLibraryChange } from './useLibrary';

export interface SyncResult {
  pushed: number;
  pulled: number;
  failed: number;
}

function chaptersOf(record: LocalProgress | SharedProgressRecord): Record<string, number> {
  const chapters = record.chapters;
  if (chapters && Object.keys(chapters).length) return chapters;
  return seedLegacyChapters(record.ch, record.scroll, record.total);
}

function fromServer(record: SharedProgressRecord, mine?: LocalProgress): LocalProgress {
  const ahead = mine && (mine.ch > record.ch || (mine.ch === record.ch && mine.scroll > record.scroll));
  const chapters = chaptersOf(record);
  return {
    bookId: record.book,
    kind: record.kind,
    title: record.title || mine?.title || '',
    chapter: ahead ? mine.chapter : record.chapterTitle || (mine?.ch === record.ch ? mine.chapter : ''),
    ch: ahead ? mine.ch : record.ch,
    total: Math.max(mine?.total ?? 0, record.total),
    scroll: ahead ? mine.scroll : record.scroll,
    chapters: mine ? mergeChapterMap(chapters, chaptersOf(mine)) : chapters,
    ts: record.updated || mine?.ts || Date.now(),
    dirty: false,
  };
}

export const LAST_SYNC_KEY = 'nc.sync.last';

export function lastSyncAt(): number {
  try {
    return Number(localStorage.getItem(LAST_SYNC_KEY)) || 0;
  } catch {
    return 0;
  }
}

let inFlight: { server: ServerEntry; promise: Promise<SyncResult> } | undefined;

export function syncProgress(): Promise<SyncResult> {
  const server = getActiveServer();
  if (!server) return Promise.resolve({ pushed: 0, pulled: 0, failed: 0 });
  if (inFlight && samePairing(server, inFlight.server)) return inFlight.promise;
  const promise = syncWith(server).finally(() => {
    if (inFlight?.promise === promise) inFlight = undefined;
  });
  inFlight = { server, promise };
  return promise;
}

async function syncWith(server: ServerEntry): Promise<SyncResult> {
  const result: SyncResult = { pushed: 0, pulled: 0, failed: 0 };
  const books = (await allBooks()).filter(book =>
    book.origin !== 'online' && (!book.serverId || book.serverId === server.id));
  const localIds = new Set(books.map(book => book.id));
  const stillConnected = () => samePairing(server);
  if (!books.length || !stillConnected()) return result;

  const remote: Record<string, SharedProgressRecord> = {};
  let pullFailed = false;
  // 大书架的文件名经 URL 编码后容易超过请求行长度，按实际编码长度分批。
  const batches: string[][] = [];
  let length = 0;
  for (const id of localIds) {
    const size = encodeURIComponent(id).length + 6;
    if (!batches.length || length + size > 6000) {
      batches.push([]);
      length = 0;
    }
    batches[batches.length - 1].push(id);
    length += size;
  }
  for (const batch of batches) {
    if (!stillConnected()) return result;
    try {
      Object.assign(remote, await fetchSharedProgress(batch));
    } catch {
      pullFailed = true;
      result.failed += 1;
      break;
    }
  }
  for (const [bookId, record] of Object.entries(remote)) {
    if (!stillConnected()) return result;
    if (!localIds.has(bookId)) continue;
    try {
      const changed = await updateProgress(bookId, mine => {
        if (mine?.dirty || (mine && mine.ts >= record.updated)) return;
        return fromServer(record, mine);
      });
      if (changed) result.pulled += 1;
    } catch {
      result.failed += 1;
    }
  }

  for (const record of await allProgress()) {
    if (!stillConnected()) return result;
    if (!localIds.has(record.bookId)) continue;
    const remoteRecord = remote[record.bookId];
    // 旧版本留下的干净记录电脑可能还没见过:补传一次,相当于迁移
    if (!record.dirty && (pullFailed || (remoteRecord && record.ts <= remoteRecord.updated))) continue;
    try {
      const chapters = chaptersOf(record);
      const merged = await pushSharedProgress({
        book: record.bookId,
        kind: record.kind,
        title: record.title,
        ch: record.ch,
        total: record.total,
        chapterTitle: record.chapter,
        scroll: record.scroll,
        chapters,
        updated: record.ts,
      });
      if (!stillConnected()) return result;
      await updateProgress(record.bookId, current => {
        if (!current || current.ts !== record.ts || current.dirty !== record.dirty) return;
        return merged ? fromServer(merged, current) : { ...current, chapters, dirty: false };
      });
      result.pushed += 1;
    } catch {
      result.failed += 1;
    }
  }
  if (result.pushed || result.pulled) announceLibraryChange();
  if (result.failed || !stillConnected()) return result;
  try {
    localStorage.setItem(LAST_SYNC_KEY, String(Date.now()));
  } catch {
    // 隐私模式忽略
  }
  return result;
}

export function dirtyCount(records: LocalProgress[]): number {
  return records.filter((item) => item.dirty).length;
}

let syncTimer: number | null = null;

/**
 * 延迟自动回传:阅读时每翻一章都会写一次本地进度,立刻上传会把请求打爆,
 * 所以这里做 4 秒防抖 + 单飞(同一时刻只跑一个),失败安静重试一次。
 * 与手动同步共用同一条在途请求，期间新写入的记录留给下一轮。
 */
export function scheduleSync(delay = 4000): void {
  const server = getActiveServer();
  if (!server) return;
  if (syncTimer !== null) window.clearTimeout(syncTimer);
  syncTimer = window.setTimeout(async () => {
    syncTimer = null;
    if (!samePairing(server)) return;
    const retry = () => window.setTimeout(() => {
      if (samePairing(server)) void syncProgress().catch(() => {});
    }, 8000);
    try {
      const running = inFlight && samePairing(server, inFlight.server);
      const result = await syncProgress();
      if (running && samePairing(server)) scheduleSync();
      else if (result.failed) retry();
    } catch {
      retry();
    }
  }, delay);
}
