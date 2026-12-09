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

/** 翻页模式下的过场动画:平移 / 翻书(3D 门轴) / 无 */
export type PageAnim = 'slide' | 'flip' | 'none';

export interface ReaderPrefs {
  fontSize: number;
  lineHeight: number;
  theme: ReaderTheme;
  family: 'serif' | 'sans';
  mode: ReaderMode;
  /** 翻页模式下的过场动画;老配置没有这个字段时按平移处理 */
  pageAnim: PageAnim;
  /** 翻页模式下用音量键翻页(仅 Android 原生壳可用) */
  volumeTurn: boolean;
  /** 自定义阅读背景,压缩后的 data URL;空串表示跟随主题 */
  background: string;
  /** 用户是否主动选过主题;未选过时跟随系统黑夜模式 */
  themePinned: boolean;
}

const DEFAULT_PREFS: ReaderPrefs = {
  fontSize: 18,
  lineHeight: 1.8,
  theme: 'paper',
  family: 'serif',
  mode: 'scroll',
  pageAnim: 'slide',
  volumeTurn: true,
  background: '',
  themePinned: false,
};

function systemPrefersDark(): boolean {
  try {
    return window.matchMedia('(prefers-color-scheme: dark)').matches;
  } catch {
    return false;
  }
}

export function loadReaderPrefs(): ReaderPrefs {
  try {
    const raw = localStorage.getItem(PREFS_KEY);
    const data = raw ? (JSON.parse(raw) as Partial<ReaderPrefs>) : {};
    const background =
      typeof data.background === 'string' && data.background.startsWith('data:image/')
        ? data.background
        : '';
    const stored = (['paper', 'eye', 'sepia', 'night'] as ReaderTheme[]).includes(
      data.theme as ReaderTheme,
    )
      ? (data.theme as ReaderTheme)
      : undefined;
    // 旧版本默认就是 paper：存的是 paper 且没有标记时视为没主动选过，跟随系统黑夜模式。
    // 主动选过主题或自定义过背景的用户保持原样。
    const pinned = data.themePinned === true || (stored !== undefined && stored !== 'paper') || Boolean(background);
    return {
      fontSize: Math.min(28, Math.max(14, Number(data.fontSize) || DEFAULT_PREFS.fontSize)),
      lineHeight: Math.min(2.4, Math.max(1.4, Number(data.lineHeight) || DEFAULT_PREFS.lineHeight)),
      theme: pinned && stored ? stored : systemPrefersDark() ? 'night' : 'paper',
      family: data.family === 'sans' ? 'sans' : 'serif',
      mode: data.mode === 'page' ? 'page' : 'scroll',
      pageAnim: data.pageAnim === 'flip' || data.pageAnim === 'none' ? data.pageAnim : 'slide',
      volumeTurn: data.volumeTurn !== false,
      background,
      themePinned: pinned,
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
