import { useCallback, useEffect, useMemo, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import {
  ArrowLeft,
  BookOpen,
  Compass,
  Loader2,
  RefreshCw,
  Sparkles,
} from 'lucide-react';
import { apiGet, apiPost } from '../lib/api';
import { getActiveServer } from '../lib/connection';
import { errorMessage, gradientFor, initialOf } from '../lib/format';
import { fetchCatalog, fetchEpubFile, opdsCoverUrl } from '../lib/opds';
import { importLocalFile } from '../lib/offline/localImport';
import { importBook } from '../lib/offline/transfer';
import { ensureWenku8Job } from '../lib/wenku8Jobs';
import { announceLibraryChange } from '../lib/offline/useLibrary';
import { useServerStatus } from '../lib/serverStatus';
import type { RecommendItem, RecommendLightState, RecommendWebState } from '../lib/types';

type Tab = 'web' | 'light';

function safeFileName(title: string): string {
  const base = (title || 'book').replace(/[\\/:*?"<>|]/g, '_').trim().slice(0, 60);
  return `${base || 'book'}.epub`;
}

function Cover({ item }: { item: RecommendItem }) {
  const [broken, setBroken] = useState(false);
  const [direct, setDirect] = useState(false);
  const raw = item.cover || '';
  // 电脑在线时走代理；代理失败说明电脑离线，退回源站原图
  const cover = direct || !raw ? raw : opdsCoverUrl(raw);
  if (!cover || broken) {
    return (
      <span className="rec-cover rec-cover--fallback" style={{ background: gradientFor(item.title) }}>
        {initialOf(item.title)}
      </span>
    );
  }
  return (
    <span className="rec-cover">
      <img
        src={cover}
        alt=""
        loading="lazy"
        onError={() => {
          if (!direct && raw) setDirect(true);
          else setBroken(true);
        }}
      />
    </span>
  );
}

export default function RecommendPage() {
  const navigate = useNavigate();
  const [server] = useState(() => getActiveServer());
  const link = useServerStatus();
  const online = link === 'online';

  // 默认落在轻小说榜单：网文源经常整批失效，OPDS 书库更稳
  const [tab, setTab] = useState<Tab>('light');
  const [web, setWeb] = useState<RecommendWebState | null>(null);
  const [light, setLight] = useState<RecommendLightState | null>(null);
  const [genre, setGenre] = useState('全部');
  const [listKey, setListKey] = useState('recent');
  const [notice, setNotice] = useState('');
  const [busyKey, setBusyKey] = useState('');
  const [readingKey, setReadingKey] = useState('');

  const loadWeb = useCallback(async (refresh = false) => {
    try {
      const data = await apiGet<RecommendWebState>(
        '/api/recommend_web',
        refresh ? { refresh: 1 } : undefined,
      );
      setWeb(data);
      if (refresh && data.error) setNotice(data.error);
    } catch (cause) {
      setWeb((prev) =>
        prev ?? {
          running: false,
          items: [],
          sources: [],
          genres: [],
          error: '电脑未响应，请确认电脑开着并已连接',
        },
      );
      if (refresh) setNotice(errorMessage(cause));
    }
  }, []);

  const loadLight = useCallback(async (key: string, refresh = false) => {
    try {
      const data = await apiGet<RecommendLightState>('/api/recommend_light', {
        list: key,
        ...(refresh ? { refresh: 1 } : {}),
      });
      setLight(data);
      if (refresh && data.error) setNotice(data.error);
      return;
    } catch (cause) {
      // 电脑不在线：手机按本地站点队列直连 OPDS，推荐页不至于全空
      try {
        const catalog = await fetchCatalog('/lastUpdate.xml');
        setLight({
          key: 'recent',
          running: false,
          updated: 0,
          error: '',
          lists: [{ key: 'recent', name: '最近更新' }],
          items: catalog.entries.map((entry) => ({
            title: entry.title,
            url: entry.epub,
            epub: entry.epub,
            cover: entry.cover,
            desc: entry.summary,
            source: '轻小说文库',
            category: '轻小说',
            list: 'recent',
          })),
        });
      } catch (fallback) {
        setLight((prev) =>
          prev ?? {
            key: 'recent',
            running: false,
            items: [],
            lists: [{ key: 'recent', name: '最近更新' }],
            error: '电脑未响应，手机也连不上书库',
          },
        );
        if (refresh) setNotice(errorMessage(fallback));
      }
    }
  }, []);

  useEffect(() => {
    if (!server) return;
    void loadWeb();
  }, [loadWeb, server]);

  // 网文抓取中：2.5s 轮询，抓完自动停
  useEffect(() => {
    if (!web?.running) return undefined;
    const timer = window.setInterval(() => void loadWeb(), 2500);
    return () => window.clearInterval(timer);
  }, [loadWeb, web?.running]);

  useEffect(() => {
    if (!server || tab !== 'light') return;
    void loadLight(listKey);
  }, [listKey, loadLight, server, tab]);

  // 进页面就先取一次轻小说列表：切换 tab 时榜单选项已经在了，不会先空一下
  useEffect(() => {
    if (!server || light) return;
    void loadLight('recent');
  }, [light, loadLight, server]);

  useEffect(() => {
    if (tab !== 'light' || !light?.running) return undefined;
    const timer = window.setInterval(() => void loadLight(listKey), 2500);
    return () => window.clearInterval(timer);
  }, [light?.running, listKey, loadLight, tab]);

  // 网文源全挂时别让推荐页空着：自动落到有书的轻小说榜单
  useEffect(() => {
    if (tab !== 'web' || !web || web.running) return;
    if ((web.items?.length ?? 0) > 0) return;
    if ((light?.items?.length ?? 0) > 0) setTab('light');
  }, [tab, web, light]);

  const genres = web?.genres ?? [];
  const items = useMemo(() => {
    const all = web?.items ?? [];
    if (genre === '全部') return all;
    return all.filter((item) => (item.genre || '网文') === genre);
  }, [genre, web]);

  const refreshing = tab === 'web' ? Boolean(web?.running) : Boolean(light?.running);

  const refresh = () => {
    setNotice('');
    if (tab === 'web') void loadWeb(true);
    else void loadLight(listKey, true);
  };

  const addToShelf = async (item: RecommendItem) => {
    setNotice('');
    if (!online) {
      setNotice('电脑不在线，先连接电脑再收藏');
      return;
    }
    setBusyKey(item.url);
    try {
      await apiPost('/api/shelf', {
        title: item.title,
        url: item.url,
        source: item.source,
        cover: item.cover ?? '',
      });
      setNotice(`已加入电脑书架：${item.title}`);
    } catch (cause) {
      setNotice(errorMessage(cause));
    } finally {
      setBusyKey('');
    }
  };

  const readLight = async (item: RecommendItem) => {
    const url = item.epub || item.url;
    if (!url) return;
    setNotice('');
    setReadingKey(item.title);
    try {
      // 源站 epub 接口经常 5xx，先试手机直连（源站恢复时最快）
      try {
        const file = await fetchEpubFile(url, safeFileName(item.title));
        const book = await importLocalFile(file, {
          online: true,
          title: item.title,
          description: item.desc,
        });
        announceLibraryChange();
        navigate(`/local/read/${encodeURIComponent(book.id)}`);
        return;
      } catch {
        // 直连失败：交给电脑从 Wenku8 主站抓，抓完再传回手机
      }

      setNotice('文库直连失败，正在让电脑抓取（约 1-2 分钟）…');
      const task = await apiPost<{ task_id?: string; id?: string }>('/api/opds_download', {
        url,
        title: item.title,
        cover: item.cover || '',
        mode: 'local',
      });
      const tid = task.task_id || task.id;
      if (!tid) throw new Error('电脑没有返回任务号');

      for (let attempt = 0; attempt < 100; attempt += 1) {
        await new Promise((resolve) => window.setTimeout(resolve, 3000));
        const state = await apiGet<{
          state?: string;
          error?: string;
          out_path?: string;
          current?: string;
        }>('/api/status', { id: tid });
        if (state.state === 'error') throw new Error(state.error || '电脑抓取失败');
        if (state.state === 'cancelled') throw new Error('电脑上的抓取任务已停止');
        if (state.state === 'done') {
          const name = (state.out_path || '').split(/[\\/]/).pop() || '';
          if (!name) throw new Error('电脑抓取完成但没有文件名');
          setNotice('电脑抓取完成，正在传到手机…');
          const book = await importBook({ kind: 'novel', file: name });
          announceLibraryChange();
          navigate(`/local/read/${encodeURIComponent(book.id)}`);
          return;
        }
        if (state.current) setNotice(`电脑抓取中：${state.current}`);
      }
      throw new Error('电脑抓取超时，请稍后在电脑书架查看');
    } catch (cause) {
      // 电脑也不可用：手机自己从文库镜像抓，抓完整本后进书架
      try {
        const job = ensureWenku8Job({
          title: item.title,
          epub: item.epub,
          url: item.url,
          summary: item.desc,
        });
        navigate(
          `/grab/${job.bookId}?mode=read&title=${encodeURIComponent(item.title)}&epub=${encodeURIComponent(item.epub || item.url)}&url=${encodeURIComponent(item.url)}`,
        );
      } catch {
        setNotice(`打开失败：${errorMessage(cause)}`);
      }
    } finally {
      setReadingKey('');
    }
  };

  const back = () => {
    if (window.history.length > 1) navigate(-1);
    else navigate('/home');
  };

  if (!server) {
    return (
      <div className="rec-page">
        <header className="rec-head">
          <button type="button" className="icon-btn" aria-label="返回" onClick={back}>
            <ArrowLeft size={20} />
          </button>
          <h1>推荐</h1>
          <span className="rec-head__spacer" />
        </header>
        <div className="home-empty">
          <Compass size={22} />
          <h3>还没连接电脑</h3>
          <p>推荐书目来自电脑上的书源与轻小说文库，连上电脑后就能刷。</p>
          <button type="button" className="btn btn--primary btn--lg" onClick={() => navigate('/connect')}>
            连接电脑
          </button>
        </div>
      </div>
    );
  }

  return (
    <div className="rec-page">
      <header className="rec-head">
        <button type="button" className="icon-btn" aria-label="返回" onClick={back}>
          <ArrowLeft size={20} />
        </button>
        <h1>推荐</h1>
        <button
          type="button"
          className="icon-btn"
          aria-label="换一批"
          disabled={refreshing}
          onClick={refresh}
        >
          {refreshing ? <Loader2 size={18} className="spin" /> : <RefreshCw size={18} />}
        </button>
      </header>

      <div className="segmented rec-tabs" role="tablist" aria-label="推荐类型">
        <button
          type="button"
          role="tab"
          aria-selected={tab === 'web'}
          className={tab === 'web' ? 'is-active' : ''}
          onClick={() => {
            setTab('web');
            setNotice('');
          }}
        >
          <Sparkles size={15} />
          网文
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={tab === 'light'}
          className={tab === 'light' ? 'is-active' : ''}
          onClick={() => {
            setTab('light');
            setNotice('');
          }}
        >
          <BookOpen size={15} />
          轻小说
        </button>
      </div>

      {notice ? (
        <div className="rec-notice" role="status">
          <span>{notice}</span>
          <button type="button" className="text-btn" onClick={() => setNotice('')}>
            知道了
          </button>
        </div>
      ) : null}

      {tab === 'web' ? (
        <>
          <div className="rec-chips" role="tablist" aria-label="题材">
            {genres.map((item) => (
              <button
                key={item.key}
                type="button"
                role="tab"
                aria-selected={genre === item.key}
                className={`rec-chip${genre === item.key ? ' is-on' : ''}`}
                onClick={() => setGenre(item.key)}
              >
                {item.name}
                {item.key !== '全部' ? <em>{item.count}</em> : null}
              </button>
            ))}
          </div>

          {items.length === 0 ? (
            <div className="rec-empty">
              <Compass size={22} className={web?.running ? 'spin' : undefined} />
              <p>{web?.running ? '正在从书源首页抓取…' : web?.error || '还没有推荐，点右上角换一批'}</p>
            </div>
          ) : (
            <div className="rec-list">
              {items.map((item) => (
                <article className="rec-card" key={`${item.url}-${item.source}`}>
                  <Cover item={item} />
                  <div className="rec-body">
                    <strong className="rec-title" title={item.title}>
                      {item.title}
                    </strong>
                    <span className="rec-meta">
                      {item.source || '未知书源'}
                      {item.genre && item.genre !== '网文' ? ` · ${item.genre}` : ''}
                    </span>
                    <div className="rec-actions">
                      <button
                        type="button"
                        className="btn btn--ghost btn--sm"
                        disabled={busyKey === item.url}
                        onClick={() => void addToShelf(item)}
                      >
                        {busyKey === item.url ? <Loader2 size={14} className="spin" /> : null}
                        加入书架
                      </button>
                    </div>
                  </div>
                </article>
              ))}
            </div>
          )}
        </>
      ) : (
        <>
          <div className="rec-chips" role="tablist" aria-label="榜单">
            {(light?.lists ?? []).map((item) => (
              <button
                key={item.key}
                type="button"
                role="tab"
                aria-selected={listKey === item.key}
                className={`rec-chip${listKey === item.key ? ' is-on' : ''}`}
                onClick={() => setListKey(item.key)}
              >
                {item.name}
              </button>
            ))}
          </div>

          {light && light.items.length > 0 ? (
            <div className="rec-list">
              {light.items.map((item) => (
                <article className="rec-card" key={`${item.url}-${item.list}`}>
                  <Cover item={item} />
                  <div className="rec-body">
                    <strong className="rec-title" title={item.title}>
                      {item.title}
                    </strong>
                    <span className="rec-meta">{item.source || '轻小说文库'}</span>
                    {item.desc ? <p className="rec-desc">{item.desc}</p> : null}
                    <div className="rec-actions">
                      <button
                        type="button"
                        className="btn btn--ghost btn--sm"
                        disabled={readingKey === item.title}
                        onClick={() => void readLight(item)}
                      >
                        {readingKey === item.title ? <Loader2 size={14} className="spin" /> : null}
                        阅读
                      </button>
                    </div>
                  </div>
                </article>
              ))}
            </div>
          ) : (
            <div className="rec-empty">
              <BookOpen size={22} className={!light || light.running ? 'spin' : undefined} />
              <p>
                {!light || light.running
                  ? '正在读取轻小说榜单…'
                  : light.error || '这个榜单暂时没有内容'}
              </p>
            </div>
          )}
        </>
      )}
    </div>
  );
}
