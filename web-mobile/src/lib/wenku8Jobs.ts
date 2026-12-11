/**
 * 手机直抓文库的全局任务队列。
 *
 * 抓取放在模块级跑：页面切走 / 详情弹层关掉都不中断，
 * 重新进「抓取中」页面还能看到进度并继续（断点在 localStorage，见 wenku8.ts）。
 */
import { useEffect, useState } from 'react';
import { buildEpub } from './epubBuild';
import { importLocalFile } from './offline/localImport';
import { announceLibraryChange } from './offline/useLibrary';
import { clearWenku8Partial, wenku8BookId, wenku8Download } from './wenku8';

export type Wenku8JobState = 'running' | 'done' | 'error' | 'cancelled';

export interface Wenku8Job {
  id: string;
  bookId: string;
  title: string;
  state: Wenku8JobState;
  stage: string;
  done: number;
  total: number;
  error?: string;
  localId?: string;
}

interface InternalJob extends Wenku8Job {
  controller: AbortController;
}

const jobs = new Map<string, InternalJob>();
const listeners = new Set<() => void>();

function emit(): void {
  listeners.forEach((listener) => listener());
}

function plain(job: InternalJob): Wenku8Job {
  const { controller: _controller, ...rest } = job;
  return rest;
}

function snapshot(): Wenku8Job[] {
  return Array.from(jobs.values()).map(plain);
}

export function subscribeWenku8Jobs(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function useWenku8Jobs(): Wenku8Job[] {
  const [list, setList] = useState<Wenku8Job[]>(snapshot);
  useEffect(() => {
    setList(snapshot());
    return subscribeWenku8Jobs(() => setList(snapshot()));
  }, []);
  return list;
}

/** 按书号找最近一条任务（运行中的优先）。 */
export function findWenku8Job(bookId: string): Wenku8Job | undefined {
  const matched = Array.from(jobs.values()).filter((item) => item.bookId === bookId);
  const job = matched.find((item) => item.state === 'running') || matched[matched.length - 1];
  return job ? plain(job) : undefined;
}

export interface Wenku8Target {
  title: string;
  epub?: string;
  url?: string;
  summary?: string;
}

function spawn(target: Wenku8Target): InternalJob {
  const bookId = wenku8BookId(target.epub || target.url || '');
  if (!bookId) throw new Error('这本书没有文库书号，无法手机直抓');
  const id = `${bookId}-${Date.now()}`;
  const job: InternalJob = {
    id,
    bookId,
    title: target.title,
    state: 'running',
    stage: 'toc',
    done: 0,
    total: 0,
    controller: new AbortController(),
  };
  jobs.set(id, job);
  emit();

  void (async () => {
    try {
      const book = await wenku8Download(bookId, {
        title: target.title,
        signal: job.controller.signal,
        onProgress: (progress) => {
          job.stage = progress.stage;
          job.done = progress.done;
          job.total = progress.total;
          emit();
        },
      });
      if (job.controller.signal.aborted) return;
      const file = await buildEpub({
        title: book.title,
        author: book.author,
        cover: book.cover,
        coverType: book.coverType,
        sections: book.sections,
      });
      const local = await importLocalFile(file, {
        online: true,
        title: book.title,
        description: target.summary,
      });
      job.state = 'done';
      job.localId = local.id;
      clearWenku8Partial(bookId);
      announceLibraryChange();
    } catch (cause) {
      if (job.controller.signal.aborted) {
        job.state = 'cancelled';
      } else {
        job.state = 'error';
        job.error = cause instanceof Error ? cause.message : String(cause);
      }
    } finally {
      emit();
    }
  })();

  return job;
}

/** 开始（或复用正在跑的）手机直抓任务，返回 job id。 */
export function startWenku8Job(target: Wenku8Target): string {
  const bookId = wenku8BookId(target.epub || target.url || '');
  if (!bookId) throw new Error('这本书没有文库书号，无法手机直抓');
  const running = Array.from(jobs.values()).find(
    (job) => job.bookId === bookId && job.state === 'running',
  );
  if (running) return running.id;
  return spawn(target).id;
}

/** 没在跑就新开一个（断点会续上），已在跑或已完成直接复用。 */
export function ensureWenku8Job(target: Wenku8Target): Wenku8Job {
  const bookId = wenku8BookId(target.epub || target.url || '');
  if (!bookId) throw new Error('这本书没有文库书号，无法手机直抓');
  const existing = Array.from(jobs.values())
    .filter((job) => job.bookId === bookId && (job.state === 'running' || job.state === 'done'))
    .pop();
  return plain(existing || spawn(target));
}

export function cancelWenku8Job(id: string): void {
  const job = jobs.get(id);
  if (!job) return;
  job.controller.abort();
  emit();
}

/** 清理已完成/失败/取消的任务记录（不影响断点）。 */
export function dismissWenku8Job(id: string): void {
  jobs.delete(id);
  emit();
}
