import { useEffect, useMemo, type CSSProperties } from 'react';
import { useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { ArrowLeft, BookOpen, CheckCircle2, XCircle } from 'lucide-react';
import {
  cancelWenku8Job,
  dismissWenku8Job,
  ensureWenku8Job,
  useWenku8Jobs,
} from '../lib/wenku8Jobs';

/**
 * 手机直抓的等待页：抓取任务在模块级跑，用户留在这一页等到完成。
 * 离开页面任务不中断；再进来会按断点继续。
 */
export default function GrabPage() {
  const { bookId = '' } = useParams<{ bookId: string }>();
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const jobs = useWenku8Jobs();
  const mode = params.get('mode') || 'read';
  const title = params.get('title') || '轻小说';
  const epub = params.get('epub') || '';
  const url = params.get('url') || '';
  const summary = params.get('summary') || '';

  // 没有任务就开一个；断点会让它只补缺章
  useEffect(() => {
    if (!bookId) return;
    try {
      ensureWenku8Job({ title, epub, url, summary });
    } catch {
      navigate('/source', { replace: true });
    }
  }, [bookId, epub, summary, title, url, navigate]);

  const job = useMemo(() => {
    const matched = jobs.filter((item) => item.bookId === bookId);
    return matched.find((item) => item.state === 'running') || matched[matched.length - 1];
  }, [jobs, bookId]);

  useEffect(() => {
    if (job?.state === 'done' && job.localId && mode === 'read') {
      navigate(`/local/read/${encodeURIComponent(job.localId)}`, { replace: true });
    }
  }, [job?.state, job?.localId, mode, navigate]);

  const running = job?.state === 'running';
  const done = job?.state === 'done';
  const failed = job?.state === 'error';
  const cancelled = job?.state === 'cancelled';
  const percent = job && job.total > 0 ? Math.min(100, Math.round((job.done / job.total) * 100)) : 0;

  const statusText = running
    ? job && job.total > 0
      ? `已抓 ${job.done} / ${job.total} 章`
      : '正在解析目录…'
    : done
      ? '已保存到本地书架'
      : cancelled
        ? '已取消，下次会从断点继续'
        : job?.error || '抓取失败';

  const leave = () => {
    if (job && (done || failed || cancelled)) dismissWenku8Job(job.id);
    if (window.history.length > 1) navigate(-1);
    else navigate('/source', { replace: true });
  };

  return (
    <div className="grab-page">
      <header className="grab-head">
        <button type="button" className="icon-btn" aria-label="返回" onClick={leave}>
          <ArrowLeft size={20} />
        </button>
        <h1>手机抓取</h1>
        <span className="grab-head__spacer" />
      </header>

      <div className="grab-card">
        <div
          className="grab-ring"
          style={{ '--grab-percent': `${percent}%` } as CSSProperties}
          aria-label={`进度 ${percent}%`}
        >
          <span>{running ? `${percent}%` : done ? <CheckCircle2 size={30} /> : <XCircle size={30} />}</span>
        </div>
        <h2>{job?.title || title}</h2>
        <p className="grab-status">{statusText}</p>
        {running && (
          <p className="grab-hint">
            请保持 App 在前台，抓完会自动打开
            <br />
            中途退出不会丢进度，下次从断点继续
          </p>
        )}
        {done && mode === 'download' && <p className="grab-hint">已加入本地书架，可以离线阅读</p>}
      </div>

      <div className="grab-actions">
        {running && (
          <button
            type="button"
            className="btn btn--ghost"
            onClick={() => {
              if (job) cancelWenku8Job(job.id);
              leave();
            }}
          >
            取消抓取
          </button>
        )}
        {done && mode === 'read' && (
          <button
            type="button"
            className="btn btn--primary"
            onClick={() => {
              if (job?.localId) {
                dismissWenku8Job(job.id);
                navigate(`/local/read/${encodeURIComponent(job.localId)}`, { replace: true });
              }
            }}
          >
            <BookOpen size={15} />
            开始阅读
          </button>
        )}
        {done && mode === 'download' && (
          <button type="button" className="btn btn--primary" onClick={() => navigate('/shelf', { replace: true })}>
            去书架
          </button>
        )}
        {(done || failed || cancelled) && (
          <button type="button" className="btn btn--ghost" onClick={leave}>
            返回
          </button>
        )}
      </div>
    </div>
  );
}
