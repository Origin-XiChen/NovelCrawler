export interface ReadingProgress {
  chapter: number;
  total?: number;
  bookTitle?: string;
  chapterTitle?: string;
  scroll: number;
  chapters?: Record<string, number>;
  updated: number;
}

const PROGRESS_KEY = 'nc_mobile_progress_v1';
const PREFS_KEY = 'nc_mobile_reader_prefs_v1';

type ProgressMap = Record<string, ReadingProgress>;

function readProgress(): ProgressMap {
  try {
    const raw = localStorage.getItem(PROGRESS_KEY);
    const data = raw ? (JSON.parse(raw) as ProgressMap) : {};
    return data && typeof data === 'object' ? data : {};
  } catch {
    return {};
  }
}

function writeProgress(data: ProgressMap): void {
  try {
    localStorage.setItem(PROGRESS_KEY, JSON.stringify(data));
  } catch {
    // ignore
  }
}

function key(serverId: string, file: string): string {
  return `${serverId}::${file}`;
}

export function loadProgress(serverId: string, file: string): ReadingProgress | null {
  return readProgress()[key(serverId, file)] || null;
}

export function saveProgress(serverId: string, file: string, progress: ReadingProgress): void {
  const data = readProgress();
  data[key(serverId, file)] = progress;
  writeProgress(data);
}

export function loadAllProgress(serverId: string): Record<string, ReadingProgress> {
  const prefix = `${serverId}::`;
  const result: Record<string, ReadingProgress> = {};
  for (const [entryKey, progress] of Object.entries(readProgress())) {
    if (entryKey.startsWith(prefix)) result[entryKey.slice(prefix.length)] = progress;
  }
  return result;
}

export function latestProgress(serverId: string): { file: string; progress: ReadingProgress } | null {
  const prefix = `${serverId}::`;
  let best: { file: string; progress: ReadingProgress } | null = null;
  for (const [entryKey, progress] of Object.entries(readProgress())) {
    if (!entryKey.startsWith(prefix)) continue;
    if (!best || (progress.updated || 0) > (best.progress.updated || 0)) {
      best = { file: entryKey.slice(prefix.length), progress };
    }
  }
  return best;
}

export function clearProgress(serverId?: string): void {
  if (!serverId) {
    writeProgress({});
    return;
  }
  const prefix = `${serverId}::`;
  const data = readProgress();
  for (const entryKey of Object.keys(data)) {
    if (entryKey.startsWith(prefix)) delete data[entryKey];
  }
  writeProgress(data);
}

export type ReaderTheme = 'paper' | 'eye' | 'sepia' | 'night';

/** 翻页方式:整页翻(点击/滑动/音量键)或连续滚动 */
export type ReaderMode = 'scroll' | 'page';

export interface ReaderPrefs {
  fontSize: number;
  lineHeight: number;
  theme: ReaderTheme;
  family: 'serif' | 'sans';
  mode: ReaderMode;
  /** 翻页模式下用音量键翻页(仅 Android 原生壳可用) */
  volumeTurn: boolean;
  /** 自定义阅读背景,压缩后的 data URL;空串表示跟随主题 */
  background: string;
}

const DEFAULT_PREFS: ReaderPrefs = {
  fontSize: 18,
  lineHeight: 1.8,
  theme: 'paper',
  family: 'serif',
  mode: 'scroll',
  volumeTurn: true,
  background: '',
};

export function loadReaderPrefs(): ReaderPrefs {
  try {
    const raw = localStorage.getItem(PREFS_KEY);
    const data = raw ? (JSON.parse(raw) as Partial<ReaderPrefs>) : {};
    return {
      fontSize: Math.min(28, Math.max(14, Number(data.fontSize) || DEFAULT_PREFS.fontSize)),
      lineHeight: Math.min(2.4, Math.max(1.4, Number(data.lineHeight) || DEFAULT_PREFS.lineHeight)),
      theme: (['paper', 'eye', 'sepia', 'night'] as ReaderTheme[]).includes(data.theme as ReaderTheme)
        ? (data.theme as ReaderTheme)
        : DEFAULT_PREFS.theme,
      family: data.family === 'sans' ? 'sans' : 'serif',
      mode: data.mode === 'page' ? 'page' : 'scroll',
      volumeTurn: data.volumeTurn !== false,
      background:
        typeof data.background === 'string' && data.background.startsWith('data:image/')
          ? data.background
          : '',
    };
  } catch {
    return { ...DEFAULT_PREFS };
  }
}

export function saveReaderPrefs(prefs: ReaderPrefs): void {
  try {
    localStorage.setItem(PREFS_KEY, JSON.stringify(prefs));
  } catch {
    // ignore
  }
}
