import { useEffect, useMemo, useState } from 'react';
import {
  BookOpen,
  Compass,
  RefreshCw,
  Search,
  Sparkles,
} from 'lucide-react';
import { Link } from 'react-router-dom';
import { apiGet, apiPost, coverSrc } from '../lib/api';
import { relativeTime } from '../lib/format';
import { useToast } from '../lib/toast';
import type {
  RecommendItem,
  RecommendLightState,
  RecommendWebState,
} from '../lib/types';

type Tab = 'web' | 'light';

function Cover({ item }: { item: RecommendItem }) {
  const [broken, setBroken] = useState(false);
  const cover = coverSrc(item.cover);
  return (
    <div className="discover-card__cover">
      {cover && !broken ? (
        <img src={cover} alt="" loading="lazy" onError={() => setBroken(true)} />
      ) : (
        (item.title || '书').slice(0, 1)
      )}
    </div>
  );
}

function RecommendCard({
  item,
  kind,
  added,
  onAdd,
}: {
  item: RecommendItem;
  kind: Tab;
  added: boolean;
  onAdd: () => void;
}) {
  const isLight = kind === 'light';
  return (
    <div className="discover-card rec-card">
      <Cover item={item} />
      <div className="discover-card__body">
        <div className="discover-card__title" title={item.title}>
          {item.title}
        </div>
        <div className="discover-card__meta">
          {isLight ? item.source || '轻小说文库' : item.source || '未知书源'}
          {!isLight && item.genre && item.genre !== '网文' ? ` · ${item.genre}` : ''}
        </div>
        {isLight && item.desc ? <div className="rec-desc">{item.desc}</div> : null}
        <div className="discover-card__actions">
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={onAdd}
            disabled={added}
          >
            {added ? '已加入' : '加入书架'}
          </button>
          {isLight && item.epub ? (
            <Link
              className="btn btn--ghost btn--sm"
              to={`/read?epub=${encodeURIComponent(item.epub)}&title=${encodeURIComponent(item.title)}`}
            >
              阅读
            </Link>
          ) : (
            <Link
              className="btn btn--ghost btn--sm"
              to={`/search?q=${encodeURIComponent(item.title)}`}
            >
              搜同款
            </Link>
          )}
        </div>
      </div>
    </div>
  );
}

export function RecommendPage() {
  const { toast } = useToast();
  // 默认落到轻小说榜单：OPDS 书库比外面的网文源稳
  const [tab, setTab] = useState<Tab>('light');
  const [web, setWeb] = useState<RecommendWebState | null>(null);
  const [light, setLight] = useState<RecommendLightState | null>(null);
  const [genre, setGenre] = useState('全部');
  const [list, setList] = useState('recent');
  const [added, setAdded] = useState<Record<string, boolean>>({});

  useEffect(() => {
    let alive = true;
    apiGet<RecommendWebState>('/api/recommend_web')
      .then((data) => {
        if (alive) setWeb(data);
      })
      .catch(() => {
        /* 后端不可用时保持空状态 */
      });
    return () => {
      alive = false;
    };
  }, []);

  // 网文抓取中时轮询
  useEffect(() => {
    if (!web?.running) return;
    let alive = true;
    const timer = window.setInterval(async () => {
      try {
        const data = await apiGet<RecommendWebState>('/api/recommend_web');
        if (alive) setWeb(data);
      } catch {
        /* 忽略单次失败 */
      }
    }, 2500);
    return () => {
      alive = false;
      window.clearInterval(timer);
    };
  }, [web?.running]);

  // 轻小说列表按需加载
  useEffect(() => {
    if (tab !== 'light') return;
    let alive = true;
    apiGet<RecommendLightState>('/api/recommend_light', { list })
      .then((data) => {
        if (alive) setLight(data);
      })
      .catch(() => {
        if (alive) setLight(null);
      });
    return () => {
      alive = false;
    };
  }, [tab, list]);

  useEffect(() => {
    if (!light?.running) return;
    let alive = true;
    const timer = window.setInterval(async () => {
      try {
        const data = await apiGet<RecommendLightState>('/api/recommend_light', { list });
        if (alive) setLight(data);
      } catch {
        /* 忽略单次失败 */
      }
    }, 2500);
    return () => {
      alive = false;
      window.clearInterval(timer);
    };
  }, [light?.running, list]);

  // 分类被刷新掉时回到「全部」
  useEffect(() => {
    if (!web?.genres?.length) return;
    if (!web.genres.some((item) => item.key === genre)) setGenre('全部');
  }, [web?.genres, genre]);

  const webItems = useMemo(() => {
    const items = web?.items ?? [];
    if (genre === '全部') return items;
    return items.filter((item) => (item.genre || '网文') === genre);
  }, [web?.items, genre]);

  const lightItems = light?.items ?? [];

  const refreshWeb = async () => {
    try {
      const data = await apiGet<RecommendWebState>('/api/recommend_web', { refresh: 1 });
      setWeb(data);
    } catch (cause) {
      toast(cause instanceof Error ? cause.message : '刷新失败', 'error');
    }
  };

  const refreshLight = async () => {
    try {
      const data = await apiGet<RecommendLightState>('/api/recommend_light', {
        list,
        refresh: 1,
      });
      setLight(data);
    } catch (cause) {
      toast(cause instanceof Error ? cause.message : '刷新失败', 'error');
    }
  };

  const addItem = async (item: RecommendItem, kind: Tab) => {
    const key = `${kind}|${item.url}`;
    setAdded((prev) => ({ ...prev, [key]: true }));
    try {
      await apiPost('/api/shelf', {
        title: item.title,
        url: kind === 'light' ? item.epub || item.url : item.url,
        source: kind === 'light' ? 'OPDS' : item.source,
        cover: item.cover ?? '',
      });
      toast(`已加入书架：${item.title}`, 'success');
    } catch (cause) {
      toast(cause instanceof Error ? cause.message : '加入失败', 'error');
      setAdded((prev) => ({ ...prev, [key]: false }));
    }
  };

  const running = tab === 'web' ? Boolean(web?.running) : Boolean(light?.running);
  const error = tab === 'web' ? web?.error : light?.error;
  const updated = tab === 'web' ? web?.updated : light?.updated;

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1 className="page-title">书籍推荐</h1>
          <p className="page-desc">
            网文按书源首页栏目自动归类，轻小说来自 OPDS 文库榜单
            {updated ? ` · ${relativeTime(updated)}更新` : ''}
          </p>
        </div>
        <div className="page-actions">
          <button
            type="button"
            className="btn btn--ghost"
            onClick={() => void (tab === 'web' ? refreshWeb() : refreshLight())}
            disabled={running}
          >
            <RefreshCw size={15} className={running ? 'spin' : undefined} />
            {running ? '抓取中…' : '换一批'}
          </button>
        </div>
      </div>

      <div className="rec-tabs" role="tablist" aria-label="推荐类型">
        <button
          type="button"
          role="tab"
          aria-selected={tab === 'web'}
          className={`rec-tab${tab === 'web' ? ' is-on' : ''}`}
          onClick={() => setTab('web')}
        >
          <Compass size={15} />
          网文
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={tab === 'light'}
          className={`rec-tab${tab === 'light' ? ' is-on' : ''}`}
          onClick={() => setTab('light')}
        >
          <BookOpen size={15} />
          轻小说
        </button>
      </div>

      {tab === 'web' ? (
        <>
          <div className="rec-filters">
            {(web?.genres?.length ? web.genres : [{ key: '全部', name: '全部', count: 0 }]).map(
              (item) => (
                <button
                  key={item.key}
                  type="button"
                  className={`rec-filter${genre === item.key ? ' is-on' : ''}`}
                  onClick={() => setGenre(item.key)}
                >
                  {item.name}
                  {item.count ? <span className="rec-filter__count">{item.count}</span> : null}
                </button>
              ),
            )}
          </div>

          {webItems.length ? (
            <div className="discover-grid rec-grid">
              {webItems.map((item) => {
                const key = `web|${item.url}`;
                return (
                  <RecommendCard
                    key={key}
                    item={item}
                    kind="web"
                    added={Boolean(added[key])}
                    onAdd={() => void addItem(item, 'web')}
                  />
                );
              })}
            </div>
          ) : (
            <div className="empty">
              <div className="empty__icon">
                <Sparkles size={20} />
              </div>
              <div className="empty__title">
                {running ? '正在从书源首页抓取推荐…' : web?.error || '暂时没有推荐'}
              </div>
              <div className="empty__desc">
                抓取需要访问各书源首页，稍等片刻会自动刷新；也可以先按书名搜索。
              </div>
            </div>
          )}
        </>
      ) : (
        <>
          <div className="rec-filters">
            {(light?.lists ?? [{ key: 'recent', name: '最近更新' }]).map((item) => (
              <button
                key={item.key}
                type="button"
                className={`rec-filter${list === item.key ? ' is-on' : ''}`}
                onClick={() => setList(item.key)}
              >
                {item.name}
              </button>
            ))}
          </div>

          {lightItems.length ? (
            <div className="discover-grid rec-grid">
              {lightItems.map((item) => {
                const key = `light|${item.url}`;
                return (
                  <RecommendCard
                    key={key}
                    item={item}
                    kind="light"
                    added={Boolean(added[key])}
                    onAdd={() => void addItem(item, 'light')}
                  />
                );
              })}
            </div>
          ) : (
            <div className="empty">
              <div className="empty__icon">
                <Search size={20} />
              </div>
              <div className="empty__title">
                {light?.running ? '正在读取轻小说文库…' : light?.error || '暂无轻小说推荐'}
              </div>
              <div className="empty__desc">
                轻小说列表来自 opds.wol.moe，网络受限时可能需要先在「验证中心」完成验证。
              </div>
            </div>
          )}
        </>
      )}

      {error && (tab === 'web' ? webItems.length > 0 : lightItems.length > 0) ? (
        <div className="rec-note">{error}</div>
      ) : null}
    </div>
  );
}
