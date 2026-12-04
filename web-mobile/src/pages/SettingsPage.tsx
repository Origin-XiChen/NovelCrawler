import { useCallback, useEffect, useRef, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import {
  BookOpen,
  ChevronRight,
  CircleAlert,
  CircleCheck,
  ImagePlus,
  Loader2,
  LogOut,
  FlaskConical,
  Plus,
  RefreshCw,
  RotateCcw,
  Server,
  ShieldCheck,
  Smartphone,
  Trash2,
  Volume2,
  Wifi,
} from 'lucide-react';
import { apiGet, apiPost, checkServer } from '../lib/api';
import { useConfirm } from '../components/ConfirmDialog';
import {
  getActiveServer,
  getServers,
  removeServer,
  setActiveServer,
  touchServer,
} from '../lib/connection';
import { errorMessage, relativeTime } from '../lib/format';
import { compressBackground } from '../lib/image';
import {
  currentAppVersion,
  fetchLatestApk,
  IS_NATIVE,
  openApkDownload,
} from '../lib/native';
import { clearProgress, loadReaderPrefs, saveReaderPrefs, type ReaderPrefs } from '../lib/progress';
import { isDevOptionsEnabled, setDevOptionsEnabled } from '../lib/dev-options';
import type { DeviceList, MobileDevice, ServerEntry } from '../lib/types';

export default function SettingsPage() {
  const navigate = useNavigate();
  const confirm = useConfirm();
  const [active] = useState<ServerEntry | null>(() => getActiveServer());
  const [servers, setServers] = useState<ServerEntry[]>(() => getServers());
  const [devices, setDevices] = useState<MobileDevice[]>([]);
  const [devicesLoading, setDevicesLoading] = useState(true);
  const [deviceError, setDeviceError] = useState('');
  const [busy, setBusy] = useState('');
  const [notice, setNotice] = useState('');
  const [testing, setTesting] = useState(false);
  const [appVersion, setAppVersion] = useState(__APP_VERSION__);
  const [checkingUpdate, setCheckingUpdate] = useState(false);
  // 阅读偏好与阅读器共用一份(localStorage),这里改了阅读器立即生效
  const [readerPrefs, setReaderPrefs] = useState<ReaderPrefs>(() => loadReaderPrefs());
  const [bgError, setBgError] = useState('');
  const bgInputRef = useRef<HTMLInputElement>(null);
  // Dev 通道:开启后检查更新会包含预发布(prerelease)版本,方便内测
  const [devChannel, setDevChannel] = useState(() => {
    try { return localStorage.getItem('nc.dev.channel') === '1'; } catch { return false; }
  });
  // 开发者选项:开启后才显示内测功能入口
  const [devOptions, setDevOptions] = useState(() => isDevOptionsEnabled());

  useEffect(() => {
    void currentAppVersion().then(setAppVersion);
  }, []);

  const loadDevices = useCallback(async () => {
    setDevicesLoading(true);
    setDeviceError('');
    try {
      const data = await apiGet<DeviceList>('/api/mobile/devices');
      setDevices(data.devices || []);
    } catch (cause) {
      setDeviceError(errorMessage(cause));
    } finally {
      setDevicesLoading(false);
    }
  }, []);

  useEffect(() => {
    if (!active) {
      setDevicesLoading(false);
      return;
    }
    void loadDevices();
  }, [active, loadDevices]);

  const testConnection = async () => {
    if (!active) return;
    setTesting(true);
    setNotice('');
    try {
      const ok = await checkServer(active);
      setNotice(ok ? '连接正常，电脑在线。' : '连接失败：电脑可能已关机或退出局域网，请重新扫码配对。');
    } finally {
      setTesting(false);
    }
  };

  const checkUpdate = async (allowDev = devChannel) => {
    if (!IS_NATIVE) {
      setNotice('网页版会随电脑端自动更新，无需单独检查。');
      return;
    }
    setCheckingUpdate(true);
    setNotice('');
    try {
      const update = await fetchLatestApk(allowDev);
      if (!update) {
        setNotice(`当前已是最新版 v${appVersion}。`);
        return;
      }
      setNotice(`发现新版本 v${update.version}，正在打开下载页…`);
      await openApkDownload(update.url);
    } catch (cause) {
      setNotice(`检查更新失败：${errorMessage(cause)}`);
    } finally {
      setCheckingUpdate(false);
    }
  };

  const updateReaderPrefs = (patch: Partial<ReaderPrefs>) => {
    setReaderPrefs((previous) => {
      const next = { ...previous, ...patch };
      saveReaderPrefs(next);
      return next;
    });
  };

  const pickReaderBackground = async (event: React.ChangeEvent<HTMLInputElement>) => {
    const input = event.currentTarget;
    const picked = input.files?.[0];
    input.value = '';
    if (!picked) return;
    setBgError('');
    try {
      const data = await compressBackground(picked);
      updateReaderPrefs({ background: data });
      setNotice('已更换阅读背景，打开阅读器即可看到。');
    } catch (cause) {
      setBgError(errorMessage(cause));
    }
  };

  const revokeDevice = async (device: MobileDevice) => {
    if (
      !(await confirm({
        title: `撤销「${device.name}」的配对权限？`,
        message: '该设备需要重新扫码才能使用。',
        confirmText: '撤销',
        danger: true,
      }))
    ) {
      return;
    }
    setBusy(device.id);
    setNotice('');
    try {
      const result = await apiPost<{ ok: boolean; error?: string }>('/api/mobile/devices/revoke', {
        device_id: device.id,
      });
      if (!result.ok) throw new Error(result.error || '撤销失败');
      setNotice(`已撤销「${device.name}」的配对权限。`);
      await loadDevices();
    } catch (cause) {
      setNotice(errorMessage(cause));
    } finally {
      setBusy('');
    }
  };

  const clearReadingProgress = async () => {
    if (!active) return;
    if (
      !(await confirm({
        title: '清除本机阅读进度？',
        message: '只影响这台手机的记录，电脑上的书籍不受影响。',
        confirmText: '清除',
        danger: true,
      }))
    ) {
      return;
    }
    clearProgress(active.id);
    setNotice('已清除本机阅读进度。');
  };

  const switchServer = async (server: ServerEntry) => {
    if (server.id === active?.id) {
      navigate('/library');
      return;
    }
    setBusy(server.id);
    setNotice('');
    try {
      const ok = await checkServer(server);
      if (!ok) {
        setNotice(`「${server.name}」连接失败，可能需要重新配对。`);
        return;
      }
      setActiveServer(server.id);
      touchServer(server.id);
      navigate('/library', { replace: true });
    } finally {
      setBusy('');
    }
  };

  const deleteServer = async (server: ServerEntry) => {
    if (
      !(await confirm({
        title: `移除「${server.name}」的本机配对信息？`,
        message: '重新连接需要再次扫码。',
        confirmText: '移除',
        danger: true,
      }))
    ) {
      return;
    }
    removeServer(server.id);
    setServers(getServers());
    setNotice('已移除本机配对信息。');
  };

  const disconnect = async () => {
    if (!active) return;
    if (
      !(await confirm({
        title: `断开与「${active.name}」的连接？`,
        message: '本机配对信息会清除，再次阅读需要重新扫码配对。',
        confirmText: '断开',
        danger: true,
      }))
    ) {
      return;
    }
    setBusy('disconnect');
    try {
      await apiPost('/api/mobile/devices/revoke', { device_id: active.id });
    } catch {
      // 电脑离线时仍需允许本机断开
    }
    removeServer(active.id);
    navigate('/connect', { replace: true });
  };

  return (
    <div className="settings-page">
      <header className="settings-header">
        <div>
          <span className="settings-header__eyebrow">我的</span>
          <h1>手机阅读</h1>
          <p>管理电脑连接和本机阅读数据</p>
        </div>
        <div className="settings-header__mark">
          <BookOpen size={26} strokeWidth={1.8} />
        </div>
      </header>

      {notice && (
        <div className="banner banner--info settings-notice">
          <span>{notice}</span>
          <button type="button" className="text-btn" onClick={() => setNotice('')}>
            知道了
          </button>
        </div>
      )}

      {active ? (
        <section className="settings-hero">
          <div className="settings-hero__icon">
            <Server size={24} />
          </div>
          <div className="settings-hero__main">
            <div className="settings-hero__title">
              {active.name}
              <span className="settings-hero__badge">v{active.version || '?'}</span>
            </div>
            <div className="settings-hero__url">{active.baseUrl.replace(/^https?:\/\//, '')}</div>
            <div className="settings-hero__meta">
              <Wifi size={13} /> 局域网直连 · API {active.api}
            </div>
          </div>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            disabled={testing}
            onClick={() => void testConnection()}
          >
            {testing ? <Loader2 size={15} className="spin" /> : <ShieldCheck size={15} />}
            测试
          </button>
        </section>
      ) : (
        <section className="settings-hero settings-hero--offline">
          <div className="settings-hero__icon">
            <Wifi size={24} />
          </div>
          <div className="settings-hero__main">
            <div className="settings-hero__title">离线模式</div>
            <div className="settings-hero__url">未连接电脑</div>
            <div className="settings-hero__meta">
              <BookOpen size={13} /> 已下载到手机的书都能离线阅读
            </div>
          </div>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => navigate('/connect')}>
            <Server size={15} />
            连接电脑
          </button>
        </section>
      )}

      {active && (
        <section className="settings-section">
          <div className="settings-section__head">
            <h2>
              <Smartphone size={17} />
              已配对设备
            </h2>
            <button
              type="button"
              className="text-btn"
              disabled={devicesLoading}
              onClick={() => void loadDevices()}
            >
              {devicesLoading ? <Loader2 size={14} className="spin" /> : <RefreshCw size={14} />}
              刷新
            </button>
          </div>
          <div className="settings-card">
            {deviceError ? (
              <div className="settings-empty settings-empty--error">
                <CircleAlert size={18} />
                <span>{deviceError}</span>
              </div>
            ) : devicesLoading && devices.length === 0 ? (
              <div className="settings-empty">
                <Loader2 size={18} className="spin" />
                <span>正在读取设备列表…</span>
              </div>
            ) : devices.length === 0 ? (
              <div className="settings-empty">
                <span>暂无已配对设备</span>
              </div>
            ) : (
              devices.map((device) => {
                const current = device.id === active?.id;
                return (
                  <div className="device-row" key={device.id}>
                    <span className={`device-dot${device.online ? ' is-online' : ''}`} />
                    <div className="device-row__main">
                      <div className="device-row__title">
                        {device.name}
                        {current && <span className="device-row__badge">本机</span>}
                      </div>
                      <div className="device-row__meta">
                        {device.last_ip || '未知地址'} · {relativeTime(device.last_seen)}
                      </div>
                    </div>
                    {!current && (
                      <button
                        type="button"
                        className="icon-btn icon-btn--danger"
                        aria-label={`撤销 ${device.name}`}
                        disabled={busy === device.id}
                        onClick={() => void revokeDevice(device)}
                      >
                        {busy === device.id ? (
                          <Loader2 size={17} className="spin" />
                        ) : (
                          <Trash2 size={17} />
                        )}
                      </button>
                    )}
                    {current && <CircleCheck size={19} className="settings-current-icon" />}
                  </div>
                );
              })
            )}
          </div>
        </section>
      )}

      {active && (
        <section className="settings-section">
          <div className="settings-section__head">
            <h2>阅读数据</h2>
          </div>
          <div className="settings-card">
            <button type="button" className="settings-item" onClick={clearReadingProgress}>
              <span className="settings-item__icon">
                <RotateCcw size={19} />
              </span>
              <span className="settings-item__main">
                <b>清除本机阅读进度</b>
                <em>只影响这台手机的记录，电脑书籍不变</em>
              </span>
              <ChevronRight size={18} className="muted" />
            </button>
          </div>
        </section>
      )}

      <section className="settings-section">
        <div className="settings-section__head">
          <h2>阅读偏好</h2>
          <span>阅读器里也能调</span>
        </div>
        <div className="settings-card">
          <div className="settings-item">
            <span className="settings-item__icon">
              <BookOpen size={19} />
            </span>
            <span className="settings-item__main">
              <b>翻页方式</b>
              <em>
                {readerPrefs.mode === 'page'
                  ? '整页翻页：点两侧 / 横滑 / 音量键'
                  : '连续滚动：上下滑动阅读'}
              </em>
            </span>
            <div className="segmented segmented--small">
              <button
                type="button"
                className={readerPrefs.mode === 'scroll' ? 'is-active' : ''}
                onClick={() => updateReaderPrefs({ mode: 'scroll' })}
              >
                滑动
              </button>
              <button
                type="button"
                className={readerPrefs.mode === 'page' ? 'is-active' : ''}
                onClick={() => updateReaderPrefs({ mode: 'page' })}
              >
                翻页
              </button>
            </div>
          </div>
          <div className="settings-item">
            <span className="settings-item__icon">
              <Volume2 size={19} />
            </span>
            <span className="settings-item__main">
              <b>音量键翻页</b>
              <em>
                {readerPrefs.mode !== 'page'
                  ? '切换到翻页模式后可用'
                  : IS_NATIVE
                    ? '音量下=下一页，音量上=上一页'
                    : '只在手机 App 内生效'}
              </em>
            </span>
            <button
              type="button"
              role="switch"
              aria-checked={readerPrefs.volumeTurn && readerPrefs.mode === 'page'}
              aria-label="音量键翻页"
              disabled={readerPrefs.mode !== 'page'}
              className={
                readerPrefs.volumeTurn && readerPrefs.mode === 'page' ? 'switch is-on' : 'switch'
              }
              onClick={() => updateReaderPrefs({ volumeTurn: !readerPrefs.volumeTurn })}
            >
              <i />
            </button>
          </div>
          <div className="settings-item settings-item--stack">
            <div className="settings-item__row">
              <span className="settings-item__icon">
                <ImagePlus size={19} />
              </span>
              <span className="settings-item__main">
                <b>阅读背景</b>
                <em>{readerPrefs.background ? '已使用自定义图片背景' : '默认跟随纸张主题'}</em>
              </span>
              <div className="settings-bg-actions">
                <button
                  type="button"
                  className="btn btn--ghost btn--sm"
                  onClick={() => bgInputRef.current?.click()}
                >
                  {readerPrefs.background ? '更换' : '导入'}
                </button>
                {readerPrefs.background && (
                  <button
                    type="button"
                    className="btn btn--ghost btn--sm"
                    aria-label="恢复默认背景"
                    onClick={() => updateReaderPrefs({ background: '' })}
                  >
                    <RotateCcw size={14} />
                  </button>
                )}
              </div>
            </div>
            {readerPrefs.background && (
              <div
                className="settings-bg-preview"
                style={{ backgroundImage: `url("${readerPrefs.background}")` }}
                aria-hidden="true"
              />
            )}
            {bgError && <div className="settings-note is-error">{bgError}</div>}
            <input
              ref={bgInputRef}
              type="file"
              accept="image/*"
              hidden
              onChange={(event) => void pickReaderBackground(event)}
            />
          </div>
        </div>
      </section>

      <section className="settings-section">
        <div className="settings-section__head">
          <h2>手机 App</h2>
          {/* 版本号原样显示,不要和通道混在一起 —— 否则切开关会让"版本"看起来变了 */}
          <span className="settings-version">
            v{appVersion}
            {/-dev\./i.test(appVersion) && <em className="tag-dev">开发版</em>}
          </span>
        </div>
        <div className="settings-card">
          <button type="button" className="settings-item" onClick={() => navigate('/sync')}>
            <span className="settings-item__icon">
              <RefreshCw size={19} />
            </span>
            <span className="settings-item__main">
              <b>同步管理</b>
              <em>查看本机每本书的进度、哪些还没回传电脑</em>
            </span>
            <ChevronRight size={18} className="muted" />
          </button>
          <button
            type="button"
            className="settings-item"
            onClick={() => {
              const next = !devChannel;
              setDevChannel(next);
              try { localStorage.setItem('nc.dev.channel', next ? '1' : '0'); } catch { /* 隐私模式 */ }
              const isDevBuild = /-dev\./i.test(appVersion);
              if (next) setNotice('已开启 Dev 通道：会收到预发布版本');
              else if (isDevBuild) {
                setNotice(`已切回稳定通道；当前安装仍是开发版 v${appVersion}，正式版发布后会自动替换`);
              } else setNotice('已切回稳定通道');
            }}
          >
            <span className="settings-item__icon">
              <FlaskConical size={19} />
            </span>
            <span className="settings-item__main">
              <b>更新通道</b>
              <em>
                {devChannel
                  ? 'Dev：包含预发布版本，可能不稳定'
                  : '稳定：只接收正式版'}
              </em>
            </span>
            <span className={devChannel ? 'channel-pill is-dev' : 'channel-pill'}>
              {devChannel ? 'Dev' : '稳定'}
            </span>
            <span className={devChannel ? 'switch is-on' : 'switch'}>
              <i />
            </span>
          </button>
          {/-dev\./i.test(appVersion) && !devChannel && (
            <div className="settings-note">
              当前安装的是开发版构建，稳定通道不会推送新版本；正式版发布后会自动替换。
            </div>
          )}
          <button
            type="button"
            className="settings-item"
            disabled={checkingUpdate}
            onClick={() => void checkUpdate()}
          >
            <span className="settings-item__icon">
              <RefreshCw size={19} className={checkingUpdate ? 'spin' : undefined} />
            </span>
            <span className="settings-item__main">
              <b>检查 App 更新</b>
              <em>{IS_NATIVE
                ? `从 GitHub 下载新版安装包 · ${devChannel ? 'Dev 通道' : '稳定通道'}`
                : '网页版随电脑端一起更新'}</em>
            </span>
            {checkingUpdate ? (
              <Loader2 size={18} className="spin" />
            ) : (
              <ChevronRight size={18} className="muted" />
            )}
          </button>
        </div>
      </section>

      <section className="settings-section">
        <div className="settings-section__head">
          <h2>开发者选项</h2>
        </div>
        <div className="settings-card">
          <button
            type="button"
            className="settings-item"
            onClick={() => {
              const next = !devOptions;
              setDevOptions(next);
              setDevOptionsEnabled(next);
              setNotice(next ? '已开启开发者选项：设置里会显示内测功能入口' : '已关闭开发者选项');
            }}
          >
            <span className="settings-item__icon">
              <FlaskConical size={19} />
            </span>
            <span className="settings-item__main">
              <b>开发者选项</b>
              <em>开启后显示内测功能入口，可能不稳定</em>
            </span>
            <span className={devOptions ? 'switch is-on' : 'switch'}>
              <i />
            </span>
          </button>
          {devOptions && (
            <button
              type="button"
              className="settings-item"
              onClick={() => navigate('/source')}
            >
              <span className="settings-item__icon">
                <BookOpen size={19} />
              </span>
              <span className="settings-item__main">
                <b>轻小说源（OPDS · Beta）</b>
                <em>手机独立下载 wol.moe 轻小说，下载后离线阅读</em>
              </span>
              <ChevronRight size={18} className="muted" />
            </button>
          )}
        </div>
      </section>

      <section className="settings-section">
        <div className="settings-section__head">
          <h2>我的电脑</h2>
          <span>{servers.length} 台</span>
        </div>
        <div className="settings-card">
          {servers.map((server) => (
            <div className="server-row" key={server.id}>
              <button type="button" className="server-row__main" onClick={() => void switchServer(server)}>
                <span className="server-row__icon">
                  <Server size={18} />
                </span>
                <span className="server-row__text">
                  <b>{server.name}</b>
                  <em>{server.baseUrl.replace(/^https?:\/\//, '')}</em>
                </span>
                {server.id === active?.id ? (
                  <span className="server-row__active">当前</span>
                ) : busy === server.id ? (
                  <Loader2 size={17} className="spin" />
                ) : (
                  <ChevronRight size={18} className="muted" />
                )}
              </button>
              {server.id !== active?.id && (
                <button
                  type="button"
                  className="icon-btn icon-btn--danger"
                  aria-label={`移除 ${server.name}`}
                  onClick={() => deleteServer(server)}
                >
                  <Trash2 size={16} />
                </button>
              )}
            </div>
          ))}
          <button
            type="button"
            className="btn btn--ghost btn--sm settings-add-server"
            onClick={() => navigate('/connect')}
          >
            <Plus size={15} />
            添加电脑
          </button>
        </div>
      </section>

      {active && (
        <button
          type="button"
          className="btn btn--danger btn--lg disconnect-btn"
          disabled={busy === 'disconnect'}
          onClick={() => void disconnect()}
        >
          {busy === 'disconnect' ? <Loader2 size={18} className="spin" /> : <LogOut size={18} />}
          断开与这台电脑的连接
        </button>
      )}

      <footer className="settings-about">
        <div>NovelCrawler 手机版 v{appVersion}</div>
        <div>
          {active
            ? `电脑端 v${active.version || '未知'} · 配对 API ${active.api}`
            : '未连接电脑 · 离线模式'}
        </div>
        <p>电脑负责下载整理，手机负责阅读。数据只在局域网内传输。</p>
      </footer>
    </div>
  );
}
