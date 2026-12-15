import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from 'react';
import { useSearchParams } from 'react-router-dom';
import { BookPlus, Check, Search as SearchIcon, XCircle } from 'lucide-react';
import { apiGet, apiPost, coverSrc } from '../lib/api';
import { useToast } from '../lib/toast';
import { Pagination } from '../components/Pagination';
import type { SearchBook, SearchProgress } from '../lib/types';

type AddedState = 'adding' | 'done';

const PAGE_SIZE = 12;

function normalizeKey(value: string): string {
  return (value || '')
    .toLowerCase()
    .replace(/[\s\u3000·•\-_:：,，.。!！?？'"“”‘’()（）\[\]【】《》<>]/g, '');
}

function bookKey(book: SearchBook): string {
  return `${book.url}|${book.source}`;
}

interface BookGroup {
  key: string;
  title: string;
  author?: string;
  books: SearchBook[];
}

/** 按书名归一化分组：同一本书在多个书源的结果折叠成一条，作者不同则拆开。 */
function groupBooks(books: SearchBook[]): BookGroup[] {
  const out: BookGroup[] = [];
  const byTitle = new Map<string, BookGroup[]>();
  for (const book of books) {
    const title = normalizeKey(book.title);
    const author = normalizeKey(book.author ?? '');
    const bucket = byTitle.get(title) ?? [];
    let group = bucket.find((item) => {
      if (!item.author || !author) return true;
      return normalizeKey(item.author) === author;
    });
    if (!group) {
      group = {
        key: author ? `${title}|${author}` : title || bookKey(book),
        title: book.title,
        author: book.author,
        books: [],
      };
      bucket.push(group);
      byTitle.set(title, bucket);
      out.push(group);
    }
    group.books.push(book);
    if (!group.author && book.author) group.author = book.author;
  }
  return out;
}

/** 默认优先带封面/简介的来源。 */
function preferredBook(books: SearchBook[]): SearchBook {
  return books.find((book) => book.cover) ?? books[0];
}

function ResultRow({
  group,
  selectedKey,
  state,
  onSelect,
  onAdd,
}: {
  group: BookGroup;
  selectedKey?: string;
  state?: AddedState;
  onSelect: (key: string) => void;
  onAdd: (book: SearchBook) => void;
}) {
  const [broken, setBroken] = useState(false);
  const chosen =
    group.books.find((book) => bookKey(book) === selectedKey) ?? preferredBook(group.books);
  const cover = coverSrc(chosen.cover);
  const multiple = group.books.length > 1;

  return (
    <div className="result-row">
      <div className="result-row__cover">
        {cover && !broken ? (
          <img src={cover} alt="" loading="lazy" onError={() => setBroken(true)} />
        ) : (
          (chosen.title || '书').slice(0, 1)
        )}
      </div>
      <div style={{ minWidth: 0 }}>
        <div className="result-row__title" title={chosen.title}>
          {chosen.title}
        </div>
        <div className="result-row__meta">
          {multiple ? (
            <>
              <span className="badge badge--primary">{group.books.length} 个来源</span>
              <select
                className="result-source-select"
                value={bookKey(chosen)}
                onChange={(event) => {
                  setBroken(false);
                  onSelect(event.target.value);
                }}
                aria-label={`选择《${chosen.title}》的书源`}
              >
                {group.books.map((book) => (
                  <option key={bookKey(book)} value={bookKey(book)}>
                    {book.source}
                    {book.author ? ` · ${book.author}` : ''}
                  </option>
                ))}
              </select>
            </>
          ) : (
            <span className="badge badge--primary">{chosen.source}</span>
          )}
          {chosen.author ? <span>{chosen.author}</span> : null}
        </div>
        {chosen.desc ? <div className="result-row__desc">{chosen.desc}</div> : null}
      </div>
      <button
        type="button"
        className={`btn btn--sm${state === 'done' ? ' btn--ghost' : ''}`}
        onClick={() => onAdd(chosen)}
        disabled={state === 'adding' || state === 'done'}
      >
        {state === 'done' ? <Check size={14} /> : <BookPlus size={14} />}
        {state === 'done' ? '已加入' : state === 'adding' ? '加入中…' : '加入书架'}
      </button>
    </div>
  );
}

export function SearchPage() {
  const [params, setParams] = useSearchParams();
  const q = params.get('q') ?? '';
  const [input, setInput] = useState(q);
  const [running, setRunning] = useState(false);
  const [progress, setProgress] = useState<SearchProgress | null>(null);
  const [books, setBooks] = useState<SearchBook[]>([]);
  const [error, setError] = useState('');
  const [added, setAdded] = useState<Record<string, AddedState>>({});
  const [choice, setChoice] = useState<Record<string, string>>({});
  const [page, setPage] = useState(1);
  const seq = useRef(0);
  const seen = useRef(new Set<string>());
  const lastQuery = useRef('');
  const { toast } = useToast();

  const run = useCallback(async (keyword: string) => {
    const id = ++seq.current;
    seen.current = new Set();
    setRunning(true);
    setError('');
    setBooks([]);
    setProgress(null);
    setAdded({});
    setChoice({});
    setPage(1);

    try {
      const { task_id: tid } = await apiGet<{ task_id: string }>('/api/search_async', { q: keyword });

      for (;;) {
        if (id !== seq.current) return;
        const snapshot = await apiGet<SearchProgress>('/api/search_progress', { id: tid });
        if (id !== seq.current) return;

        const fresh = snapshot.books.filter((book) => {
          const key = `${book.url}|${book.source}`;
          if (seen.current.has(key)) return false;
          seen.current.add(key);
          return true;
        });
        if (fresh.length) {
          setBooks((prev) => [...prev, ...fresh]);
        }
        setProgress({ ...snapshot, books: [] });

        if (snapshot.state === 'done') {
          const result = await apiGet<{ results: SearchBook[] }>('/api/search_result', {
            id: tid,
          });
          if (id !== seq.current) return;
          setBooks(result.results);
          break;
        }
        if (snapshot.state === 'error' || snapshot.state === 'paused' || snapshot.state === 'cancelled') {
          if (snapshot.error) setError(snapshot.error);
          break;
        }
        await new Promise((resolve) => window.setTimeout(resolve, 600));
      }
    } catch (cause) {
      if (id === seq.current) {
        setError(cause instanceof Error ? cause.message : String(cause));
      }
    } finally {
      if (id === seq.current) setRunning(false);
    }
  }, []);

  useEffect(() => {
    setInput(q);
    if (q && q !== lastQuery.current) {
      lastQuery.current = q;
      void run(q);
    }
  }, [q, run]);

  const submit = (event: FormEvent) => {
    event.preventDefault();
    const keyword = input.trim();
    if (!keyword) {
      toast('请输入书名或作者', 'error');
      return;
    }
    if (keyword === q) {
      lastQuery.current = keyword;
      void run(keyword);
    } else {
      setParams({ q: keyword });
    }
  };

  const addToShelf = async (book: SearchBook) => {
    const key = `${book.url}|${book.source}`;
    setAdded((prev) => ({ ...prev, [key]: 'adding' }));
    try {
      await apiPost('/api/shelf', {
        title: book.title,
        url: book.url,
        source: book.source,
        cover: book.cover ?? '',
      });
      setAdded((prev) => ({ ...prev, [key]: 'done' }));
      toast(`《${book.title}》已加入书架`);
    } catch (cause) {
      setAdded((prev) => {
        const next = { ...prev };
        delete next[key];
        return next;
      });
      toast(cause instanceof Error ? cause.message : '加入书架失败', 'error');
    }
  };

  const stateMeta =
    progress && progress.state !== 'running'
      ? progress.state === 'done'
        ? '搜索完成'
        : progress.state === 'paused'
          ? '已暂停'
          : '搜索中断'
      : '正在聚合全部书源';

  const total = progress?.total ?? 0;
  const done = progress?.done ?? 0;
  const percent = total > 0 ? Math.min(100, Math.round((done / total) * 100)) : 8;
  const groups = useMemo(() => groupBooks(books), [books]);
  const pages = Math.max(1, Math.ceil(groups.length / PAGE_SIZE));
  const currentPage = Math.min(page, pages);
  const visibleGroups = useMemo(
    () => groups.slice((currentPage - 1) * PAGE_SIZE, currentPage * PAGE_SIZE),
    [groups, currentPage],
  );

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1 className="page-title">搜索</h1>
          <p className="page-desc">一次输入，多源并发检索；结果可边搜边看，随时加入书架。</p>
        </div>
      </div>

      <form className="search-bar" onSubmit={submit} role="search">
        <input
          className="input"
          value={input}
          onChange={(event) => setInput(event.target.value)}
          placeholder="输入书名或作者，支持中英文"
          aria-label="搜索关键词"
          autoFocus
        />
        <button type="submit" className="btn" disabled={running}>
          <SearchIcon size={16} />
          {running ? '搜索中…' : '搜索'}
        </button>
      </form>

      {running || progress ? (
        <div className="progress-card">
          {running ? <span className="spinner" aria-hidden="true" /> : null}
          <div className="progress-card__text">
            <div className="progress-card__title">{stateMeta}</div>
            <div className="progress-card__sub">
              {total > 0 ? `${done} / ${total} 个书源` : '正在准备书源…'}
              {progress?.skipped ? ` · 跳过 ${progress.skipped} 个近期失败源` : ''}
              {progress?.timed_out ? ' · 已达到搜索时限' : ''}
            </div>
            <div className="progress-track">
              <i style={{ width: `${percent}%` }} />
            </div>
          </div>
          <span className="badge badge--primary">
            {groups.length} 本{books.length > groups.length ? ` · ${books.length} 个来源结果` : ''}
          </span>
        </div>
      ) : null}

      {progress && progress.sources.length > 0 ? (
        <div className="source-chips">
          {progress.sources.slice(-16).map((source, index) => (
            <span
              key={`${source.name}-${index}`}
              className={`source-chip${source.status === 'error' ? ' source-chip--error' : ' source-chip--ok'}`}
              title={source.status}
            >
              {source.name}
            </span>
          ))}
        </div>
      ) : null}

      {error ? (
        <div className="progress-card" role="alert">
          <XCircle size={18} color="var(--danger)" />
          <div className="progress-card__text">
            <div className="progress-card__title">搜索未完成</div>
            <div className="progress-card__sub">{error}</div>
          </div>
        </div>
      ) : null}

      {groups.length > 0 ? (
        <>
          <div className="results">
            {visibleGroups.map((group) => {
              const selectedKey = choice[group.key];
              const chosen =
                group.books.find((book) => bookKey(book) === selectedKey) ??
                preferredBook(group.books);
              const key = bookKey(chosen);
              return (
                <ResultRow
                  key={group.key}
                  group={group}
                  selectedKey={selectedKey}
                  state={added[key]}
                  onSelect={(next) => setChoice((prev) => ({ ...prev, [group.key]: next }))}
                  onAdd={(book) => void addToShelf(book)}
                />
              );
            })}
          </div>
          <Pagination
            page={currentPage}
            pages={pages}
            onChange={setPage}
            total={groups.length}
          />
        </>
      ) : !running && !error && progress ? (
        <div className="empty">
          <div className="empty__icon">
            <SearchIcon size={20} />
          </div>
          <div className="empty__title">没有找到结果</div>
          <div className="empty__desc">
            换一个关键词，或在设置中检查书源是否启用。部分源可能需要先完成人机验证。
          </div>
        </div>
      ) : null}
    </div>
  );
}
