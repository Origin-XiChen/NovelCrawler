/**
 * 手机直抓文库的全局任务队列。
 *
 * 抓取放在模块级跑：页面切走 / 详情弹层关掉都不中断，
 * 重新进源页还能看到进度并继续（断点在 localStorage，见 wenku8.ts）。
 */
import { useEffect, useState } from 'react';
import { buildEpub } from './epubBuild';
import { importLocalFile } from './offline/localImport';
import { announceLibraryChange } from './offline/useLibrary';
import { clearWenku8Partial, wenku8BookId, wenku8Download } from './wenku8';

export type Wenku8JobState = 'running' | 'done' | 'error';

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

const jobs = new Map<string, Wenku8Job>();
const listeners = new Set<() => void>();

function emit(): void {
  listeners.forEach((listener) => listener());
}

function snapshot(): Wenku8Job[] {
  return Array.from(jobs.values());
}

export function subscribeWenku8Jobs(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function useWenku8Jobs(): Wenku8Job[] {
  const [list, setList] = useState<Wenku8Job[]>(snapshot);
  useEffect(() => {
    setList(snapshot());
    return subscribeWenku8Jobs(() => setList(snapshot()));
  }, []);
  return list;
}

export function findWenku8Job(bookId: string): Wenku8Job | undefined {
  for (const job of jobs.values()) {
    if (job.bookId === bookId) return job;
  }
  return undefined;
}

export interface Wenku8Target {
  title: string;
  epub?: string;
  url?: string;
  summary?: string;
}

/** 开始（或复用正在跑的）手机直抓任务，返回任务 id。 */
export function startWenku8Job(target: Wenku8Target): string {
  const bookId = wenku8BookId(target.epub || target.url || '');
  if (!bookId) throw new Error('这本书没有文库书号，无法手机直抓');
  const running = Array.from(jobs.values()).find(
    (job) => job.bookId === bookId && job.state === 'running',
  );
  if (running) return running.id;

  const id = `${bookId}-${Date.now()}`;
  const job: Wenku8Job = {
    id,
    bookId,
    title: target.title,
    state: 'running',
    stage: 'toc',
    done: 0,
    total: 0,
  };
  jobs.set(id, job);
  emit();

  void (async () => {
    try {
      const book = await wenku8Download(bookId, {
        title: target.title,
        onProgress: (progress) => {
          job.stage = progress.stage;
          job.done = progress.done;
          job.total = progress.total;
          emit();
        },
      });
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
      job.state = 'error';
      job.error = cause instanceof Error ? cause.message : String(cause);
    } finally {
      emit();
    }
  })();

  return id;
}

/** 清理已完成/失败的任务记录（不影响断点）。 */
export function dismissWenku8Job(id: string): void {
  jobs.delete(id);
  emit();
}
