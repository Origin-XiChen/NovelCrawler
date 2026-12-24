/**
 * 手机本地导入的书回传电脑。
 * 电脑点「同步手机本地」后留下请求标记,手机联网时把原始 EPUB/TXT 传到暂存区,
 * 电脑确认后才收进书库,所以手机只管上传,不直接改电脑的下载目录。
 */
import { apiGet, apiPost, apiUpload } from '../api';
import { getActiveServer, samePairing } from '../connection';
import type { ServerEntry } from '../types';
import { allBooks, loadSource, markUploaded, type LocalBook } from './db';
import { announceLibraryChange } from './useLibrary';

interface PendingState {
  ok: boolean;
  requested: boolean;
  requested_at?: number;
  done_at?: number;
}

export interface UploadSummary {
  requested: boolean;
  uploaded: LocalBook[];
  failed: number;
}

let running = false;

async function uploadOriginal(book: LocalBook, server: ServerEntry): Promise<LocalBook | undefined> {
  const source = await loadSource(book.id);
  if (!source) throw new Error('这本书没有可回传的原始文件');
  if (!samePairing(server)) throw new Error('已切换电脑，回传已中止');
  const response = await apiUpload<{ ok: boolean }>('/api/mobile/sync/upload', source, { name: book.file });
  if (!response.ok) throw new Error('电脑未确认接收原文件');
  if (!samePairing(server)) throw new Error('已切换电脑，无法确认回传状态');
  return markUploaded(book);
}

/** 手动把单本书传回电脑：传到暂存区后，电脑端「手机本地书」里收进书库。 */
export async function pushBookToServer(book: LocalBook): Promise<void> {
  const server = getActiveServer();
  if (!server) throw new Error('还没有连接电脑');
  if (await uploadOriginal(book, server)) announceLibraryChange();
}

export async function syncImportedBooks(): Promise<UploadSummary> {
  const server = getActiveServer();
  if (running || !server) return { requested: false, uploaded: [], failed: 0 };
  running = true;
  try {
    let pending: PendingState;
    try {
      pending = await apiGet<PendingState>('/api/mobile/sync/pending');
    } catch {
      return { requested: false, uploaded: [], failed: 0 };
    }
    if (!pending.requested || !samePairing(server)) {
      return { requested: false, uploaded: [], failed: 0 };
    }

    const books = (await allBooks()).filter(
      (book) => book.origin === 'import' && book.syncState === 'pending',
    );
    const uploaded: LocalBook[] = [];
    let failed = 0;
    for (const book of books) {
      if (!samePairing(server)) break;
      try {
        const next = await uploadOriginal(book, server);
        if (next) uploaded.push(next);
        else failed += 1;
      } catch {
        failed += 1;
      }
    }

    // 有文件没传成就不回执,电脑端继续显示"等待手机上传",下一轮再试
    if (!failed && samePairing(server)) {
      try {
        await apiPost('/api/mobile/sync/ack', { uploaded: uploaded.length });
      } catch {
        // 文件已经在暂存区,回执失败不影响桌面端看到列表
      }
    }
    if (uploaded.length) announceLibraryChange();
    return { requested: true, uploaded, failed };
  } finally {
    running = false;
  }
}
