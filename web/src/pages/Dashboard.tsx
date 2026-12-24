import { useEffect, useState, type FormEvent } from 'react';
import {
  ArrowRight,
  Bookmark,
  BookOpen,
  Download,
  FolderSearch,
  Library,
  ListTodo,
  Plus,
  RefreshCw,
  Search,
  Sparkles,
} from 'lucide-react';
import { Link, useNavigate } from 'react-router-dom';
import { apiGet, apiPost, coverSrc } from '../lib/api';
import { useToast } from '../lib/toast';
import type {
  BookmarkRow,
  DiscoverItem,
  DiscoverState,
  ShelfEntry,
  Source,
  SourceCandidate,
  SourceSyncStatus,
  Task,
} from '../lib/types';
import { greeting, pct, relativeTime, taskKindLabel, taskStateMeta } from '../lib/format';

interface DashData {
  shelf: ShelfEntry[];
  tasks: Task[];
  sources: Source[];
  comics: number;
}

const EMPTY: DashData = { shelf: [], tasks: [], sources: [], comics: 0 };

function newCount(book: ShelfEntry) {
  return Math.max(0, (book.checked_chapters ?? 0) - (book.local_chapters ?? book.have ?? 0));
}

function readerHref(mark: BookmarkRow) {
  const key = mark.key || '';
  const mode = mark.mode || (key.startsWith('http') ? 'online' : key.endsWith('.epub') ? 'epub' : 'file');
  const params = new URLSearchParams();
  params.set(mode === 'epub' ? 'epub' : mode === 'online' ? 'url' : 'file', key);
  if (mark.book) params.set('title', mark.book);
  if (mark.ch) params.set('ch', String(mark.ch));
  if (mark.scroll) params.set('scroll', String(mark.scroll));
  return `/read?${params.toString()}`;
}

function BookCard({ book }: { book: ShelfEntry }) {
  const [broken, setBroken] = useState(false);
  const cover = coverSrc(book.cover);

  return (
    <div className="book-card">
      <div className="book-card__cover">
        {cover && !broken ? (
          <img src={cover} alt="" loading="lazy" onError={() => setBroken(true)} />
        ) : (
          (book.title || '书').slice(0, 1)
        )}
      </div>
      <div className="book-card__body">
        <div className="book-card__title" title={book.title}>
          {book.title}
        </div>
        <div className="book-card__meta">
          {book.author || book.source || '未知来源'}
          {book.local_chapters ? ` · ${book.local_chapters} 章` : ''}
        </div>
      </div>
    </div>
  );
}

function DiscoverCard({
  item,
  onAdd,
  added,
}: {
  item: DiscoverItem;
  onAdd: () => void;
  added: boolean;
}) {
  const [broken, setBroken] = useState(false);
  const cover = coverSrc(item.cover);
  return (
    <div className="discover-card">
      <div className="discover-card__cover">
        {cover && !broken ? (
          <img src={cover} alt="" loading="lazy" onError={() => setBroken(true)} />
        ) : (
          (item.title || '书').slice(0, 1)
        )}
      </div>
      <div className="discover-card__body">
        <div className="discover-card__title" title={item.title}>
          {item.title}
        </div>
        <div className="discover-card__meta">{item.source || '未知书源'}</div>
        <div className="discover-card__actions">
          <button type="button" className="btn btn--ghost btn--sm" onClick={onAdd} disabled={added}>
            {added ? '已加入' : '加入书架'}
          </button>
          <Link className="btn btn--ghost btn--sm" to={`/search?q=${encodeURIComponent(item.title)}`}>
            搜同款
          </Link>
        </div>
      </div>
    </div>
  );
}

export function Dashboard() {
  const navigate = useNavigate();
  const { toast } = useToast();
  const [data, setData] = useState<DashData>(EMPTY);
  const [loading, setLoading] = useState(true);
  const [keyword, setKeyword] = useState('');
  const [discover, setDiscover] = useState<DiscoverState | null>(null);
  const [marks, setMarks] = useState<BookmarkRow[]>([]);
  const [adding, setAdding] = useState<Record<string, boolean>>({});
  const [checking, setChecking] = useState(false);
  const [checkMsg, setCheckMsg] = useState('');
  const [expanding, setExpanding] = useState(false);
  const [expandMsg, setExpandMsg] = useState('');

  useEffect(() => {
    let alive = true;

    const load = async () => {
      const [shelf, tasks, sources, comics, discovered, saved] = await Promise.allSettled([
        apiGet<{ shelf: ShelfEntry[] }>('/api/shelf'),
        apiGet<{ tasks: Task[] }>('/api/tasks_all'),
        apiGet<{ sources: Source[] }>('/api/sources'),
        apiGet<{ shelf?: unknown[] }>('/api/comic_shelf'),
        apiGet<DiscoverState>('/api/discover'),
        apiGet<{ marks: BookmarkRow[] }>('/api/bookmarks_all', { limit: 8 }),
      ]);
      if (!alive) return;
      setData({
        shelf: shelf.status === 'fulfilled' ? shelf.value.shelf ?? [] : [],
        tasks: tasks.status === 'fulfilled' ? tasks.value.tasks ?? [] : [],
        sources: sources.status === 'fulfilled' ? sources.value.sources ?? [] : [],
        comics: comics.status === 'fulfilled' ? (comics.value.shelf?.length ?? 0) : 0,
      });
      if (discovered.status === 'fulfilled') setDiscover(discovered.value);
      if (saved.status === 'fulfilled') setMarks(saved.value.marks ?? []);
      setLoading(false);
    };

    void load();
    const timer = window.setInterval(load, 15000);
    return () => {
      alive = false;
      window.clearInterval(timer);
    };
  }, []);

  // 新书发现抓取中时加快轮询
  useEffect(() => {
    if (!discover?.running) return;
    let alive = true;
    const timer = window.setInterval(async () => {
      try {
        const next = await apiGet<DiscoverState>('/api/discover');
        if (alive) setDiscover(next);
      } catch {
        /* 忽略单次失败 */
      }
    }, 2500);
    return () => {
      alive = false;
      window.clearInterval(timer);
    };
  }, [discover?.running]);

  const activeTasks = data.tasks.filter((task) =>
    ['running', 'downloading', 'paused'].includes(task.state),
  );
  const enabledSources = data.sources.filter((source) => source.enabled !== false);
  const recentTasks = [...data.tasks]
    .sort((a, b) => (b.added ?? 0) - (a.added ?? 0))
    .slice(0, 5);
  const recentBooks = data.shelf.slice(0, 6);
  const updatedBooks = data.shelf
    .filter((book) => newCount(book) > 0 || book.last_check)
    .sort(
      (a, b) =>
        newCount(b) - newCount(a) ||
        (b.last_check ?? 0) - (a.last_check ?? 0),
    )
    .slice(0, 6);

  const submit = (event: FormEvent) => {
    event.preventDefault();
    const value = keyword.trim();
    if (!value) return;
    navigate(`/search?q=${encodeURIComponent(value)}`);
  };

  const checkUpdates = async () => {
    if (checking) return;
    const targets = data.shelf.filter((book) => book.url && !book.url.startsWith('file'));
    if (!targets.length) {
      toast('书架里还没有可检查更新的网络书', 'error');
      return;
    }
    setChecking(true);
    let fresh = 0;
    let done = 0;
    for (const book of targets) {
      setCheckMsg(`检查中 ${done + 1}/${targets.length}：${book.title}`);
      try {
        const result = await apiPost<{ total: number; have: number; new: number }>(
          '/api/shelf/refresh',
          { url: book.url },
        );
        if (result.new > 0) fresh += 1;
        setData((prev) => ({
          ...prev,
          shelf: prev.shelf.map((item) =>
            item.url === book.url
              ? {
                  ...item,
                  checked_chapters: result.total,
                  have: result.have,
                  last_check: Date.now() / 1000,
                }
              : item,
          ),
        }));
      } catch {
        /* 单本失败继续 */
      }
      done += 1;
    }
    setChecking(false);
    setCheckMsg('');
    toast(fresh > 0 ? `发现 ${fresh} 本书有更新` : '全部已是最新', 'success');
  };

  const refreshDiscover = async () => {
    try {
      const next = await apiGet<DiscoverState>('/api/discover', { refresh: 1 });
      setDiscover(next);
    } catch (cause) {
      toast(cause instanceof Error ? cause.message : '刷新失败', 'error');
    }
  };

  const addDiscover = async (item: DiscoverItem) => {
    const key = `${item.url}|${item.source}`;
    setAdding((prev) => ({ ...prev, [key]: true }));
    try {
      await apiPost('/api/shelf', {
        title: item.title,
        url: item.url,
        source: item.source,
        cover: item.cover ?? '',
      });
      toast(`已加入书架：${item.title}`, 'success');
    } catch (cause) {
      toast(cause instanceof Error ? cause.message : '加入失败', 'error');
      setAdding((prev) => ({ ...prev, [key]: false }));
    }
  };

  const expandSources = async () => {
    if (expanding) return;
    setExpanding(true);
    setExpandMsg('正在同步社区书源仓库…');
    try {
      await apiPost('/api/source_sync', { limit: 80, min_content: 100 });
      for (let i = 0; i < 120; i += 1) {
        await new Promise((resolve) => window.setTimeout(resolve, 2000));
        const state = await apiGet<SourceSyncStatus>('/api/sync_status');
        setExpandMsg(`同步中… ${state.processed ?? 0}/${state.total ?? '?'}（可用 ${state.ok ?? 0}）`);
        if (state.running === false) break;
      }
      const pool = await apiGet<{ candidates: SourceCandidate[] }>('/api/source_candidates');
      const names = (pool.candidates ?? [])
        .filter((item) => item.status === '新' || item.status === 'new')
        .slice(0, 30)
        .map((item) => item.name);
      if (!names.length) {
        setExpandMsg('同步完成，暂未发现新的可用书源');
        return;
      }
      const result = await apiPost<{ imported?: string[] }>('/api/source_candidates_import', {
        names,
      });
      const count = result.imported?.length ?? 0;
      setExpandMsg(count ? `已新增 ${count} 个书源` : '没有新增书源');
      if (count) {
        toast(`已新增 ${count} 个书源`, 'success');
        const next = await apiGet<{ sources: Source[] }>('/api/sources');
        setData((prev) => ({ ...prev, sources: next.sources ?? [] }));
      }
    } catch (cause) {
      setExpandMsg(cause instanceof Error ? cause.message : '同步失败');
    } finally {
      setExpanding(false);
    }
  };

  return (
    <div className="page">
      <section className="hero">
        <div className="hero__eyebrow">NovelCrawler · 多源聚合</div>
        <h1 className="hero__title">
          {greeting()}，今天想读点什么？
        </h1>
        <p className="hero__desc">
          一次搜索覆盖全部书源，支持 EPUB / PDF 下载、书架追更与漫画打包。
        </p>
        <form className="hero__search" onSubmit={submit}>
          <input
            className="input"
            value={keyword}
            onChange={(event) => setKeyword(event.target.value)}
            placeholder="输入书名或作者，例如：三体"
            aria-label="搜索书名或作者"
          />
          <button type="submit" className="btn">
            <Search size={16} />
            开始搜索
          </button>
        </form>
      </section>

      <section className="stats" aria-label="数据概览">
        <div className="stat">
          <div className="stat__top">
            <span className="stat__icon">
              <Library size={14} />
            </span>
            书架藏书
          </div>
          <div className="stat__value">{loading ? '—' : data.shelf.length}</div>
          <div className="stat__hint">本小说已收藏</div>
        </div>
        <div className="stat">
          <div className="stat__top">
            <span className="stat__icon">
              <ListTodo size={14} />
            </span>
            活跃任务
          </div>
          <div className="stat__value">{loading ? '—' : activeTasks.length}</div>
          <div className="stat__hint">
            {activeTasks.length > 0 ? '下载 / 搜索进行中' : '当前队列空闲'}
          </div>
        </div>
        <div className="stat">
          <div className="stat__top">
            <span className="stat__icon">
              <FolderSearch size={14} />
            </span>
            可用书源
          </div>
          <div className="stat__value">{loading ? '—' : enabledSources.length}</div>
          <div className="stat__hint stat__hint--action">
            <button type="button" className="stat__action" onClick={() => void expandSources()} disabled={expanding}>
              <Sparkles size={12} />
              {expanding ? '同步中…' : '一键扩充书源'}
            </button>
          </div>
        </div>
        <div className="stat">
          <div className="stat__top">
            <span className="stat__icon">
              <BookOpen size={14} />
            </span>
            漫画收藏
          </div>
          <div className="stat__value">{loading ? '—' : data.comics}</div>
          <div className="stat__hint">部漫画已收藏</div>
        </div>
      </section>

      {expandMsg ? <div className="dash-tip">{expandMsg}</div> : null}

      <div className="dash-grid">
        <section className="card">
          <div className="card__head">
            <h2 className="card__title">最近任务</h2>
            <Link className="card__link" to="/tasks">
              全部任务
              <ArrowRight size={13} />
            </Link>
          </div>
          <div className="card__body">
            {loading ? (
              <div className="task-list">
                {[0, 1, 2].map((index) => (
                  <div key={index} className="task-row">
                    <div className="skeleton" style={{ width: 34, height: 34 }} />
                    <div>
                      <div className="skeleton" style={{ width: '42%', height: 12 }} />
                      <div
                        className="skeleton"
                        style={{ width: '64%', height: 10, marginTop: 7 }}
                      />
                    </div>
                    <div className="skeleton" style={{ width: 52, height: 20 }} />
                  </div>
                ))}
              </div>
            ) : recentTasks.length === 0 ? (
              <div className="empty">
                <div className="empty__icon">
                  <Download size={20} />
                </div>
                <div className="empty__title">还没有任务</div>
                <div className="empty__desc">搜索一本书并开始下载，进度会显示在这里。</div>
              </div>
            ) : (
              <div className="task-list">
                {recentTasks.map((task) => {
                  const state = taskStateMeta(task.state);
                  const progress = pct(task.done, task.total);
                  return (
                    <div key={task.id} className="task-row">
                      <div className="task-row__icon">
                        {task.kind === 'search' ? <Search size={15} /> : <Download size={15} />}
                      </div>
                      <div style={{ minWidth: 0 }}>
                        <div className="task-row__title" title={task.title}>
                          {task.title || '未命名任务'}
                        </div>
                        <div className="task-row__meta">
                          <span>{taskKindLabel(task.kind)}</span>
                          <span>·</span>
                          <span>{relativeTime(task.added)}</span>
                          {task.total ? (
                            <span>
                              · {task.done ?? 0}/{task.total}
                            </span>
                          ) : null}
                        </div>
                        {task.total ? (
                          <div className="task-bar">
                            <i style={{ width: `${progress}%` }} />
                          </div>
                        ) : null}
                      </div>
                      <span className={`badge ${state.tone}`}>{state.label}</span>
                    </div>
                  );
                })}
              </div>
            )}
          </div>
        </section>

        <section className="card">
          <div className="card__head">
            <h2 className="card__title">书架速览</h2>
            <Link className="card__link" to="/shelf">
              进入书架
              <ArrowRight size={13} />
            </Link>
          </div>
          <div className="card__body">
            {loading ? (
              <div className="book-grid">
                {[0, 1, 2, 3].map((index) => (
                  <div key={index} className="book-card">
                    <div className="skeleton" style={{ width: 46, height: 62 }} />
                    <div style={{ flex: 1 }}>
                      <div className="skeleton" style={{ width: '80%', height: 12 }} />
                      <div
                        className="skeleton"
                        style={{ width: '55%', height: 10, marginTop: 8 }}
                      />
                    </div>
                  </div>
                ))}
              </div>
            ) : recentBooks.length === 0 ? (
              <div className="empty">
                <div className="empty__icon">
                  <Plus size={20} />
                </div>
                <div className="empty__title">书架还是空的</div>
                <div className="empty__desc">搜索后点击「加入书架」，追更和阅读记录都会保留。</div>
              </div>
            ) : (
              <div className="book-grid">
                {recentBooks.map((book) => (
                  <BookCard key={`${book.url}-${book.source ?? ''}`} book={book} />
                ))}
              </div>
            )}
          </div>
        </section>
      </div>

      <div className="dash-extra">
        <section className="card">
          <div className="card__head">
            <h2 className="card__title">最近更新</h2>
            <button
              type="button"
              className="card__link card__link--btn"
              onClick={() => void checkUpdates()}
              disabled={checking}
            >
              <RefreshCw size={13} className={checking ? 'spin' : undefined} />
              {checking ? '检查中…' : '检查更新'}
            </button>
          </div>
          <div className="card__body">
            {checkMsg ? <div className="dash-tip dash-tip--inline">{checkMsg}</div> : null}
            {updatedBooks.length === 0 ? (
              <div className="empty empty--slim">
                <div className="empty__title">还没有追更记录</div>
                <div className="empty__desc">点击「检查更新」追踪书架里最近有新章节的小说。</div>
              </div>
            ) : (
              <div className="update-list">
                {updatedBooks.map((book) => {
                  const fresh = newCount(book);
                  return (
                    <Link key={`${book.url}-${book.source ?? ''}`} className="update-row" to="/shelf">
                      <div className="update-row__cover">
                        {book.cover ? (
                          <img src={coverSrc(book.cover)} alt="" loading="lazy" />
                        ) : (
                          (book.title || '书').slice(0, 1)
                        )}
                      </div>
                      <div className="update-row__body">
                        <div className="update-row__title" title={book.title}>
                          {book.title}
                        </div>
                        <div className="update-row__meta">
                          {book.source || '未知来源'}
                          {book.last_check ? ` · ${relativeTime(book.last_check)}检查` : ''}
                        </div>
                      </div>
                      <span className={`badge ${fresh > 0 ? 'primary' : ''}`}>
                        {fresh > 0 ? `更新 ${fresh} 章` : '无更新'}
                      </span>
                    </Link>
                  );
                })}
              </div>
            )}
          </div>
        </section>

        <section className="card">
          <div className="card__head">
            <h2 className="card__title">我的书签</h2>
            {marks.length > 0 ? (
              <span className="card__sub">最近 {marks.length} 条</span>
            ) : null}
          </div>
          <div className="card__body">
            {marks.length === 0 ? (
              <div className="empty empty--slim">
                <div className="empty__title">还没有书签</div>
                <div className="empty__desc">阅读时点击顶部书签按钮，会记录章节和精确位置。</div>
              </div>
            ) : (
              <div className="bookmark-list">
                {marks.map((mark) => (
                  <Link
                    key={`${mark.key}-${mark.ch}-${mark.ts ?? 0}`}
                    className="bookmark-row"
                    to={readerHref(mark)}
                  >
                    <Bookmark size={14} className="bookmark-row__icon" />
                    <div className="bookmark-row__body">
                      <div className="bookmark-row__title">
                        {mark.name || mark.chapter || `第 ${mark.ch} 章`}
                      </div>
                      <div className="bookmark-row__meta">
                        {mark.book || mark.key}
                        {mark.scroll ? ` · ${Math.round(mark.scroll * 100)}%` : ''}
                      </div>
                    </div>
                    <ArrowRight size={13} className="bookmark-row__go" />
                  </Link>
                ))}
              </div>
            )}
          </div>
        </section>

        <section className="card dash-discover">
          <div className="card__head">
            <h2 className="card__title">
              <Sparkles size={15} /> 新书发现
            </h2>
            <button type="button" className="card__link card__link--btn" onClick={() => void refreshDiscover()}>
              <RefreshCw size={13} className={discover?.running ? 'spin' : undefined} />
              {discover?.running ? '抓取中…' : '换一批'}
            </button>
          </div>
          <div className="card__body">
            {discover?.items?.length ? (
              <div className="discover-grid">
                {discover.items.slice(0, 12).map((item) => {
                  const key = `${item.url}|${item.source}`;
                  return (
                    <DiscoverCard
                      key={key}
                      item={item}
                      added={Boolean(adding[key])}
                      onAdd={() => void addDiscover(item)}
                    />
                  );
                })}
              </div>
            ) : (
              <div className="empty empty--slim">
                <div className="empty__title">
                  {discover?.running ? '正在从书源抓取新书…' : '暂无推荐'}
                </div>
                <div className="empty__desc">
                  抓取完成前可以先搜索书名，或稍后点击「换一批」。
                </div>
              </div>
            )}
          </div>
        </section>
      </div>
    </div>
  );
}
