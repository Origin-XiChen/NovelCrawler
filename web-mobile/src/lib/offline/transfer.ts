/**
 * 离线包导入:向电脑请求整本书的 ZIP,解出 manifest 后落进本地书库。
 * 只有这一步需要联网;之后断网照读。
 */
import JSZip from 'jszip';
import { apiDownload, apiGet, downloadRequest } from '../api';
import {
  BACKGROUND_DOWNLOAD_AVAILABLE,
  downloadInBackground,
  hasActiveBackgroundDownload,
  listBackgroundDownloads,
  readBackgroundDownload,
  removeBackgroundDownload,
} from '../background-download';
import { getActiveServer, samePairing } from '../connection';
import { checkBundle } from './bundle';
import { storeBundle, type ChapterRef, type LocalBook } from './db';
import { announceLibraryChange } from './useLibrary';

const SUPPORTED_BUNDLE_VERSION = 2;

/** 手机这次连接电脑的会话号:电脑"手机连接"页据此显示打包/传输进度 */
let sessionSid = '';
export function syncSid(): string {
  if (!sessionSid) {
    const bytes = new Uint8Array(8);
    crypto.getRandomValues?.(bytes);
    sessionSid =
      'app-' + Array.from(bytes, (v) => v.toString(16).padStart(2, '0')).join('');
  }
  return sessionSid;
}

export interface CatalogNovel {
  id: string;
  file: string;
  kind: 'txt' | 'epub';
  title: string;
  size: number;
  mtime: number;
  chapters: number;
  /** 电脑上封面的 mtime,用于判断手机端封面是否过期 */
  cover_mtime?: number;
  has_cover?: boolean;
}

export interface CatalogComic {
  id: string;
  file: string;
  title: string;
  kind: 'comic';
  size: number;
  mtime: number;
  pages: number;
  cover_mtime?: number;
  has_cover?: boolean;
}

export interface CatalogResult {
  ok: boolean;
  novels: CatalogNovel[];
  comics: CatalogComic[];
  generated: number;
}

interface BundleManifest {
  bundle_version: number;
  kind: 'txt' | 'epub' | 'comic';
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
}

export interface ImportTarget {
  kind: 'novel' | 'comic';
  /** 小说:文件名;漫画:PDF 文件名 */
  file: string;
  /** 漫画目录名(小说忽略) */
  title?: string;
  /** 漫画整本下载:一次打包该书全部话(忽略 file) */
  all?: boolean;
}

export type ImportStage = 'packing' | 'downloading' | 'unpacking' | 'done';

export interface ImportProgress {
  stage: ImportStage;
  /** 打包阶段:电脑已处理 chapter/page 数;传输阶段:已收字节 */
  done: number;
  total: number;
  /** 传输阶段 0~1,打包阶段为 -1(总量未知) */
  ratio: number;
  detail: string;
}

export function fetchCatalog(): Promise<CatalogResult> {
  return apiGet<CatalogResult>('/api/mobile/catalog', { sid: syncSid() });
}

function stageText(stage: ImportStage, done: number, total: number): string {
  if (stage === 'packing') return total ? `电脑打包中 ${done}/${total}` : '电脑打包中…';
  if (stage === 'unpacking') return '正在写入本地书库…';
  if (stage === 'done') return '已可离线阅读';
  return total ? `下载中 ${Math.round((done / total) * 100)}%` : '下载中…';
}

/**
 * 大书在电脑端解包可能几十秒,而这段时间 HTTP 上一个字节都没有。
 * 轮询电脑的手机会话状态,把"打包中 120/3000 章"透给界面,否则用户只看到卡在 0%。
 */
interface SyncTask {
  name: string;
  size: number;
  sent: number;
  status: string;
}

const PACKING_RE = /^packing(?: (\d+)\/(\d+))?/;

function watchPacking(onStage?: (p: ImportProgress) => void): () => void {
  let stopped = false;
  let timer = 0;
  const tick = async () => {
    if (stopped) return;
    try {
      const data = await apiGet<{ session?: { tasks?: SyncTask[] } | null }>(
        '/api/sync_status',
        { sid: syncSid() },
      );
      const tasks = data.session?.tasks || [];
      const status = tasks.length ? tasks[tasks.length - 1].status || '' : '';
      const matched = PACKING_RE.exec(status);
      if (matched) {
        const done = Number(matched[1] || 0);
        const total = Number(matched[2] || 0);
        onStage?.({ stage: 'packing', done, total, ratio: -1, detail: stageText('packing', done, total) });
      }
    } catch {
      // 状态接口失败不影响下载本身
    }
    if (!stopped) timer = window.setTimeout(() => void tick(), 1500);
  };
  void tick();
  return () => {
    stopped = true;
    window.clearTimeout(timer);
  };
}

/** 把已经下载到内存的离线包写进本地书库；下载方式（前台/后台）与这里无关。 */
async function importBundleBlob(
  blob: Blob,
  target?: ImportTarget,
  onStage?: (p: ImportProgress) => void,
  server = getActiveServer(),
): Promise<LocalBook> {
  onStage?.({ stage: 'unpacking', done: blob.size, total: blob.size, ratio: 1, detail: stageText('unpacking', 0, 0) });
  const zip = await JSZip.loadAsync(blob);
  const manifestFile = zip.file('manifest.json');
  if (!manifestFile) throw new Error('离线包缺少 manifest,请让电脑重新打包');
  const manifest = JSON.parse(await manifestFile.async('string')) as BundleManifest;
  if ((manifest.bundle_version || 0) > SUPPORTED_BUNDLE_VERSION) {
    throw new Error(
      `离线包版本过新（包 v${manifest.bundle_version}，App 支持 v${SUPPORTED_BUNDLE_VERSION}）：` +
        '请把手机 App 升级到最新版后再试',
    );
  }

  const comic = manifest.kind === 'comic';
  const id = comic ? `comic:${manifest.title}/${manifest.file}` : `novel:${manifest.file}`;
  const book: LocalBook = {
    id,
    kind: comic ? 'comic' : 'novel',
    format: manifest.kind,
    title:
      manifest.title ||
      (comic ? target?.title || '' : manifest.file.replace(/\.[^.]+$/, '')),
    file: manifest.file,
    total: checkBundle(zip, manifest),
    chapters: manifest.chapters || [],
    assets: manifest.assets || {},
    coverArc: manifest.cover || '',
    size: blob.size,
    srcMtime: Math.round(manifest.src_mtime || 0),
    srcSize: manifest.src_size || 0,
    importedAt: Date.now(),
    serverId: server?.id || '',
    serverName: server?.name || '',
    origin: 'download',
  };
  const saved = await storeBundle(book, blob);
  onStage?.({ stage: 'done', done: blob.size, total: blob.size, ratio: 1, detail: stageText('done', 0, 0) });
  return saved;
}

/**
 * 导出一本书到本地。onStage 会先收到电脑端的打包进度(可能持续几十秒,
 * 大书是电脑在解 EPUB/PDF,不是手机在下载),再收到传输进度。
 *
 * 原生 App 优先走 Android 前台服务下载:切后台/锁屏时 WebView 会被冻结,
 * 但原生下载不停;完成后把落盘文件读回来再解包导入。
 */
export async function importBook(
  target: ImportTarget,
  onStage?: (p: ImportProgress) => void,
): Promise<LocalBook> {
  const server = getActiveServer();
  if (!server) throw new Error('请先连接电脑');
  const query: Record<string, string> = { kind: target.kind, sid: syncSid() };
  if (target.kind === 'comic') {
    query.title = target.title || '';
    if (target.all) query.all = '1';
    else query.file = target.file;
  } else {
    query.file = target.file;
  }

  const stopPackingWatch = watchPacking(onStage);
  let blob: Blob;
  try {
    const request = downloadRequest('/api/mobile/bundle', query);
    if (request && BACKGROUND_DOWNLOAD_AVAILABLE) {
      try {
        const result = await downloadInBackground(
          {
            url: request.url,
            fileName: `bundle-${Date.now()}.zip`,
            title: target.kind === 'comic' ? target.title || target.file : target.file,
            headers: request.headers,
            pinned: request.pinned,
          },
          (progress) => {
            const total = progress.total > 0 ? progress.total : 0;
            const received = progress.received;
            onStage?.({
              stage: 'downloading',
              done: received,
              total,
              ratio: total ? Math.min(1, received / total) : 0,
              detail: stageText('downloading', received, total),
            });
          },
        );
        blob = result.blob;
      } catch (nativeCause) {
        if (!samePairing(server)) throw new Error('已切换电脑，请重新下载');
        // 证书/系统限制等情况下退回页面 fetch,保证功能不丢
        console.warn('[download] 后台下载失败,回退前台下载', nativeCause);
        blob = await apiDownload('/api/mobile/bundle', query, (received, total) => {
          onStage?.({
            stage: 'downloading',
            done: received,
            total,
            ratio: total ? Math.min(1, received / total) : 0,
            detail: stageText('downloading', received, total),
          });
        });
      }
    } else {
      blob = await apiDownload('/api/mobile/bundle', query, (received, total) => {
        onStage?.({
          stage: 'downloading',
          done: received,
          total,
          ratio: total ? Math.min(1, received / total) : 0,
          detail: stageText('downloading', received, total),
        });
      });
    }
  } finally {
    stopPackingWatch();
  }

  return importBundleBlob(blob, target, onStage, server);
}

/**
 * App 启动时恢复后台已经下完、但还没导入书库的离线包。
 * 进程被杀/用户切走后再回来都能接上,不用重新下一遍。
 */
export async function recoverFinishedDownloads(): Promise<number> {
  if (!BACKGROUND_DOWNLOAD_AVAILABLE || hasActiveBackgroundDownload()) return 0;
  const items = await listBackgroundDownloads();
  let imported = 0;
  for (const item of items) {
    // 更新安装包与书籍共用后台服务，不能把更新任务当成书籍删除。
    if (item.state === 'running' || !/^bundle-\d+\.zip$/i.test(item.fileName)) continue;
    if (item.state === 'done' && item.path) {
      try {
        const blob = await readBackgroundDownload(item.path);
        await importBundleBlob(blob);
        imported += 1;
      } catch (cause) {
        console.warn('[download] 恢复离线包失败', cause);
      }
    }
    await removeBackgroundDownload(item.id);
  }
  if (imported) announceLibraryChange();
  return imported;
}

/** 重新拉一次离线包(电脑上这本书更新过时用)。 */
export function refreshBook(
  book: LocalBook,
  onStage?: (p: ImportProgress) => void,
): Promise<LocalBook> {
  return importBook(
    book.kind === 'comic'
      ? { kind: 'comic', file: book.file, title: book.title }
      : { kind: 'novel', file: book.file },
    onStage,
  );
}

/**
 * 电脑上的源文件是否比本地包新。
 * 只比 mtime+大小:电脑上重新下载过同一本书,这两个值一定会变。
 */
export function isOutdated(book: LocalBook, entry: { mtime: number; size: number } | undefined): boolean {
  if (!entry) return false;
  return entry.mtime > book.srcMtime + 1 || entry.size !== book.srcSize;
}
