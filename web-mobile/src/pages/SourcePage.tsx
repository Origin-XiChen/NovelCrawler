import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from 'react';
import { useNavigate } from 'react-router-dom';
import {
  ArrowLeft,
  BookOpen,
  ChevronRight,
  CircleAlert,
  Download,
  Globe,
  Loader2,
  Search,
  X,
} from 'lucide-react';
import {
  BACKGROUND_DOWNLOAD_AVAILABLE,
  downloadInBackground,
} from '../lib/background-download';
import { formatSize } from '../lib/format';
import { IS_NATIVE } from '../lib/native';
import SkeletonList from '../components/SkeletonList';
import { importLocalFile } from '../lib/offline/localImport';
import { announceLibraryChange, useLocalLibrary } from '../lib/offline/useLibrary';
import { ensureWenku8Job, useWenku8Jobs } from '../lib/wenku8Jobs';
import { wenku8BookId } from '../lib/wenku8';
import {
  describeOpdsError,
  fetchCatalog,
  fetchEpubFile,
  opdsBaseHost,
  opdsCoverUrl,
  opdsFeeds,
  opdsSearchUrl,
  OPDS_UA,
  fetchOpdsSources,
  saveOpdsSources,
  testOpdsSource,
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
  const library = useLocalLibrary();
  const jobs = useWenku8Jobs();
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
  const [sourceOpen, setSourceOpen] = useState(false);
  const [, setSourceActive] = useState('');
  const [draftSources, setDraftSources] = useState<string[]>([]);
  const [newSource, setNewSource] = useState('');
  const [sourceBusy, setSourceBusy] = useState('');
  const [sourceTest, setSourceTest] = useState<Record<string, string>>({});
  const [sourceError, setSourceError] = useState('');
  const requestSeq = useRef(0);
  const closeTimer = useRef(0);

  const openSources = async () => {
    setSourceOpen(true);
    setSourceError('');
    setSourceTest({});
    setNewSource('');
    try {
      const data = await fetchOpdsSources();
      setSourceActive(data.active);
      setDraftSources(data.bases);
    } catch (cause) {
      setSourceError(cause instanceof Error ? cause.message : '读取站点失败');
    }
  };

  const saveSources = async () => {
    setSourceBusy('save');
    setSourceError('');
    try {
      // 列表第一项就是主源，保存后优先用它
      const data = await saveOpdsSources(draftSources, draftSources[0]);
      setSourceActive(data.active);
      setDraftSources(data.bases);
      setSourceOpen(false);
      await load(currentUrl);
    } catch (cause) {
      setSourceError(cause instanceof Error ? cause.message : '保存失败');
    } finally {
      setSourceBusy('');
    }
  };

  const testSource = async (base: string) => {
    setSourceBusy(base);
    setSourceTest((prev) => ({ ...prev, [base]: '测试中…' }));
    try {
      const result = await testOpdsSource(base);
      setSourceTest((prev) => ({
        ...prev,
        [base]: result.ok
          ? `可用 · ${result.items ?? 0} 条 · ${result.ms ?? 0}ms`
          : `不可用：${result.error || '请求失败'}`,
      }));
    } catch (cause) {
      setSourceTest((prev) => ({
        ...prev,
        [base]: cause instanceof Error ? cause.message : '测试失败',
      }));
    } finally {
      setSourceBusy('');
    }
  };

  const addSource = () => {
    const value = newSource.trim().replace(/\/+$/, '');
    if (!value) return;
    if (!/^https?:\/\//i.test(value)) {
      setSourceError('地址要带 http:// 或 https://');
      return;
    }
    if (draftSources.includes(value)) {
      setSourceError('这个站点已经在列表里了');
      return;
    }
    setDraftSources((prev) => [...prev, value]);
    setNewSource('');
    setSourceError('');
  };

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
    if (!IS_NATIVE) {
      // 浏览器预览没有跨域豁免，不发起必然失败的请求
      setLoading(false);
      return;
    }
    void load(currentUrl);
  }, [currentUrl, load]);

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
      // 源站不可用：手机直接从文库镜像抓，抓完自动进书架
      try {
        const job = ensureWenku8Job({
          title: entry.title,
          epub: entry.epub,
          url: entry.href,
          summary: entry.summary,
        });
        navigate(
          `/grab/${job.bookId}?mode=download&title=${encodeURIComponent(entry.title)}&epub=${encodeURIComponent(entry.epub)}&url=${encodeURIComponent(entry.href)}`,
        );
      } catch (fallback) {
        setStatus((prev) => ({
          ...prev,
          [key]: {
            phase: 'error',
            received: 0,
            total: 0,
            error: describeOpdsError(fallback),
          },
        }));
      }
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
      // 源站不可用：手机直接从文库镜像抓，任务在全局跑，切页不中断
      try {
        const job = ensureWenku8Job({
          title: entry.title,
          epub: entry.epub,
          url: entry.href,
          summary: entry.summary,
        });
        navigate(
          `/grab/${job.bookId}?mode=read&title=${encodeURIComponent(entry.title)}&epub=${encodeURIComponent(entry.epub)}&url=${encodeURIComponent(entry.href)}`,
        );
      } catch (fallback) {
        setReadError(describeOpdsError(fallback));
      }
      setReadingKey('');
    }
  };


  const grabBookId = active ? wenku8BookId(active.epub || active.href) : null;
  const grabJob = grabBookId ? jobs.find((job) => job.bookId === grabBookId) : undefined;
  const activeKey = active ? entryKey(active) : '';
  const activeState = active ? status[activeKey] : undefined;
  const activeBook = active
    ? library.books.find((book) => book.id === shelfIdOf(active))
    : undefined;
  const activeDone = activeState?.phase === 'done' || Boolean(activeBook);

  // 手机直抓完成且详情还开着：直接进阅读器
  useEffect(() => {
    if (grabJob?.state !== 'done' || !grabJob.localId || !active) return;
    navigate(`/local/read/${encodeURIComponent(grabJob.localId)}`);
  }, [grabJob?.state, grabJob?.localId, active, navigate]);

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
          <h1>轻小说源</h1>
          <p>{sourceHost} · 在线阅读或下载后离线看</p>
        </div>
        <button
          type="button"
          className="icon-btn opds-head__action"
          aria-label="站点设置"
          onClick={() => void openSources()}
        >
          <Globe size={20} />
        </button>
      </header>

      {!IS_NATIVE && (
        <div className="opds-note">
          <CircleAlert size={15} />
          该功能需在 App 内使用；浏览器预览受跨域限制，无法加载目录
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
                    src={opdsCoverUrl(entry.cover)}
                    alt=""
                    loading="lazy"
                    onError={(event) => {
                      const img = event.currentTarget;
                      // 电脑离线时代理会失败，退回源站原图再试一次
                      if (img.dataset.direct !== '1') {
                        img.dataset.direct = '1';
                        img.src = entry.cover;
                        return;
                      }
                      img.style.display = 'none';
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
                    src={opdsCoverUrl(active.cover)}
                    alt=""
                    onError={(event) => {
                      const img = event.currentTarget;
                      if (img.dataset.direct !== '1') {
                        img.dataset.direct = '1';
                        img.src = active.cover;
                        return;
                      }
                      img.style.display = 'none';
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
            {grabJob?.state === 'running' && (
              <p className="opds-sheet__progress">
                <Loader2 size={14} className="spin" />
                手机直抓中
                {grabJob.total > 0 ? ` ${grabJob.done}/${grabJob.total} 章` : '，正在解析目录'}…
              </p>
            )}
            {grabJob?.state === 'error' && (
              <p className="opds-sheet__error">手机直抓失败：{grabJob.error}</p>
            )}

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

      {sourceOpen && (
        <div
          className="opds-sheet-backdrop"
          role="presentation"
          onClick={() => setSourceOpen(false)}
        >
          <div
            className="opds-sheet"
            role="dialog"
            aria-modal="true"
            aria-label="OPDS 站点队列"
            onClick={(event) => event.stopPropagation()}
          >
            <header className="opds-sheet__head">
              <div className="opds-sheet__meta">
                <h2>站点队列</h2>
                <p className="opds-author">按顺序尝试，第一个是主源；连不上会自动换下一个。</p>
              </div>
              <button
                type="button"
                className="icon-btn"
                aria-label="关闭"
                onClick={() => setSourceOpen(false)}
              >
                <X size={20} />
              </button>
            </header>

            <div className="opds-sources">
              {draftSources.map((base, index) => (
                <div className="opds-source" key={base}>
                  <div className="opds-source__main">
                    <b>{index === 0 ? '主源' : `子源 ${index}`}</b>
                    <span>{base}</span>
                    {sourceTest[base] && <em>{sourceTest[base]}</em>}
                  </div>
                  <div className="opds-source__actions">
                    <button
                      type="button"
                      className="text-btn"
                      disabled={sourceBusy === base}
                      onClick={() => void testSource(base)}
                    >
                      {sourceBusy === base ? '测试中…' : '测试'}
                    </button>
                    {draftSources.length > 1 && (
                      <button
                        type="button"
                        className="text-btn"
                        onClick={() =>
                          setDraftSources((prev) => prev.filter((item) => item !== base))
                        }
                      >
                        删除
                      </button>
                    )}
                  </div>
                </div>
              ))}
            </div>

            <div className="opds-source-add">
              <input
                className="input"
                value={newSource}
                onChange={(event) => setNewSource(event.target.value)}
                placeholder="https://镜像站/opds 根地址"
                inputMode="url"
              />
              <button type="button" className="btn btn--ghost" onClick={addSource}>
                添加
              </button>
            </div>

            {sourceError && <p className="opds-sheet__error">{sourceError}</p>}

            <div className="opds-sheet__actions">
              <button
                type="button"
                className="btn btn--primary"
                disabled={sourceBusy === 'save' || draftSources.length === 0}
                onClick={() => void saveSources()}
              >
                {sourceBusy === 'save' ? '保存中…' : '保存并生效'}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}