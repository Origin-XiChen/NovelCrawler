import { useCallback, useEffect, useRef, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { ArrowLeft, Check, ChevronUp, Download, Loader2, RefreshCw, ShieldCheck, X } from 'lucide-react';
import { Markdown } from '../lib/markdown';
import { downloadToPath } from '../lib/background-download';
import {
  APK_INSTALL_AVAILABLE,
  currentAppVersion,
  fetchLatestApk,
  formatSpeed,
  installApk,
  IS_NATIVE,
  openApkDownload,
  probeApkChannels,
  savePreferredChannel,
  sortApkChannels,
  type ApkChannelProbe,
  type ApkUpdate,
} from '../lib/native';

function devChannelEnabled(): boolean {
  try {
    return localStorage.getItem('nc.dev.channel') === '1';
  } catch {
    return false;
  }
}

interface PendingApk {
  path: string;
  version: string;
}

/** 已下载待安装的包存在 sessionStorage：授权页回来时 WebView 可能被系统重建，内存状态会丢。 */
function readPending(): PendingApk | null {
  try {
    const raw = sessionStorage.getItem('nc.update.pending');
    if (!raw) return null;
    const data = JSON.parse(raw) as PendingApk;
    return data?.path ? data : null;
  } catch {
    return null;
  }
}

function savePending(value: PendingApk | null): void {
  try {
    if (value) sessionStorage.setItem('nc.update.pending', JSON.stringify(value));
    else sessionStorage.removeItem('nc.update.pending');
  } catch {
    // 无痕/隐私模式写不了，退化成仅本次会话内存态
  }
}

/**
 * 应用更新页：检查新版 → 渲染发布公告 → 通道抽屉点选后才出现「下载安装」。
 * 通道列表从底部上提展开，页面本体不会因为测速结果到达而跳动。
 */
export default function UpdatePage() {
  const navigate = useNavigate();
  const [appVersion, setAppVersion] = useState(__APP_VERSION__);
  const [update, setUpdate] = useState<ApkUpdate | null>(null);
  const [checking, setChecking] = useState(true);
  const [error, setError] = useState('');
  const [probes, setProbes] = useState<ApkChannelProbe[] | null>(null);
  const [probing, setProbing] = useState(false);
  const [selected, setSelected] = useState('');
  const [pickerOpen, setPickerOpen] = useState(false);
  const [opening, setOpening] = useState(false);
  const [hint, setHint] = useState('');
  /** 已下载好的安装包：授权后直接复用，不再重下一遍 6MB */
  const [pending, setPending] = useState<PendingApk | null>(readPending);
  const rememberPending = (value: PendingApk | null) => {
    setPending(value);
    savePending(value);
  };
  const alive = useRef(true);

  const check = useCallback(async () => {
    if (!IS_NATIVE) {
      setChecking(false);
      return;
    }
    setChecking(true);
    setError('');
    setUpdate(null);
    setProbes(null);
    setProbing(false);
    setSelected('');
    setPickerOpen(false);
    try {
      const found = await fetchLatestApk(devChannelEnabled());
      if (!alive.current) return;
      setUpdate(found);
      // 期间发了新版本就丢掉旧安装包，否则「继续安装」会装回旧版
      const stored = readPending();
      if (stored && found && stored.version !== found.version) {
        setPending(null);
        savePending(null);
      }
      if (found) {
        setProbing(true);
        void probeApkChannels(found.url)
          .then((list) => {
            if (alive.current) setProbes(list);
          })
          .catch(() => {
            if (alive.current) setProbes([]);
          })
          .finally(() => {
            if (alive.current) setProbing(false);
          });
      }
    } catch (cause) {
      if (alive.current) setError(cause instanceof Error ? cause.message : '检查更新失败');
    } finally {
      if (alive.current) setChecking(false);
    }
  }, []);

  useEffect(() => {
    alive.current = true;
    void currentAppVersion().then((version) => {
      if (alive.current) setAppVersion(version);
    });
    void check();
    return () => {
      alive.current = false;
    };
  }, [check]);

  const ordered = probes ? sortApkChannels(probes) : [];
  // 测速整体失败时给一行直连兜底，用户仍能选择并下载
  const list: ApkChannelProbe[] =
    ordered.length > 0
      ? ordered
      : update && !probing
        ? [{ id: 'direct', name: 'GitHub 直连', prefix: '', url: update.url, ok: null, speed: 0 }]
        : [];
  const picked = list.find((probe) => probe.id === selected) || null;

  /** 把已经下载好的 APK 交给系统安装器；缺授权时保留路径，等用户回来再试。 */
  const launchInstaller = async (path: string, version: string) => {
    setHint('正在打开系统安装器…');
    const result = await installApk(path);
    if (result.ok) {
      rememberPending(null);
      setHint('已交给系统安装器，按提示完成安装；若提示签名不一致，需先卸载旧版');
      return;
    }
    if (result.needPermission) {
      rememberPending({ path, version });
      setHint('安装包已下载好。请在设置里允许本应用「安装未知应用」，返回后点「继续安装」');
      return;
    }
    rememberPending(null);
    setHint('没能打开安装器，请到文件管理器手动安装（应用更新目录）');
  };

  const continueInstall = async () => {
    if (!pending) return;
    setOpening(true);
    setError('');
    try {
      await launchInstaller(pending.path, pending.version);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : '打开安装器失败');
    } finally {
      setOpening(false);
    }
  };

  const startDownload = async () => {
    if (!picked) return;
    setOpening(true);
    setHint('');
    setError('');
    try {
      if (APK_INSTALL_AVAILABLE) {
        // 原生：先下载到 App 私有目录，再交给系统安装器。
        // 直接在 WebView 里打开 APK 链接只会用内置浏览器下载、装不上。
        const version = (update?.version || 'latest').replace(/[^\w.-]/g, '');
        setHint('正在下载安装包…');
        const { path } = await downloadToPath(
          {
            url: picked.url,
            fileName: `NovelCrawler-${version}.apk`,
            title: '应用更新',
            expectApk: true,
            minBytes: 2 * 1024 * 1024,
          },
          (progress) => {
            if (progress.total > 0) {
              const percent = Math.min(99, Math.round((progress.received / progress.total) * 100));
              setHint(`正在下载安装包… ${percent}%`);
            } else if (progress.received > 0) {
              setHint(`正在下载安装包… ${(progress.received / 1048576).toFixed(1)} MB`);
            }
          },
        );
        await launchInstaller(path, update?.version || appVersion);
      } else {
        await openApkDownload(picked.url);
      }
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : '下载失败');
      setHint('');
    } finally {
      setOpening(false);
    }
  };

  const back = () => {
    if (window.history.length > 1) navigate(-1);
    else navigate('/settings');
  };

  return (
    <div className="sync-page update-page">
      <header className="sync-page__head">
        <button type="button" className="icon-btn" aria-label="返回" onClick={back}>
          <ArrowLeft size={20} />
        </button>
        <h1>应用更新</h1>
        <button
          type="button"
          className="icon-btn"
          aria-label="重新检查"
          disabled={checking}
          onClick={() => void check()}
        >
          <RefreshCw size={18} className={checking ? 'spin' : undefined} />
        </button>
      </header>

      {!IS_NATIVE && (
        <div className="sync-block__empty">网页版会随电脑端一起更新，无需单独检查。</div>
      )}

      {IS_NATIVE && checking && (
        <div className="sync-block__empty">
          <Loader2 size={15} className="spin" /> 正在检查更新…
        </div>
      )}

      {IS_NATIVE && !checking && error && (
        <div className="sync-block__empty">检查更新失败：{error}</div>
      )}

      {IS_NATIVE && !checking && !error && !update && (
        <div className="sync-block__empty">当前已是最新版 v{appVersion}</div>
      )}

      {update && (
        <>
          <div className="update-versions">
            <span>
              当前版本 <b>v{appVersion}</b>
            </span>
            <span className="update-versions__arrow">→</span>
            <span className="update-versions__new">
              新版本 <b>v{update.version}</b>
              {/-dev\./i.test(update.version) && <em className="channel-pill is-dev">Dev</em>}
            </span>
          </div>

          <section className="update-section">
            <h2>更新公告</h2>
            <div className="update-notes-card">
              <Markdown text={update.notes} />
            </div>
          </section>

          <section className="update-section">
            <h2>下载通道</h2>
            {probing && (
              <div className="update-probing">
                <Loader2 size={13} className="spin" /> 正在测速…
              </div>
            )}
            <button
              type="button"
              className={picked ? 'update-channel-pick is-chosen' : 'update-channel-pick'}
              disabled={list.length === 0}
              onClick={() => setPickerOpen(true)}
            >
              <span className="update-channel-pick__name">
                {picked ? picked.name : probing ? '正在测速各下载通道…' : '选择下载通道'}
              </span>
              {picked && (
                <span className="update-channel-pick__speed">
                  {picked.ok === true ? formatSpeed(picked.speed) : picked.ok === null ? '未测速' : '不可用'}
                </span>
              )}
              <ChevronUp size={15} className="update-channel-pick__chevron" />
            </button>
            {!picked && <div className="update-hint">点选一个下载通道后开始下载</div>}
            {picked && (
              <button
                type="button"
                className={pending ? 'btn btn--ghost update-download' : 'btn btn--primary update-download'}
                disabled={opening}
                onClick={() => void startDownload()}
              >
                {opening ? <Loader2 size={16} className="spin" /> : <Download size={16} />}
                {pending ? `重新下载 v${update.version}` : `下载安装 v${update.version}`}
              </button>
            )}
            {hint && <div className="update-hint">{hint}</div>}
          </section>
        </>
      )}

      {/* 独立成块：从「安装未知应用」设置页回来时页面可能已被系统重建，
          只要 sessionStorage 里还有已下载的包，就仍能一键继续安装 */}
      {pending && (
        <section className="update-section">
          <h2>继续安装</h2>
          <div className="update-hint">
            安装包 v{pending.version} 已下载好。若刚才跳到了「安装未知应用」设置页，允许后回到这里继续。
          </div>
          <button
            type="button"
            className="btn btn--primary update-download"
            disabled={opening}
            onClick={() => void continueInstall()}
          >
            {opening ? <Loader2 size={16} className="spin" /> : <ShieldCheck size={16} />}
            继续安装（已下载）
          </button>
        </section>
      )}

      {pickerOpen && list.length > 0 && (
        <div className="update-sheet-layer" role="presentation" onClick={() => setPickerOpen(false)}>
          <div
            className="update-sheet"
            role="dialog"
            aria-modal="true"
            aria-label="选择下载通道"
            onClick={(event) => event.stopPropagation()}
          >
            <div className="update-sheet__head">
              <span>选择下载通道</span>
              <button type="button" className="icon-btn" aria-label="关闭" onClick={() => setPickerOpen(false)}>
                <X size={16} />
              </button>
            </div>
            <div className="update-channels">
              {list.map((probe) => (
                <button
                  key={probe.id}
                  type="button"
                  className={selected === probe.id ? 'update-channel is-active' : 'update-channel'}
                  onClick={() => {
                    setSelected(probe.id);
                    savePreferredChannel(probe.id);
                    setPickerOpen(false);
                  }}
                >
                  <span className="update-channel__name">{probe.name}</span>
                  <span className="update-channel__speed">
                    {probe.ok === true
                      ? formatSpeed(probe.speed)
                      : probe.ok === null
                        ? '未测速'
                        : '不可用'}
                  </span>
                  {selected === probe.id ? <Check size={16} /> : null}
                </button>
              ))}
            </div>
            <div className="update-sheet__hint">选好后点下方「下载安装」继续</div>
          </div>
        </div>
      )}
    </div>
  );
}
