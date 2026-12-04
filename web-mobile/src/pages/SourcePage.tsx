import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from 'react';
import { Navigate, useNavigate } from 'react-router-dom';
import {
  ArrowLeft,
  BookOpen,
  ChevronRight,
  CircleAlert,
  Download,
  Loader2,
  Search,
  X,
} from 'lucide-react';
import {
  BACKGROUND_DOWNLOAD_AVAILABLE,
  downloadInBackground,
} from '../lib/background-download';
import { isDevOptionsEnabled } from '../lib/dev-options';
import { formatSize } from '../lib/format';
import { IS_NATIVE } from '../lib/native';
import SkeletonList from '../components/SkeletonList';
import { importLocalFile } from '../lib/offline/localImport';
import { announceLibraryChange, useLocalLibrary } from '../lib/offline/useLibrary';
import {
  fetchCatalog,
  fetchEpubFile,
  opdsBaseHost,
  opdsFeeds,
  opdsSearchUrl,
  OPDS_UA,
  type OpdsEntry,
} from '../lib/opds';

type DownloadPhase = 'downloading' | 'done' | 'error';

interface DownloadState {
  phase: DownloadPhase;
  received: number;
  total: number;
  error?: string;
}

function entryKey(entry: OpdsEntry): string {
  return entry.id || entry.epub;
}

function safeFileName(title: string): string {
  const cleaned = title
    .replace(/[\\/:*?"<>|]/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
    .slice(0, 80);
  return `${cleaned || 'novel'}.epub`;
}

function shelfIdOf(entry: OpdsEntry): string {
  return `novel:${safeFileName(entry.title)}`;
}

export default function SourcePage() {
  const navigate = useNavigate();
  const allowed = isDevOptionsEnabled();
  const library = useLocalLibrary();
  const [feedKey, setFeedKey] = useState(() => opdsFeeds()[0].key);
  const feeds = useMemo(() => opdsFeeds(), []);
  const sourceHost = useMemo(() => opdsBaseHost(), []);
  const [entries, setEntries] = useState<OpdsEntry[]>([]);
  const [next, setNext] = useState('');
  const [loading, setLoading] = useState(true);
  const [loadingMore, setLoadingMore] = useState(false);
  const [error, setError] = useState('');
  const [query, setQuery] = useState('');
  const [activeSearch, setActiveSearch] = useState('');
  const [status, setStatus] = useState<Record<string, DownloadState>>({});
  const [active, setActive] = useState<OpdsEntry | null>(null);
  const [closing, setClosing] = useState(false);
  const [readingKey, setReadingKey] = useState('');
  const [readError, setReadError] = useState('');
  const requestSeq = useRef(0);
  const closeTimer = useRef(0);

  useEffect(() => () => window.clearTimeout(closeTimer.current), []);

  const currentUrl = useMemo(() => {
    if (activeSearch) return opdsSearchUrl(activeSearch);
    return (feeds.find((feed) => feed.key === feedKey) || feeds[0]).url;
  }, [activeSearch, feedKey, feeds]);

  const shelfIds = useMemo(
    () => new Set(library.books.map((book) => book.id)),
    [library.books],
  );

  const load = useCallback(async (url: string, append = false) => {
    const seq = ++requestSeq.current;
    if (append) {
      setLoadingMore(true);
    } else {
      setLoading(true);
      setEntries([]);
      setNext('');
    }
    setError('');
    try {
      const catalog = await fetchCatalog(url);
      if (seq !== requestSeq.current) return;
      setEntries((prev) => (append ? [...prev, ...catalog.entries] : catalog.entries));
      setNext(catalog.next);
    } catch (cause) {
      if (seq !== requestSeq.current) return;
      setError(cause instanceof Error ? cause.message : '目录加载失败');
    } finally {
      if (seq === requestSeq.current) {
        setLoading(false);
        setLoadingMore(false);
      }
    }
  }, []);

  useEffect(() => {
    if (!allowed) return;
    if (!IS_NATIVE) {
      // 浏览器预览没有跨域豁免，不发起必然失败的请求
      setLoading(false);
      return;
    }
    void load(currentUrl);
  }, [allowed, currentUrl, load]);

  if (!allowed) return <Navigate to="/home" replace />;

  const submitSearch = (event: FormEvent) => {
    event.preventDefault();
    setActiveSearch(query.trim());
  };

  const openDetail = (entry: OpdsEntry) => {
    window.clearTimeout(closeTimer.current);
    setClosing(false);
    setReadError('');
    setActive(entry);
  };

  /** 先播完退场动画再卸载，避免浮层瞬间消失 */
  const closeSheet = useCallback(() => {
    setClosing(true);
    window.clearTimeout(closeTimer.current);
    closeTimer.current = window.setTimeout(() => {
      setActive(null);
      setClosing(false);
      setReadError('');
    }, 170);
  }, []);

  // 浮层打开时：锁背景滚动，返回键/Esc 先关浮层
  useEffect(() => {
    if (!active) return;
    const previous = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') closeSheet();
    };
    const onBack = (event: Event) => {
      event.preventDefault();
      closeSheet();
    };
    window.addEventListener('keydown', onKey);
    window.addEventListener('nc-native-back', onBack);
    return () => {
      document.body.style.overflow = previous;
      window.removeEventListener('keydown', onKey);
      window.removeEventListener('nc-native-back', onBack);
    };
  }, [active, closeSheet]);

  const startDownload = async (entry: OpdsEntry) => {
    const key = entryKey(entry);
    const current = status[key];
    if (current && current.phase !== 'error') return;
    setStatus((prev) => ({ ...prev, [key]: { phase: 'downloading', received: 0, total: 0 } }));
    try {
      const fileName = safeFileName(entry.title);
      const { blob } = await downloadInBackground(
        {
          url: entry.epub,
          fileName,
          title: entry.title,
          headers: { 'User-Agent': OPDS_UA, Accept: 'application/epub+zip' },
        },
        (progress) => {
          setStatus((prev) => ({
            ...prev,
            [key]: { phase: 'downloading', received: progress.received, total: progress.total },
          }));
        },
      );
      const file = new File([blob], fileName, { type: 'application/epub+zip' });
      await importLocalFile(file, { title: entry.title, description: entry.summary });
      announceLibraryChange();
      setStatus((prev) => ({
        ...prev,
        [key]: { phase: 'done', received: blob.size, total: blob.size },
      }));
    } catch (cause) {
      setStatus((prev) => ({
        ...prev,
        [key]: {
          phase: 'error',
          received: 0,
          total: 0,
          error: cause instanceof Error ? cause.message : '下载失败',
        },
      }));
    }
  };

  const startReadOnline = async (entry: OpdsEntry) => {
    const key = entryKey(entry);
    if (readingKey) return;
    setReadError('');
    setReadingKey(key);
    try {
      const fileName = safeFileName(entry.title);
      const file = await fetchEpubFile(entry.epub, fileName);
      const book = await importLocalFile(file, {
        online: true,
        title: entry.title,
        description: entry.summary,
      });
      announceLibraryChange();
      navigate(`/local/read/${encodeURIComponent(book.id)}`);
    } catch (cause) {
      setReadError(cause instanceof Error ? cause.message : '在线阅读打开失败');
      setReadingKey('');
    }
  };

  const activeKey = active ? entryKey(active) : '';
  const activeState = active ? status[activeKey] : undefined;
  const activeBook = active
    ? library.books.find((book) => book.id === shelfIdOf(active))
    : undefined;
  const activeDone = activeState?.phase === 'done' || Boolean(activeBook);

  return (
    <div className="opds-page">
      <header className="opds-head">
        <button
          type="button"
          className="icon-btn"
          aria-label="返回设置"
          onClick={() => navigate('/settings')}
        >
          <ArrowLeft size={22} />
        </button>
        <div>
          <h1>
            轻小说源<em className="opds-beta">Beta</em>
          </h1>
          <p>{sourceHost} · 在线阅读或下载后离线看</p>
        </div>
      </header>

      {!IS_NATIVE && (
        <div className="opds-note">
          <CircleAlert size={15} />
          开发者预览需在 App 内使用；浏览器预览受跨域限制，无法加载目录
        </div>
      )}

      <form className="search-row" onSubmit={submitSearch}>
        <Search size={17} />
        <input
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          placeholder="搜索轻小说书名"
          inputMode="search"
        />
        {activeSearch && (
          <button
            type="button"
            className="opds-clear"
            onClick={() => {
              setActiveSearch('');
              setQuery('');
            }}
          >
            清除
          </button>
        )}
      </form>

      {!activeSearch ? (
        <div className="segmented segmented--small">
          {feeds.map((feed) => (
            <button
              key={feed.key}
              type="button"
              className={feed.key === feedKey ? 'is-active' : undefined}
              onClick={() => setFeedKey(feed.key)}
            >
              {feed.label}
            </button>
          ))}
        </div>
      ) : (
        <p className="opds-result-hint">搜索「{activeSearch}」的结果</p>
      )}

      {loading && <SkeletonList rows={5} />}

      {!loading && error && (
        <div className="opds-error">
          <CircleAlert size={16} />
          <span>{error}</span>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() => void load(currentUrl)}
          >
            重试
          </button>
        </div>
      )}

      {!loading && !error && entries.length === 0 && IS_NATIVE && (
        <div className="opds-empty">没有找到可下载的书</div>
      )}

      <div className="opds-list">
        {entries.map((entry) => {
          const key = entryKey(entry);
          const state = status[key];
          const inShelf = shelfIds.has(shelfIdOf(entry));
          return (
            <button
              type="button"
              className="opds-item"
              key={key}
              onClick={() => openDetail(entry)}
            >
              <div className="opds-cover">
                <BookOpen size={22} />
                {entry.cover && (
                  <img
                    src={entry.cover}
                    alt=""
                    loading="lazy"
                    onError={(event) => {
                      event.currentTarget.style.display = 'none';
                    }}
                  />
                )}
              </div>
              <div className="opds-info">
                <h2>{entry.title}</h2>
                {entry.author && <p className="opds-author">{entry.author}</p>}
                {entry.summary && <p className="opds-summary">{entry.summary}</p>}
                <div className="opds-actions">
                  {state?.phase === 'downloading' ? (
                    <span className="opds-progress">
                      <Loader2 size={13} className="spin" />
                      {state.total > 0
                        ? `${Math.min(100, Math.round((state.received * 100) / state.total))}%`
                        : formatSize(state.received)}
                    </span>
                  ) : state?.phase === 'error' ? (
                    <span className="opds-error-text">下载失败，点开重试</span>
                  ) : inShelf || state?.phase === 'done' ? (
                    <span className="opds-chip">已加入书架</span>
                  ) : (
                    <span className="opds-chip opds-chip--muted">EPUB</span>
                  )}
                </div>
              </div>
              <ChevronRight size={18} className="opds-chevron" />
            </button>
          );
        })}
      </div>

      {next && !loading && !error && (
        <button
          type="button"
          className="btn btn--ghost opds-more"
          disabled={loadingMore}
          onClick={() => void load(next, true)}
        >
          {loadingMore ? '加载中…' : '加载更多'}
        </button>
      )}

      <p className="opds-footnote">内容来自第三方 OPDS 源，仅供个人学习与技术研究</p>

      {active && (
        <div
          className={`opds-sheet-backdrop${closing ? ' is-closing' : ''}`}
          role="presentation"
          onClick={closeSheet}
        >
          <div
            className={`opds-sheet${closing ? ' is-closing' : ''}`}
            role="dialog"
            aria-modal="true"
            aria-label={active.title}
            onClick={(event) => event.stopPropagation()}
          >
            <header className="opds-sheet__head">
              <div className="opds-sheet__cover">
                {active.cover ? (
                  <img
                    src={active.cover}
                    alt=""
                    onError={(event) => {
                      event.currentTarget.style.display = 'none';
                    }}
                  />
                ) : (
                  <BookOpen size={26} />
                )}
              </div>
              <div className="opds-sheet__meta">
                <h2>{active.title}</h2>
                {active.author && <p className="opds-author">{active.author}</p>}
                {active.updated && <p className="opds-updated">更新于 {active.updated}</p>}
              </div>
              <button
                type="button"
                className="icon-btn"
                aria-label="关闭"
                onClick={closeSheet}
              >
                <X size={20} />
              </button>
            </header>

            {active.summary && <p className="opds-sheet__desc">{active.summary}</p>}
            {readError && <p className="opds-sheet__error">{readError}</p>}

            <div className="opds-sheet__actions">
              {activeDone ? (
                <button
                  type="button"
                  className="btn btn--ghost"
                  onClick={() =>
                    navigate(`/local/read/${encodeURIComponent(activeBook?.id || shelfIdOf(active))}`)
                  }
                >
                  <BookOpen size={15} />
                  打开阅读
                </button>
              ) : (
                <button
                  type="button"
                  className="btn btn--ghost"
                  disabled={!IS_NATIVE || Boolean(readingKey)}
                  onClick={() => void startReadOnline(active)}
                >
                  {readingKey === activeKey ? (
                    <Loader2 size={15} className="spin" />
                  ) : (
                    <BookOpen size={15} />
                  )}
                  {readingKey === activeKey ? '正在打开…' : '在线阅读'}
                </button>
              )}
              {activeDone ? (
                <button type="button" className="btn btn--primary" onClick={() => navigate('/shelf')}>
                  <Download size={15} />
                  已加入书架
                </button>
              ) : activeState?.phase === 'downloading' ? (
                <span className="opds-progress opds-sheet__busy">
                  <Loader2 size={14} className="spin" />
                  {activeState.total > 0
                    ? `${Math.min(100, Math.round((activeState.received * 100) / activeState.total))}%`
                    : formatSize(activeState.received)}
                </span>
              ) : (
                <button
                  type="button"
                  className="btn btn--primary"
                  disabled={!IS_NATIVE || !BACKGROUND_DOWNLOAD_AVAILABLE}
                  onClick={() => void startDownload(active)}
                >
                  <Download size={15} />
                  {activeState?.phase === 'error' ? '重试下载' : '下载 EPUB'}
                </button>
              )}
            </div>

            <p className="opds-sheet__note">
              内容与封面来自第三方 OPDS 源（wol.moe），仅供个人学习与技术研究
            </p>
          </div>
        </div>
      )}
    </div>
  );
}