import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type CSSProperties,
} from 'react';
import { useNavigate, useParams, useSearchParams } from 'react-router-dom';
import {
  ArrowLeft,
  Bookmark,
  ChevronLeft,
  ChevronRight,
  ImagePlus,
  List,
  Loader2,
  Minus,
  Pencil,
  Plus,
  RotateCcw,
  Trash2,
  X,
} from 'lucide-react';
import { mediaUrl } from '../lib/api';
import {
  addServer,
  bookmarksKey,
  fetchServer,
  listLocal,
  mergeBookmarks,
  removeLocal,
  removeServer,
  renameLocal,
  renameServer,
  replaceLocal,
  toggleLocal,
  type Bookmark as BookmarkMark,
} from '../lib/bookmarks';
import { errorMessage } from '../lib/format';
import { compressBackground } from '../lib/image';
import { IS_NATIVE } from '../lib/native';
import { clearSystemBarsOverride, overrideSystemBars } from '../lib/system-bars';
import { onVolumeKey, setVolumeKeysEnabled } from '../lib/volume-keys';
import {
  localBook,
  localNovelSource,
  onlineNovelSource,
  type NovelSource,
} from '../lib/content';
import {
  loadReaderPrefs,
  saveReaderPrefs,
  type PageAnim,
  type ReaderPrefs,
  type ReaderTheme,
} from '../lib/progress';
import {
  clampRatio,
  continuousPercent,
  flushSharedProgress,
  normalizeFraction,
  seedLegacyChapters,
} from '../lib/reading-progress';
import type { NovelChapter, NovelMeta } from '../lib/types';

const THEMES: { id: ReaderTheme; label: string; color: string }[] = [
  { id: 'paper', label: '纸白', color: '#f7f4ee' },
  { id: 'eye', label: '护眼', color: '#cfe7d2' },
  { id: 'sepia', label: '羊皮', color: '#efdfc2' },
  { id: 'night', label: '夜间', color: '#15171c' },
];

/** 在线章节里的 /api/... 资源要补上电脑地址;本地章节已经是 blob,不能再动。 */
function cleanHtml(html: string): string {
  return html
    .replace(
      /(\s(?:src|href|poster)\s*=\s*["'])(\/api\/[^"']*)/gi,
      (_match, prefix: string, path: string) => prefix + mediaUrl(path),
    )
    .replace(
      /url\(\s*(['"]?)(\/api\/[^)'"]*)\1\s*\)/gi,
      (_match, quote: string, path: string) => `url(${quote}${mediaUrl(path)}${quote})`,
    );
}

/** 正文自带与章节标题相同的首个标题元素时去掉(老导入的 EPUB 也能生效) */
function stripDupHeading(html: string, title: string): string {
  const key = title.replace(/\s+/g, ' ').trim();
  // 「第N章」是缺标题章节的自动兜底名，与正文无关：不去重，避免误删正文真标题
  if (!key || /^第\d+章$/.test(key)) return html;
  const match = /<(h[1-6])\b[^>]*>([\s\S]*?)<\/\1>/i.exec(html);
  if (!match) return html;
  const inner = new DOMParser().parseFromString(`<body>${match[2]}</body>`, 'text/html')
    .body.textContent;
  if ((inner || '').replace(/\s+/g, ' ').trim() !== key) return html;
  return html.slice(0, match.index) + html.slice(match.index + match[0].length);
}

function readRatio(element: HTMLElement | null, completeWhenFits = false): number {
  if (!element) return 0;
  const max = element.scrollHeight - element.clientHeight;
  if (max <= 4) return completeWhenFits ? 1 : 0;
  return clampRatio(element.scrollTop / max);
}

export default function NovelReaderPage() {
  const navigate = useNavigate();
  // /read/:file 读电脑上的书,/local/read/:id 读手机里的离线包
  const { file = '', id = '' } = useParams();
  const [searchParams, setSearchParams] = useSearchParams();
  const [source, setSource] = useState<NovelSource | null>(null);
  const [initialChapter] = useState(() => Number(searchParams.get('ch')) || 0);
  const [initialScroll] = useState(() => {
    const value = Number(searchParams.get('scroll'));
    return Number.isFinite(value) ? Math.min(1, Math.max(0, value)) : 0;
  });

  const [meta, setMeta] = useState<NovelMeta | null>(null);
  const [chapter, setChapter] = useState(0);
  const [chapterData, setChapterData] = useState<NovelChapter | null>(null);
  const [loadingMeta, setLoadingMeta] = useState(true);
  const [loadingChapter, setLoadingChapter] = useState(false);
  const [error, setError] = useState('');
  const [reloadToken, setReloadToken] = useState(0);
  const [chromeVisible, setChromeVisible] = useState(true);
  const [tocOpen, setTocOpen] = useState(false);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [tocQuery, setTocQuery] = useState('');
  const [prefs, setPrefs] = useState<ReaderPrefs>(() => loadReaderPrefs());
  const [chapterMap, setChapterMap] = useState<Record<string, number>>({});
  const [scrollFraction, setScrollFraction] = useState(0);
  const [pageIndex, setPageIndex] = useState(0);
  const [pageCount, setPageCount] = useState(1);
  const [bgError, setBgError] = useState('');
  const [marks, setMarks] = useState<BookmarkMark[]>([]);
  const [marksOpen, setMarksOpen] = useState(false);
  const [renameCh, setRenameCh] = useState(0);
  const [renameName, setRenameName] = useState('');

  const scrollRef = useRef<HTMLElement>(null);
  const chapterRef = useRef(chapter);
  const metaRef = useRef<NovelMeta | null>(meta);
  const sourceRef = useRef<NovelSource | null>(null);
  const chapterTitleRef = useRef('');
  const chapterDataRef = useRef<NovelChapter | null>(null);
  const chapterMapRef = useRef<Record<string, number>>({});
  const pendingScrollRef = useRef(0);
  const scrollTimerRef = useRef(0);
  const scrollRafRef = useRef(0);
  const prefsRef = useRef(prefs);
  const loadingChapterRef = useRef(loadingChapter);
  const tocOpenRef = useRef(tocOpen);
  const settingsOpenRef = useRef(settingsOpen);
  const scrollFractionRef = useRef(scrollFraction);
  const marksRef = useRef<BookmarkMark[]>([]);
  // 翻页模式的元素与测量结果
  const pagerWindowRef = useRef<HTMLDivElement>(null);
  const pagerTrackRef = useRef<HTMLDivElement>(null);
  const pageWidthRef = useRef(0);
  const pageIndexRef = useRef(0);
  const pageCountRef = useRef(1);
  const pagedChapterRef = useRef(-1);
  const lastLayoutModeRef = useRef<'scroll' | 'page'>('scroll');
  const bgInputRef = useRef<HTMLInputElement>(null);
  const touchStartRef = useRef<{ x: number; y: number } | null>(null);
  const suppressClickRef = useRef(0);
  const flipBusyRef = useRef(false);
  const flipTimerRef = useRef(0);

  chapterRef.current = chapter;
  metaRef.current = meta;
  sourceRef.current = source;
  prefsRef.current = prefs;
  loadingChapterRef.current = loadingChapter;
  tocOpenRef.current = tocOpen;
  settingsOpenRef.current = settingsOpen;
  scrollFractionRef.current = scrollFraction;
  marksRef.current = marks;

  const notesKey = source ? bookmarksKey(source.mode, file, source.bookId) : '';

  const total = meta?.chapters.length || 0;
  const currentTitle =
    chapterData?.title ||
    meta?.chapters.find((item) => item.idx === chapter)?.title ||
    `第 ${chapter} 章`;
  const liveChapterMap = useMemo(() => {
    const map = { ...chapterMap };
    if (chapter) {
      const fraction = normalizeFraction(scrollFraction);
      map[String(chapter)] = Math.max(map[String(chapter)] || 0, fraction);
    }
    return map;
  }, [chapter, chapterMap, scrollFraction]);
  const progressPercent = total
    ? continuousPercent({
        total,
        ch: chapter,
        scroll: scrollFraction,
        chapters: liveChapterMap,
      })
    : 0;

  const pageFraction = useCallback(() => {
    const pages = pageCountRef.current;
    if (pages <= 1) return 1;
    return clampRatio(pageIndexRef.current / (pages - 1));
  }, []);

  const currentFraction = useCallback(() => {
    if (prefsRef.current.mode === 'page') return pageFraction();
    return readRatio(scrollRef.current, Boolean(chapterDataRef.current));
  }, [pageFraction]);

  const rememberChapter = useCallback((index: number, fraction: number) => {
    if (!index) return;
    const value = normalizeFraction(fraction);
    if (value <= 0) return;
    const key = String(index);
    if (value <= (chapterMapRef.current[key] || 0)) return;
    const next = { ...chapterMapRef.current, [key]: value };
    chapterMapRef.current = next;
    setChapterMap(next);
  }, []);

  const persist = useCallback(
    (ratio?: number) => {
      const current = sourceRef.current;
      const currentMeta = metaRef.current;
      if (!current || !currentMeta || !chapterRef.current) return;
      const value = ratio === undefined ? currentFraction() : ratio;
      const key = String(chapterRef.current);
      const fraction = normalizeFraction(value);
      const map = { ...chapterMapRef.current };
      if (fraction > 0) map[key] = Math.max(map[key] || 0, fraction);
      chapterMapRef.current = map;
      setChapterMap(map);
      current.saveProgress(
        chapterRef.current,
        currentMeta.chapters.length,
        chapterTitleRef.current,
        value,
        map,
      );
    },
    [currentFraction],
  );
  const persistRef = useRef(persist);
  persistRef.current = persist;

  useEffect(() => {
    let cancelled = false;
    if (id) {
      setLoadingMeta(true);
      setError('');
      localBook(id)
        .then((book) => {
          if (cancelled) return;
          if (!book || book.kind !== 'novel') {
            setError('这本书不在手机里,请先在"电脑"页下载到手机');
            setLoadingMeta(false);
            return;
          }
          setSource(localNovelSource(book));
        })
        .catch((cause) => {
          if (!cancelled) {
            setError(errorMessage(cause));
            setLoadingMeta(false);
          }
        });
      return () => {
        cancelled = true;
      };
    }
    if (!file) {
      navigate('/home', { replace: true });
      return undefined;
    }
    const online = onlineNovelSource(file);
    if (!online) {
      navigate('/connect', { replace: true });
      return undefined;
    }
    setSource(online);
    return undefined;
  }, [file, id, navigate]);

  useEffect(() => {
    if (!source || !notesKey) {
      setMarks([]);
      marksRef.current = [];
      return undefined;
    }
    let alive = true;
    const local = listLocal(notesKey);
    setMarks(local);
    marksRef.current = local;
    // 在线阅读:合并电脑端书签,手机和电脑看到的是同一份
    if (source.mode === 'online') {
      void fetchServer(notesKey).then((server) => {
        if (!alive || !server) return;
        const merged = mergeBookmarks(local, server);
        replaceLocal(notesKey, merged);
        setMarks(merged);
        marksRef.current = merged;
      });
    }
    return () => {
      alive = false;
    };
  }, [notesKey, source]);

  useEffect(() => {
    if (!source) return;
    let cancelled = false;
    setLoadingMeta(true);
    setError('');
    Promise.all([source.loadMeta(), source.loadProgress()])
      .then(([data, saved]) => {
        if (cancelled) return;
        const chapters = data.chapters || [];
        setMeta({ ...data, chapters });
        const maximum = Math.max(1, chapters.length);
        const start = Math.min(Math.max(1, initialChapter || saved?.ch || 1), maximum);
        const seeded =
          saved?.chapters && Object.keys(saved.chapters).length
            ? saved.chapters
            : seedLegacyChapters(saved?.ch || 0, saved?.scroll || 0, chapters.length);
        chapterMapRef.current = seeded;
        setChapterMap(seeded);
        chapterDataRef.current = null;
        setScrollFraction(0);
        // 明确跳章时不回滚滚动位置,只有"接着上次读"才恢复;
        // 带 scroll 参数(书签跳转)时按参数定位
        const explicitScroll =
          initialScroll > 0 && start === initialChapter ? clampRatio(initialScroll) : null;
        pendingScrollRef.current =
          explicitScroll !== null
            ? explicitScroll
            : initialChapter && initialChapter !== saved?.ch
              ? 0
              : saved?.scroll || 0;
        setChapter(start);
      })
      .catch((cause) => {
        if (!cancelled) setError(errorMessage(cause));
      })
      .finally(() => {
        if (!cancelled) setLoadingMeta(false);
      });
    return () => {
      cancelled = true;
    };
  }, [initialChapter, initialScroll, reloadToken, source]);

  useEffect(() => {
    if (!meta || !chapter) return;
    if (Number(searchParams.get('ch')) === chapter) return;
    const next = new URLSearchParams(searchParams);
    next.set('ch', String(chapter));
    setSearchParams(next, { replace: true });
  }, [chapter, meta, searchParams, setSearchParams]);

  useEffect(() => {
    if (!source || !meta || !chapter) return;
    let cancelled = false;
    setLoadingChapter(true);
    setError('');
    setChapterData(null);
    chapterDataRef.current = null;
    // 断网/电脑睡眠时 fetch 可能永远不返回，翻页会被 loadingChapter 一直挡住、像卡死。
    // 超时先放开交互并给重试入口；请求晚到仍会把正文补上。
    const timer = window.setTimeout(() => {
      if (cancelled) return;
      setLoadingChapter(false);
      setError('加载超时：电脑没有响应，检查网络后重试');
    }, 15000);
    source
      .loadChapter(chapter)
      .then((data) => {
        if (cancelled) return;
        window.clearTimeout(timer);
        setError('');
        setChapterData(data);
        chapterDataRef.current = data;
        chapterTitleRef.current = data.title || '';
        const savedScroll = pendingScrollRef.current;
        rememberChapter(chapter, savedScroll);
        setScrollFraction(savedScroll);
        persist(savedScroll);
        requestAnimationFrame(() => {
          requestAnimationFrame(() => {
            if (prefsRef.current.mode !== 'scroll') return;
            const element = scrollRef.current;
            if (!element) return;
            element.scrollTop = savedScroll * Math.max(0, element.scrollHeight - element.clientHeight);
          });
        });
      })
      .catch((cause) => {
        if (!cancelled) setError(errorMessage(cause));
      })
      .finally(() => {
        window.clearTimeout(timer);
        if (!cancelled) setLoadingChapter(false);
      });
    return () => {
      cancelled = true;
      window.clearTimeout(timer);
    };
  }, [chapter, meta, persist, reloadToken, rememberChapter, source]);

  useEffect(() => {
    const handleVisibility = () => {
      if (document.visibilityState === 'hidden') {
        persistRef.current();
        flushSharedProgress();
      }
    };
    document.addEventListener('visibilitychange', handleVisibility);
    return () => {
      document.removeEventListener('visibilitychange', handleVisibility);
      window.clearTimeout(scrollTimerRef.current);
      window.cancelAnimationFrame(scrollRafRef.current);
      persistRef.current();
      flushSharedProgress();
    };
  }, []);

  const goChapter = useCallback(
    (index: number, opts?: { atEnd?: boolean }) => {
      const maximum = metaRef.current?.chapters.length || 0;
      if (index < 1 || index > maximum) return;
      setTocOpen(false);
      setChromeVisible(true);
      if (index === chapterRef.current) return;
      persist();
      pendingScrollRef.current = opts?.atEnd ? 1 : 0;
      setChapter(index);
    },
    [persist],
  );

  /**
   * 翻页模式的分页:内容用 CSS 多栏横向排开,每栏一页。
   * target 省略时按"本章已分过页就保持当前比例、新章节用待恢复位置"处理。
   * 也充当小窗/横竖屏切换时的重排入口 —— 字号不动,只重算列宽与页数。
   */
  const layoutPages = useCallback(
    (target?: number) => {
      if (prefsRef.current.mode !== 'page') return;
      // 加载中/出错时没有正文可分页,别把"载入提示"当成一章记进度
      if (!chapterDataRef.current) return;
      const win = pagerWindowRef.current;
      const track = pagerTrackRef.current;
      if (!win || !track) return;
      if (!flipBusyRef.current && win.style.transform) win.style.transform = '';
      // 用带小数的实测宽度：clientWidth 会取整，列宽却按小数排，
      // 每页差零点几像素，翻到后面就会在屏幕边上漏出下一页的字。
      const rect = win.getBoundingClientRect();
      const width = rect.width;
      const height = rect.height;
      if (width < 40 || height < 40) return;
      track.style.height = `${height}px`;
      track.style.columnWidth = `${width}px`;
      track.style.columnGap = '0px';
      // 读 scrollWidth 会强制布局:必须先把列宽写进去,否则量到的是上一次的列数
      const totalWidth = track.scrollWidth;
      let pages = Math.max(1, Math.round(totalWidth / width));
      let step = pages > 1 ? totalWidth / pages : width;
      // 列宽被浏览器取整时，用「实际列距」当步长；偏离太多说明量到的不是整列，退回按屏宽算
      if (!Number.isFinite(step) || step < width * 0.98 || step > width * 1.02) {
        pages = Math.max(1, Math.ceil((totalWidth - 1) / width));
        step = width;
      }
      let fraction: number;
      if (target !== undefined) fraction = target;
      else if (pagedChapterRef.current !== chapterRef.current) {
        fraction = normalizeFraction(pendingScrollRef.current);
      } else if (lastLayoutModeRef.current !== 'page') {
        // 刚从滚动模式切过来:沿用当前滚动位置,而不是旧的分页页码
        fraction = normalizeFraction(scrollFractionRef.current);
      } else fraction = pageFraction();
      const switched = pagedChapterRef.current !== chapterRef.current || lastLayoutModeRef.current !== 'page';
      pagedChapterRef.current = chapterRef.current;
      lastLayoutModeRef.current = 'page';
      const index =
        pages <= 1 ? 0 : Math.min(pages - 1, Math.max(0, Math.round(fraction * (pages - 1))));
      // 字号/图片晚到会触发多次重排：尺寸和页码都没变就别再动 transform，
      // 否则每次都会播一遍 0.16s 过渡，看着像下一页的字滑进来。
      const unchanged =
        !switched &&
        index === pageIndexRef.current &&
        Math.abs(step - pageWidthRef.current) < 0.01 &&
        pages === pageCountRef.current;
      pageWidthRef.current = step;
      pageCountRef.current = pages;
      pageIndexRef.current = index;
      if (unchanged) return;
      setPageCount(pages);
      setPageIndex(index);
      track.style.transition = 'none';
      track.style.transform = `translate3d(${-index * step}px, 0, 0)`;
      void track.offsetWidth; // 立刻落盘这次位移，避免把重排当成翻页动画
      track.style.transition = '';
      setScrollFraction(pages <= 1 ? 1 : clampRatio(index / (pages - 1)));
    },
    [pageFraction],
  );

  const applyMarks = useCallback((list: BookmarkMark[]) => {
    setMarks(list);
    marksRef.current = list;
  }, []);

  const currentMarked = marks.some((item) => item.ch === chapter);

  /** 收藏 / 取消当前阅读位置;在线阅读同时写入电脑端。 */
  const toggleCurrentMark = useCallback(async () => {
    if (!source || !notesKey || !chapter) return;
    const existing = marksRef.current.some((item) => item.ch === chapter);
    const mark: BookmarkMark = {
      ch: chapter,
      scroll: clampRatio(currentFraction()),
      chapter: currentTitle,
      name: '',
      ts: Math.floor(Date.now() / 1000),
    };
    let list = existing
      ? removeLocal(notesKey, chapter)
      : toggleLocal(notesKey, mark);
    applyMarks(list);
    if (source.mode === 'online') {
      const server = existing
        ? await removeServer(notesKey, chapter)
        : await addServer(notesKey, mark, source.title);
      if (server) {
        list = mergeBookmarks(list, server);
        replaceLocal(notesKey, list);
        applyMarks(list);
      }
    }
  }, [applyMarks, chapter, currentFraction, currentTitle, notesKey, source]);

  const saveBookmarkName = useCallback(async () => {
    if (!source || !notesKey || !renameCh) return;
    const name = renameName.trim();
    let list = renameLocal(notesKey, renameCh, name);
    applyMarks(list);
    if (source.mode === 'online') {
      const server = await renameServer(notesKey, renameCh, name);
      if (server) {
        list = mergeBookmarks(list, server);
        replaceLocal(notesKey, list);
        applyMarks(list);
      }
    }
    setRenameCh(0);
    setRenameName('');
  }, [applyMarks, notesKey, renameCh, renameName, source]);

  const deleteBookmark = useCallback(
    async (ch: number) => {
      if (!source || !notesKey) return;
      let list = removeLocal(notesKey, ch);
      applyMarks(list);
      if (source.mode === 'online') {
        const server = await removeServer(notesKey, ch);
        if (server) {
          list = mergeBookmarks(list, server);
          replaceLocal(notesKey, list);
          applyMarks(list);
        }
      }
      if (renameCh === ch) setRenameCh(0);
    },
    [applyMarks, notesKey, renameCh, source],
  );

  const jumpToMark = useCallback(
    (mark: BookmarkMark) => {
      setMarksOpen(false);
      setChromeVisible(true);
      const fraction = clampRatio(mark.scroll);
      if (mark.ch === chapterRef.current) {
        if (prefsRef.current.mode === 'page') {
          layoutPages(fraction);
        } else {
          const element = scrollRef.current;
          if (element) {
            element.scrollTop =
              fraction * Math.max(0, element.scrollHeight - element.clientHeight);
            setScrollFraction(fraction);
            persist(fraction);
          }
        }
        return;
      }
      pendingScrollRef.current = fraction;
      setChapter(mark.ch);
    },
    [layoutPages, persist],
  );

  // 章节/字号/字体变化后重新分页;图片晚到、字体晚加载、窗口尺寸变化也补算
  useEffect(() => {
    if (prefs.mode !== 'page') return undefined;
    const win = pagerWindowRef.current;
    if (!win) return undefined;
    let timer = 0;
    const schedule = () => {
      window.clearTimeout(timer);
      timer = window.setTimeout(() => layoutPages(), 80);
    };
    layoutPages();
    const track = pagerTrackRef.current;
    const images = track ? Array.from(track.querySelectorAll('img')) : [];
    for (const image of images) {
      image.addEventListener('load', schedule);
      image.addEventListener('error', schedule);
    }
    let observer: ResizeObserver | null = null;
    if (typeof ResizeObserver !== 'undefined') {
      observer = new ResizeObserver(schedule);
      observer.observe(win);
    }
    if (document.fonts) void document.fonts.ready.then(schedule).catch(() => undefined);
    return () => {
      window.clearTimeout(timer);
      observer?.disconnect();
      for (const image of images) {
        image.removeEventListener('load', schedule);
        image.removeEventListener('error', schedule);
      }
    };
  }, [chapterData, layoutPages, prefs.family, prefs.fontSize, prefs.lineHeight, prefs.mode]);

  // 翻页 → 滚动切换时,停回对应的滚动位置
  useEffect(() => {
    if (prefs.mode !== 'scroll') return undefined;
    lastLayoutModeRef.current = 'scroll';
    const element = scrollRef.current;
    if (!element || !chapterDataRef.current) return undefined;
    const fraction = normalizeFraction(scrollFractionRef.current);
    const frame = requestAnimationFrame(() => {
      element.scrollTop = fraction * Math.max(0, element.scrollHeight - element.clientHeight);
    });
    return () => cancelAnimationFrame(frame);
  }, [prefs.mode]);

  /**
   * 翻书动画：整屏当作一张纸，绕左侧书脊转出去/转回来。
   * 纯 CSS 3D、只动一个元素，不复制正文 DOM —— 大章节也不会因为做快照而卡顿。
   * 向后翻时书页本就是平铺在下面的，所以「转走 → 换页 → 直接出现」比让新页再荡进来更像真书。
   */
  const runFlipAnimation = useCallback(
    (win: HTMLDivElement, track: HTMLDivElement, next: number, step: number, delta: 1 | -1) => {
      flipBusyRef.current = true;
      window.clearTimeout(flipTimerRef.current);
      const settle = () => {
        win.style.transition = '';
        win.style.transform = '';
        flipBusyRef.current = false;
      };
      const swap = () => {
        track.style.transition = 'none';
        track.style.transform = `translate3d(${-next * step}px, 0, 0)`;
        void track.offsetWidth;
        track.style.transition = '';
      };
      if (delta === 1) {
        win.style.transition = 'transform 170ms ease-in';
        win.style.transform = 'rotateY(-86deg)';
        flipTimerRef.current = window.setTimeout(() => {
          swap();
          win.style.transition = 'none';
          win.style.transform = 'rotateY(0deg)';
          void win.offsetWidth;
          flipTimerRef.current = window.setTimeout(settle, 40);
        }, 175);
        return;
      }
      // 往回翻：新页先贴到书脊，再展开盖回来
      swap();
      win.style.transition = 'none';
      win.style.transform = 'rotateY(-86deg)';
      void win.offsetWidth;
      win.style.transition = 'transform 190ms ease-out';
      win.style.transform = 'rotateY(0deg)';
      flipTimerRef.current = window.setTimeout(settle, 200);
    },
    [],
  );

  const flipPage = useCallback(
    (delta: 1 | -1) => {
      if (prefsRef.current.mode !== 'page') return;
      if (loadingChapterRef.current || !chapterDataRef.current) return;
      // 动画没放完就再来一次会把页码和画面翻乱，连点直接忽略
      if (flipBusyRef.current) return;
      const pages = pageCountRef.current;
      const next = pageIndexRef.current + delta;
      if (next >= pages) {
        goChapter(chapterRef.current + 1);
        return;
      }
      if (next < 0) {
        goChapter(chapterRef.current - 1, { atEnd: true });
        return;
      }
      pageIndexRef.current = next;
      setPageIndex(next);
      const track = pagerTrackRef.current;
      const win = pagerWindowRef.current;
      const step = pageWidthRef.current;
      const anim = prefsRef.current.pageAnim;
      if (track && step) {
        if (anim === 'flip' && win) {
          runFlipAnimation(win, track, next, step, delta);
        } else if (anim === 'none') {
          track.style.transition = 'none';
          track.style.transform = `translate3d(${-next * step}px, 0, 0)`;
          void track.offsetWidth;
          track.style.transition = '';
        } else {
          track.style.transform = `translate3d(${-next * step}px, 0, 0)`;
        }
      }
      const fraction = pages <= 1 ? 1 : clampRatio(next / (pages - 1));
      setScrollFraction(fraction);
      persist(fraction);
    },
    [goChapter, persist, runFlipAnimation],
  );
  const flipPageRef = useRef(flipPage);
  flipPageRef.current = flipPage;
  const goChapterRef = useRef(goChapter);
  goChapterRef.current = goChapter;

  useEffect(() => {
    const handleKey = (event: KeyboardEvent) => {
      const target = event.target as HTMLElement | null;
      if (target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA')) return;
      if (event.key === 'ArrowLeft') {
        event.preventDefault();
        if (prefsRef.current.mode === 'page') flipPageRef.current(-1);
        else goChapterRef.current(chapterRef.current - 1);
      } else if (event.key === 'ArrowRight') {
        event.preventDefault();
        if (prefsRef.current.mode === 'page') flipPageRef.current(1);
        else goChapterRef.current(chapterRef.current + 1);
      } else if (event.key === 'Escape') {
        setTocOpen(false);
        setSettingsOpen(false);
      }
    };
    window.addEventListener('keydown', handleKey);
    return () => window.removeEventListener('keydown', handleKey);
  }, []);

  // 音量键翻页:只在翻页模式开启时让原生层拦截音量键(见 VolumeKeysPlugin)
  useEffect(() => {
    const active = prefs.mode === 'page' && prefs.volumeTurn;
    void setVolumeKeysEnabled(active);
    return () => {
      void setVolumeKeysEnabled(false);
    };
  }, [prefs.mode, prefs.volumeTurn]);

  useEffect(() => {
    if (prefs.mode !== 'page' || !prefs.volumeTurn) return undefined;
    return onVolumeKey((event) => {
      if (tocOpenRef.current || settingsOpenRef.current) return;
      flipPageRef.current(event.direction === 'down' ? 1 : -1);
    });
  }, [prefs.mode, prefs.volumeTurn]);

  // 系统状态栏跟随阅读主题:夜间模式不再留下亮白的状态栏
  useEffect(() => {
    const color = THEMES.find((item) => item.id === prefs.theme)?.color || '#f7f4ee';
    overrideSystemBars(color, prefs.theme === 'night');
  }, [prefs.theme]);

  // 退出阅读页恢复跟随系统深浅色,而不是固定浅色
  useEffect(() => () => clearSystemBarsOverride(), []);

  useEffect(() => {
    if (!tocOpen) return;
    const timer = window.setTimeout(() => {
      document.querySelector('.toc-row.is-current')?.scrollIntoView({ block: 'center' });
    }, 60);
    return () => window.clearTimeout(timer);
  }, [tocOpen]);

  const handleScroll = () => {
    if (prefsRef.current.mode !== 'scroll') return;
    if (!scrollRafRef.current) {
      scrollRafRef.current = window.requestAnimationFrame(() => {
        scrollRafRef.current = 0;
        setScrollFraction(currentFraction());
      });
    }
    if (scrollTimerRef.current) return;
    scrollTimerRef.current = window.setTimeout(() => {
      scrollTimerRef.current = 0;
      persist();
    }, 600);
  };

  const handleContentClick = (event: React.MouseEvent<HTMLElement>) => {
    const target = event.target as HTMLElement;
    if (target.closest('a, button')) return;
    if (window.getSelection()?.toString()) return;
    setChromeVisible((value) => !value);
  };

  const handleArticleClick = (event: React.MouseEvent<HTMLElement>) => {
    const anchor = (event.target as HTMLElement).closest('a');
    if (!anchor) {
      // 翻页模式的点按由外层分区处理(左/右翻页、中间呼出工具栏)
      if (prefsRef.current.mode !== 'page') handleContentClick(event);
      return;
    }
    const marker = anchor.getAttribute('data-epub-chap');
    if (marker) {
      event.preventDefault();
      event.stopPropagation();
      const targetPath = decodeURIComponent(marker);
      const target = meta?.chapters.find((item) => item.path === targetPath);
      if (target) goChapter(target.idx);
      return;
    }
    const href = anchor.getAttribute('href') || '';
    if (href.startsWith('#')) {
      event.stopPropagation();
      return;
    }
    event.preventDefault();
    event.stopPropagation();
    if (/^https?:/i.test(href)) window.open(href, '_blank', 'noopener,noreferrer');
  };

  // 翻页手势:横向滑动翻页;轻点左/右 28% 区域翻页,中间呼出工具栏
  const handlePagerTouchStart = (event: React.TouchEvent<HTMLDivElement>) => {
    const touch = event.touches[0];
    if (!touch) return;
    touchStartRef.current = { x: touch.clientX, y: touch.clientY };
  };

  const handlePagerTouchEnd = (event: React.TouchEvent<HTMLDivElement>) => {
    const start = touchStartRef.current;
    touchStartRef.current = null;
    if (!start) return;
    const touch = event.changedTouches[0];
    if (!touch) return;
    const dx = touch.clientX - start.x;
    const dy = touch.clientY - start.y;
    if (Math.abs(dx) > 46 && Math.abs(dx) > Math.abs(dy) * 1.3) {
      suppressClickRef.current = Date.now() + 400;
      flipPageRef.current(dx < 0 ? 1 : -1);
    }
  };

  const handlePagerClick = (event: React.MouseEvent<HTMLDivElement>) => {
    if (Date.now() < suppressClickRef.current) return;
    const target = event.target as HTMLElement;
    if (target.closest('a, button')) return;
    if (window.getSelection()?.toString()) return;
    const rect = event.currentTarget.getBoundingClientRect();
    const x = event.clientX - rect.left;
    if (x < rect.width * 0.28) flipPageRef.current(-1);
    else if (x > rect.width * 0.72) flipPageRef.current(1);
    else setChromeVisible((value) => !value);
  };

  const updatePrefs = (patch: Partial<ReaderPrefs>) => {
    setPrefs((previous) => {
      const next = { ...previous, ...patch };
      saveReaderPrefs(next);
      return next;
    });
  };

  const handlePickBackground = async (event: React.ChangeEvent<HTMLInputElement>) => {
    const input = event.currentTarget;
    const picked = input.files?.[0];
    input.value = '';
    if (!picked) return;
    setBgError('');
    try {
      const data = await compressBackground(picked);
      updatePrefs({ background: data });
    } catch (cause) {
      setBgError(errorMessage(cause));
    }
  };

  const renderedHtml = useMemo(() => {
    const html = chapterData?.html || '';
    if (!html) return '';
    const base = source?.mode === 'online' ? cleanHtml(html) : html;
    return source?.epub ? stripDupHeading(base, chapterData?.title || '') : base;
  }, [chapterData, source]);
  // 滚动时百分比会频繁重渲染,段落节点缓存住,别每次都重建几千个 <p>
  const textBody = useMemo(
    () =>
      (chapterData?.text || '')
        .split(/\n+/)
        .map((line) => line.trim())
        .filter(Boolean)
        .map((line, index) => <p key={index}>{line}</p>),
    [chapterData?.text],
  );
  const tocItems = useMemo(() => {
    const chapters = meta?.chapters || [];
    const keyword = tocQuery.trim().toLowerCase();
    if (!keyword) return chapters;
    return chapters.filter((item) =>
      `${item.volume || ''} ${item.title || ''} ${item.idx}`.toLowerCase().includes(keyword),
    );
  }, [meta, tocQuery]);

  const fontFamily =
    prefs.family === 'serif'
      ? '"Noto Serif SC", "Songti SC", STSong, SimSun, serif'
      : 'system-ui, -apple-system, "PingFang SC", "Microsoft YaHei", sans-serif';

  const backHref = source?.detailHref || (id ? '/shelf' : '/library');
  const paged = prefs.mode === 'page';

  const body = error ? (
    <div className="reader-message">
      <p>{error}</p>
      {source && (
        <button
          type="button"
          className="btn btn--primary"
          onClick={() => setReloadToken((v) => v + 1)}
        >
          重试
        </button>
      )}
    </div>
  ) : loadingMeta || loadingChapter ? (
    <div className="reader-message">
      <Loader2 size={26} className="spin" />
      <p>{loadingMeta ? '正在读取目录…' : '正在加载章节…'}</p>
    </div>
  ) : (
    <article
      className="reader-content"
      style={{
        fontSize: `${prefs.fontSize}px`,
        lineHeight: prefs.lineHeight,
        fontFamily,
      }}
      onClick={handleArticleClick}
    >
      <h1 className="reader-chapter-title">{chapterData?.title || currentTitle}</h1>
      {source?.epub ? (
        <div className="epub-body" dangerouslySetInnerHTML={{ __html: renderedHtml }} />
      ) : (
        <div className="txt-body">{textBody}</div>
      )}
      {chapter < total && (
        <button
          type="button"
          className="reader-next-chapter"
          onClick={() => goChapter(chapter + 1)}
        >
          下一章
          <ChevronRight size={16} />
        </button>
      )}
      <div className="reader-end">— 本章完 —</div>
    </article>
  );

  return (
    <div
      className="reader"
      data-theme={prefs.theme}
      data-bg={prefs.background ? 'custom' : undefined}
      style={
        prefs.background
          ? ({ '--reader-photo': `url("${prefs.background}")` } as CSSProperties)
          : undefined
      }
    >
      <div className="reader-edge-progress">
        <i style={{ width: `${progressPercent}%` }} />
      </div>

      <header className={`reader-bar reader-top${chromeVisible ? ' is-visible' : ''}`}>
        <button
          type="button"
          className="icon-btn"
          aria-label="返回详情"
          onClick={() => {
            persist();
            navigate(backHref);
          }}
        >
          <ArrowLeft size={22} />
        </button>
        <div className="reader-top__title">
          <strong>{source?.title || '正在打开…'}</strong>
          <span>{chapter ? currentTitle : ''}</span>
        </div>
        <button
          type="button"
          className="icon-btn"
          aria-label="书签"
          onClick={() => setMarksOpen(true)}
        >
          <Bookmark size={22} fill={currentMarked ? 'currentColor' : 'none'} />
        </button>
        <button
          type="button"
          className="icon-btn"
          aria-label="目录"
          onClick={() => setTocOpen(true)}
        >
          <List size={22} />
        </button>
        <button
          type="button"
          className="reader-aa"
          aria-label="阅读设置"
          onClick={() => setSettingsOpen(true)}
        >
          Aa
        </button>
      </header>

      {paged ? (
        <div
          className="reader-pager"
          onTouchStart={handlePagerTouchStart}
          onTouchEnd={handlePagerTouchEnd}
          onClick={handlePagerClick}
        >
          <div className="reader-pager__window" ref={pagerWindowRef}>
            <div className="reader-pager__track" ref={pagerTrackRef}>
              {body}
            </div>
          </div>
        </div>
      ) : (
        <main ref={scrollRef} className="reader-scroll" onScroll={handleScroll}>
          {body}
        </main>
      )}

      <footer className={`reader-bar reader-bottom${chromeVisible ? ' is-visible' : ''}`}>
        <button
          type="button"
          className="icon-btn"
          aria-label="上一章"
          disabled={chapter <= 1 || loadingChapter}
          onClick={() => goChapter(chapter - 1)}
        >
          <ChevronLeft size={24} />
        </button>
        <div className="reader-progress">
          <span title="总进度只统计从第 1 章起连续读过的部分，跳读不计入">
            {paged && (
              <>
                第 {Math.min(pageIndex + 1, pageCount)}/{pageCount} 页 ·{' '}
              </>
            )}
            {chapter} / {total || '?'} · 总进度 {progressPercent}%
          </span>
          <div className="reader-progress__track">
            <i style={{ width: `${progressPercent}%` }} />
          </div>
          <span>{currentTitle}</span>
        </div>
        <button
          type="button"
          className="icon-btn"
          aria-label="下一章"
          disabled={!total || chapter >= total || loadingChapter}
          onClick={() => goChapter(chapter + 1)}
        >
          <ChevronRight size={24} />
        </button>
      </footer>

      {tocOpen && (
        <div className="reader-sheet" role="dialog" aria-modal="true" aria-label="目录">
          <header className="reader-sheet__head">
            <div>
              <h2>目录</h2>
              <p>
                {total} 章 · 当前第 {chapter} 章
              </p>
            </div>
            <button type="button" className="icon-btn" aria-label="关闭目录" onClick={() => setTocOpen(false)}>
              <X size={22} />
            </button>
          </header>
          <div className="search-row search-row--compact">
            <List size={16} />
            <input
              type="search"
              placeholder="搜索章节"
              value={tocQuery}
              onChange={(event) => setTocQuery(event.target.value)}
            />
          </div>
          <div className="toc-list">
            {tocItems.length === 0 ? (
              <p className="muted toc-empty">没有匹配的章节</p>
            ) : (
              tocItems.map((item) => {
                const fraction = normalizeFraction(liveChapterMap[String(item.idx)] ?? 0);
                return (
                  <button
                    type="button"
                    key={`${item.idx}-${item.title}`}
                    className={`toc-row${item.idx === chapter ? ' is-current' : ''}`}
                    onClick={() => goChapter(item.idx)}
                  >
                    <span>
                      {item.volume ? `${item.volume} · ` : ''}
                      {item.title || `第 ${item.idx} 章`}
                    </span>
                    {fraction > 0 && (
                      <span className={`toc-row__pct${fraction >= 1 ? ' is-done' : ''}`}>
                        {fraction >= 1 ? '已读' : `${Math.round(fraction * 100)}%`}
                      </span>
                    )}
                    <em>{item.idx}</em>
                  </button>
                );
              })
            )}
          </div>
        </div>
      )}

      {marksOpen && (
        <div className="reader-sheet" role="dialog" aria-modal="true" aria-label="书签">
          <header className="reader-sheet__head">
            <div>
              <h2>书签</h2>
              <p>
                {marks.length} 条 · 在线阅读会自动同步到电脑
              </p>
            </div>
            <button
              type="button"
              className="icon-btn"
              aria-label="关闭书签"
              onClick={() => setMarksOpen(false)}
            >
              <X size={22} />
            </button>
          </header>
          <div className="bookmark-sheet__actions">
            <button
              type="button"
              className="btn btn--primary btn--block"
              onClick={() => void toggleCurrentMark()}
            >
              <Bookmark size={16} fill={currentMarked ? 'currentColor' : 'none'} />
              {currentMarked ? '取消当前书签' : '收藏当前阅读位置'}
            </button>
          </div>
          <div className="toc-list bookmark-list">
            {marks.length === 0 ? (
              <p className="muted toc-empty">还没有书签，点上面的按钮收藏当前位置</p>
            ) : (
              marks.map((item) => (
                <div key={item.ch} className="bookmark-row">
                  <button
                    type="button"
                    className="bookmark-row__main"
                    onClick={() => jumpToMark(item)}
                  >
                    <span className="bookmark-row__title">
                      {item.name || item.chapter || `第 ${item.ch} 章`}
                    </span>
                    <em>
                      第 {item.ch} 章 · {Math.round(item.scroll * 100)}%
                    </em>
                  </button>
                  <button
                    type="button"
                    className="icon-btn bookmark-row__act"
                    aria-label="重命名书签"
                    onClick={() => {
                      setRenameCh(item.ch);
                      setRenameName(item.name || '');
                    }}
                  >
                    <Pencil size={16} />
                  </button>
                  <button
                    type="button"
                    className="icon-btn bookmark-row__act"
                    aria-label="删除书签"
                    onClick={() => void deleteBookmark(item.ch)}
                  >
                    <Trash2 size={16} />
                  </button>
                </div>
              ))
            )}
          </div>
          {renameCh > 0 && (
            <div className="bookmark-rename">
              <input
                className="input"
                value={renameName}
                onChange={(event) => setRenameName(event.target.value)}
                placeholder="给书签起个名字，留空显示章节名"
                maxLength={80}
                autoFocus
                onKeyDown={(event) => {
                  if (event.key === 'Enter') {
                    event.preventDefault();
                    void saveBookmarkName();
                  }
                }}
              />
              <button type="button" className="btn btn--primary btn--sm" onClick={() => void saveBookmarkName()}>
                保存
              </button>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setRenameCh(0)}>
                取消
              </button>
            </div>
          )}
        </div>
      )}

      {settingsOpen && (
        <div className="sheet-backdrop" onClick={() => setSettingsOpen(false)}>
          <div
            className="reader-settings"
            role="dialog"
            aria-modal="true"
            aria-label="阅读设置"
            onClick={(event) => event.stopPropagation()}
          >
            <header className="reader-sheet__head">
              <div>
                <h2>阅读设置</h2>
                <p>偏好会自动保存</p>
              </div>
              <button type="button" className="icon-btn" aria-label="关闭设置" onClick={() => setSettingsOpen(false)}>
                <X size={22} />
              </button>
            </header>

            <div className="setting-row">
              <span>字号</span>
              <div className="stepper">
                <button
                  type="button"
                  aria-label="减小字号"
                  disabled={prefs.fontSize <= 14}
                  onClick={() => updatePrefs({ fontSize: prefs.fontSize - 1 })}
                >
                  <Minus size={16} />
                </button>
                <b>{prefs.fontSize}</b>
                <button
                  type="button"
                  aria-label="增大字号"
                  disabled={prefs.fontSize >= 28}
                  onClick={() => updatePrefs({ fontSize: prefs.fontSize + 1 })}
                >
                  <Plus size={16} />
                </button>
              </div>
            </div>

            <div className="setting-row">
              <span>行距</span>
              <div className="stepper">
                <button
                  type="button"
                  aria-label="减小行距"
                  disabled={prefs.lineHeight <= 1.4}
                  onClick={() => updatePrefs({ lineHeight: Math.round((prefs.lineHeight - 0.1) * 10) / 10 })}
                >
                  <Minus size={16} />
                </button>
                <b>{prefs.lineHeight.toFixed(1)}</b>
                <button
                  type="button"
                  aria-label="增大行距"
                  disabled={prefs.lineHeight >= 2.4}
                  onClick={() => updatePrefs({ lineHeight: Math.round((prefs.lineHeight + 0.1) * 10) / 10 })}
                >
                  <Plus size={16} />
                </button>
              </div>
            </div>

            <div className="setting-row">
              <span>翻页方式</span>
              <div className="segmented segmented--small">
                <button
                  type="button"
                  className={prefs.mode === 'scroll' ? 'is-active' : ''}
                  onClick={() => updatePrefs({ mode: 'scroll' })}
                >
                  滑动
                </button>
                <button
                  type="button"
                  className={prefs.mode === 'page' ? 'is-active' : ''}
                  onClick={() => updatePrefs({ mode: 'page' })}
                >
                  翻页
                </button>
              </div>
            </div>

            <div className={`setting-row${paged ? '' : ' is-muted'}`}>
              <span className="setting-label">
                翻页动画
                <small>{paged ? '翻书=整页绕书脊翻过去' : '仅翻页模式可用'}</small>
              </span>
              <div className="segmented segmented--small">
                {([
                  { id: 'slide', label: '平移' },
                  { id: 'flip', label: '翻书' },
                  { id: 'none', label: '无' },
                ] as { id: PageAnim; label: string }[]).map((item) => (
                  <button
                    key={item.id}
                    type="button"
                    disabled={!paged}
                    className={prefs.pageAnim === item.id ? 'is-active' : ''}
                    onClick={() => updatePrefs({ pageAnim: item.id })}
                  >
                    {item.label}
                  </button>
                ))}
              </div>
            </div>

            <div className={`setting-row${paged ? '' : ' is-muted'}`}>
              <span className="setting-label">
                音量键翻页
                <small>{paged ? '音量下=下一页，音量上=上一页' : '仅翻页模式可用'}</small>
              </span>
              <button
                type="button"
                role="switch"
                aria-checked={prefs.volumeTurn && paged}
                aria-label="音量键翻页"
                disabled={!paged}
                className={`switch${prefs.volumeTurn && paged ? ' is-on' : ''}`}
                onClick={() => updatePrefs({ volumeTurn: !prefs.volumeTurn })}
              >
                <i />
              </button>
            </div>
            {!IS_NATIVE && <p className="setting-hint">音量键翻页只在手机 App 内生效；网页版可用键盘左右键。</p>}

            <div className="setting-row setting-row--column">
              <span>纸张</span>
              <div className="theme-swatches">
                {THEMES.map((theme) => (
                  <button
                    key={theme.id}
                    type="button"
                    className={`theme-swatch${prefs.theme === theme.id ? ' is-active' : ''}`}
                    onClick={() => updatePrefs({ theme: theme.id, themePinned: true })}
                  >
                    <i style={{ background: theme.color }} />
                    <span>{theme.label}</span>
                  </button>
                ))}
              </div>
            </div>

            <div className="setting-row setting-row--column">
              <span>阅读背景</span>
              <div className="reader-bg">
                <div
                  className={`reader-bg__preview${prefs.background ? ' has-image' : ''}`}
                  style={
                    prefs.background
                      ? { backgroundImage: `url("${prefs.background}")` }
                      : undefined
                  }
                >
                  {!prefs.background && <span>跟随纸张主题</span>}
                </div>
                <div className="reader-bg__actions">
                  <button
                    type="button"
                    className="reader-file-btn"
                    onClick={() => bgInputRef.current?.click()}
                  >
                    <ImagePlus size={14} />
                    {prefs.background ? '更换图片' : '导入图片'}
                  </button>
                  {prefs.background && (
                    <button
                      type="button"
                      className="reader-file-btn"
                      onClick={() => updatePrefs({ background: '' })}
                    >
                      <RotateCcw size={14} />
                      恢复默认
                    </button>
                  )}
                </div>
                <input
                  ref={bgInputRef}
                  type="file"
                  accept="image/*"
                  hidden
                  onChange={(event) => void handlePickBackground(event)}
                />
              </div>
              {bgError && <p className="setting-hint setting-hint--error">{bgError}</p>}
            </div>

            <div className="setting-row">
              <span>字体</span>
              <div className="segmented segmented--small">
                <button
                  type="button"
                  className={prefs.family === 'serif' ? 'is-active' : ''}
                  onClick={() => updatePrefs({ family: 'serif' })}
                >
                  宋体
                </button>
                <button
                  type="button"
                  className={prefs.family === 'sans' ? 'is-active' : ''}
                  onClick={() => updatePrefs({ family: 'sans' })}
                >
                  黑体
                </button>
              </div>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
