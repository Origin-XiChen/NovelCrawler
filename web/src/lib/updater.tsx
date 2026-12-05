import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useState,
  type ReactNode,
} from 'react';
import type { MirrorProbe, UpdaterStatus } from '../types/desktop';

export type UpdatePhase =
  | 'idle'
  | 'dev'
  | 'checking'
  | 'available'
  | 'downloading'
  | 'downloaded'
  | 'not-available'
  | 'error';

export interface UpdateState {
  phase: UpdatePhase;
  version?: string;
  /** 下载进度 0-100（保留一位小数，界面再取整） */
  percent?: number;
  transferred?: number;
  total?: number;
  bytesPerSecond?: number;
  /** 安装包体积（check 阶段就有，用于"212 MB"这类提示） */
  size?: number;
  message?: string;
  /** 发布公告（Markdown） */
  releaseNotes?: string;
  /** 各下载通道测速结果；available 后异步到达 */
  mirrors?: MirrorProbe[];
  /** 正在测速（发现新版自动测一轮，用户也可点「重新测速」） */
  probing?: boolean;
}

interface UpdateContextValue {
  state: UpdateState;
  appVersion: string;
  bridgeAvailable: boolean;
  check: () => void;
  /** 对已发现的升级包重跑一遍通道测速 */
  probe: () => void;
  /** 当前选中的下载通道 id；auto = 自动用测速最快的可用通道 */
  channel: string;
  setChannel: (id: string) => void;
  /** 自动模式下实际会用的通道 id */
  effectiveChannel?: string;
  /** 更新弹窗开关（侧边栏只放简洁卡片，细节都在弹窗里） */
  dialogOpen: boolean;
  openDialog: () => void;
  closeDialog: () => void;
  /** 应用内下载安装包（自建下载器，支持续传，进度只增不减） */
  download: () => void;
  /** 调系统安装器：会退出应用再启动 NSIS 向导 */
  install: () => void;
  /** 兜底：直接在浏览器里打开发布页 */
  openDownloadPage: () => void;
}

/** 发布页地址:手动下载安装包 */
export const RELEASES_URL = 'https://github.com/Origin-XiChen/NovelCrawler/releases';

const UpdateContext = createContext<UpdateContextValue | null>(null);

function reduce(current: UpdateState, event: UpdaterStatus): UpdateState {
  switch (event.type) {
    case 'checking':
      return { ...current, phase: 'checking', message: undefined, mirrors: undefined, probing: false };
    case 'available':
      // 宿主发现新版后会自动开始测速
      return {
        phase: 'available',
        version: event.version,
        message: event.releaseName,
        size: event.size,
        releaseNotes: event.releaseNotes,
        probing: true,
      };
    case 'mirrors':
      return { ...current, mirrors: event.mirrors, probing: false };
    case 'not-available':
      return { phase: 'not-available', version: event.version, probing: false };
    case 'progress':
      return {
        ...current,
        phase: 'downloading',
        percent: event.percent,
        transferred: event.transferred,
        total: event.total || current.size,
        bytesPerSecond: event.bytesPerSecond,
      };
    case 'downloaded':
      return { ...current, phase: 'downloaded', version: event.version, percent: 100 };
    case 'error':
      return { ...current, phase: 'error', message: event.message, probing: false };
    case 'dev':
      return { phase: 'dev', probing: false };
    default:
      return current;
  }
}

export function UpdateProvider({ children }: { children: ReactNode }) {
  const bridge = window.desktop?.updater;
  const [state, setState] = useState<UpdateState>({
    phase: bridge && window.desktop?.packaged ? 'idle' : 'dev',
  });
  const [channel, setChannel] = useState('auto');
  const [dialogOpen, setDialogOpen] = useState(false);
  const openDialog = useCallback(() => setDialogOpen(true), []);
  const closeDialog = useCallback(() => setDialogOpen(false), []);

  useEffect(() => {
    if (!bridge) return;
    return bridge.onStatus((event) => {
      setState((current) => reduce(current, event));
    });
  }, [bridge]);

  const fastest = useMemo(
    () =>
      state.mirrors
        ?.filter((mirror) => mirror.ok)
        .sort((a, b) => b.speed - a.speed)[0]?.id,
    [state.mirrors],
  );
  const effectiveChannel = channel === 'auto' ? fastest : channel;

  const check = useCallback(() => {
    if (!bridge) {
      setState({ phase: 'dev' });
      return;
    }
    setChannel('auto');
    setState({ phase: 'checking' });
    void bridge.check();
  }, [bridge]);

  const probe = useCallback(() => {
    if (!bridge) return;
    setState((current) => ({ ...current, probing: true }));
    void bridge.probe();
    // 兜底：万一宿主没回 mirrors 事件，20 秒后把按钮恢复可点
    window.setTimeout(() => {
      setState((current) => (current.probing ? { ...current, probing: false } : current));
    }, 20000);
  }, [bridge]);

  const download = useCallback(() => {
    if (!bridge) return;
    void bridge.download(effectiveChannel);
  }, [bridge, effectiveChannel]);

  const install = useCallback(() => {
    if (!bridge) return;
    void bridge.install();
  }, [bridge]);

  const openDownloadPage = useCallback(() => {
    const open = window.desktop?.openExternal;
    if (open) void open(RELEASES_URL);
    else window.open(RELEASES_URL, '_blank', 'noopener,noreferrer');
  }, []);

  const value = useMemo(
    () => ({
      state,
      appVersion: window.desktop?.version ?? 'dev',
      bridgeAvailable: Boolean(bridge),
      check,
      probe,
      channel,
      setChannel,
      effectiveChannel,
      dialogOpen,
      openDialog,
      closeDialog,
      download,
      install,
      openDownloadPage,
    }),
    [
      state,
      bridge,
      check,
      probe,
      channel,
      effectiveChannel,
      dialogOpen,
      openDialog,
      closeDialog,
      download,
      install,
      openDownloadPage,
    ],
  );

  return <UpdateContext.Provider value={value}>{children}</UpdateContext.Provider>;
}

export function useUpdate(): UpdateContextValue {
  const ctx = useContext(UpdateContext);
  if (!ctx) throw new Error('useUpdate must be used inside UpdateProvider');
  return ctx;
}
