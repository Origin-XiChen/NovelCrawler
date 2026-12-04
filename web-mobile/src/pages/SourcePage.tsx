import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from 'react';
import { Navigate, useNavigate } from 'react-router-dom';
import {
  ArrowLeft,
  BookOpen,
  CircleAlert,
  Download,
  Loader2,
  Search,
} from 'lucide-react';
import {
  BACKGROUND_DOWNLOAD_AVAILABLE,
  downloadInBackground,
} from '../lib/background-download';
import { isDevOptionsEnabled } from '../lib/dev-options';
import { formatSize } from '../lib/format';
import { IS_NATIVE } from '../lib/native';
import { importLocalFile } from '../lib/offline/localImport';
import {
  fetchCatalog,
  opdsSearchUrl,
  OPDS_FEEDS,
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

export default function SourcePage() {
  const navigate = useNavigate();
  const allowed = isDevOptionsEnabled();
  const [feedKey, setFeedKey] = useState(OPDS_FEEDS[0].key);
  const [entries, setEntries] = useState<OpdsEntry[]>([]);
  const [next, setNext] = useState('');
  const [loading, setLoading] = useState(true);
  const [loadingMore, setLoadingMore] = useState(false);
  const [error, setError] = useState('');
  const [query, setQuery] = useState('');
  const [activeSearch, setActiveSearch] = useState('');
  const [status, setStatus] = useState<Record<string, DownloadState>>({});
  const requestSeq = useRef(0);

  const currentUrl = useMemo(() => {
    if (activeSearch) return opdsSearchUrl(activeSearch);
    return (OPDS_FEEDS.find((feed) => feed.key === feedKey) || OPDS_FEEDS[0]).url;
  }, [activeSearch, feedKey]);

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
      await importLocalFile(file);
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
          <p>wol.moe · 下载后离线阅读</p>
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
          {OPDS_FEEDS.map((feed) => (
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

      {loading && (
        <div className="opds-loading">
          <Loader2 size={18} className="spin" />
          正在加载目录…
        </div>
      )}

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
          return (
            <article className="opds-item" key={key}>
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
                  ) : state?.phase === 'done' ? (
                    <button
                      type="button"
                      className="btn btn--ghost btn--sm"
                      onClick={() => navigate('/shelf')}
                    >
                      已加入书架
                    </button>
                  ) : (
                    <button
                      type="button"
                      className="btn btn--primary btn--sm"
                      disabled={!IS_NATIVE || !BACKGROUND_DOWNLOAD_AVAILABLE}
                      onClick={() => void startDownload(entry)}
                    >
                      <Download size={14} />
                      {state?.phase === 'error' ? '重试' : '下载 EPUB'}
                    </button>
                  )}
                  {state?.phase === 'error' && (
                    <span className="opds-error-text">{state.error}</span>
                  )}
                </div>
              </div>
            </article>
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
    </div>
  );
}
