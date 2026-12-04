import { useEffect, useRef, useState } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';
import { App } from '@capacitor/app';
import { Download, X } from 'lucide-react';
import { fetchLatestApk, IS_NATIVE, type ApkUpdate } from '../lib/native';

const CHECK_INTERVAL = 6 * 60 * 60 * 1000;
/** 「稍后再说」记到本地：同一版本不再反复弹，避免看起来像更新死循环 */
const skipKey = (version: string) => `nc.update.skip.${version}`;

function isSkipped(version: string): boolean {
  try {
    return localStorage.getItem(skipKey(version)) === '1';
  } catch {
    return false;
  }
}

function markSkipped(version: string): void {
  try {
    localStorage.setItem(skipKey(version), '1');
  } catch {
    // 隐私模式忽略
  }
}

/**
 * 发现新版时的轻提示：只负责提醒和跳转，
 * 公告 / 通道测速 / 下载都在独立的「应用更新」页（/update）里做。
 */
export default function AppUpdateBanner() {
  const location = useLocation();
  const navigate = useNavigate();
  const [update, setUpdate] = useState<ApkUpdate | null>(null);
  const [dismissed, setDismissed] = useState(false);
  const lastCheck = useRef(0);
  const checking = useRef(false);
  const alive = useRef(true);

  useEffect(() => {
    if (!IS_NATIVE) return;
    alive.current = true;

    const check = async (force: boolean) => {
      if (checking.current) return;
      if (!force && Date.now() - lastCheck.current < CHECK_INTERVAL) return;
      checking.current = true;
      lastCheck.current = Date.now();
      try {
        const found = await fetchLatestApk();
        if (alive.current && found && !isSkipped(found.version)) setUpdate(found);
      } catch {
        // GitHub 不可达时保持安静，更新页仍可手动检查
      } finally {
        checking.current = false;
      }
    };

    void check(true);
    let listener: { remove: () => Promise<void> } | null = null;
    void App.addListener('appStateChange', ({ isActive }) => {
      if (isActive) void check(false);
    }).then((handle) => {
      listener = handle;
    });

    return () => {
      alive.current = false;
      void listener?.remove();
    };
  }, []);

  if (!update || dismissed) return null;
  // 只挡主页面；阅读器/连接页/详情页的顶栏要留给返回和翻页
  if (!/^\/(home|library|shelf|settings)(\/|$)/.test(location.pathname)) return null;

  return (
    <div className="update-banner" role="status">
      <span>
        <Download size={15} />
        发现 App 新版本 v{update.version}
      </span>
      <button type="button" className="btn btn--primary btn--sm" onClick={() => navigate('/update')}>
        查看更新
      </button>
      <button
        type="button"
        className="update-banner__close"
        aria-label="稍后再说"
        onClick={() => {
          markSkipped(update.version);
          setDismissed(true);
        }}
      >
        <X size={16} />
      </button>
    </div>
  );
}
