import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useRef,
  useState,
  type ReactNode,
} from 'react';

export interface ConfirmOptions {
  title: string;
  message?: string;
  confirmText?: string;
  cancelText?: string;
  /** 危险操作（删除/断开）用红色确认键 */
  danger?: boolean;
}

type ConfirmFn = (options: ConfirmOptions) => Promise<boolean>;

const ConfirmContext = createContext<ConfirmFn | null>(null);

export function useConfirm(): ConfirmFn {
  const confirm = useContext(ConfirmContext);
  if (!confirm) throw new Error('useConfirm 需要在 ConfirmProvider 内使用');
  return confirm;
}

interface PendingRequest extends ConfirmOptions {
  resolve: (ok: boolean) => void;
}

const CLOSE_MS = 170;

/**
 * App 内确认弹层：替代 window.confirm —— 安卓 WebView 的原生弹窗是系统旧样式，
 * 深色模式下很突兀，也无法跟随主题。这里统一成底部弹层，带进出场动效。
 */
export function ConfirmProvider({ children }: { children: ReactNode }) {
  const [pending, setPending] = useState<PendingRequest | null>(null);
  const [closing, setClosing] = useState(false);
  const pendingRef = useRef<PendingRequest | null>(null);
  const closingRef = useRef(false);
  const timer = useRef(0);
  pendingRef.current = pending;

  const confirm = useCallback<ConfirmFn>((options) => {
    // 上一个还没答完就又弹一个：旧的那个按「取消」结算，避免 Promise 悬空
    pendingRef.current?.resolve(false);
    window.clearTimeout(timer.current);
    closingRef.current = false;
    setClosing(false);
    return new Promise<boolean>((resolve) => {
      setPending({ ...options, resolve });
    });
  }, []);

  const settle = useCallback((ok: boolean) => {
    if (closingRef.current) return;
    const current = pendingRef.current;
    if (!current) return;
    closingRef.current = true;
    const finish = () => {
      setPending(null);
      setClosing(false);
      closingRef.current = false;
      current.resolve(ok);
    };
    if (window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) {
      finish();
      return;
    }
    setClosing(true);
    window.clearTimeout(timer.current);
    timer.current = window.setTimeout(finish, CLOSE_MS);
  }, []);

  // 打开时锁住背景滚动；关闭时恢复
  useEffect(() => {
    if (!pending) return;
    const previous = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    return () => {
      document.body.style.overflow = previous;
    };
  }, [pending]);

  // 返回键与 Esc 都按「取消」处理，而不是把页面退回去
  useEffect(() => {
    if (!pending) return;
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault();
        settle(false);
      }
    };
    const onBack = (event: Event) => {
      event.preventDefault();
      settle(false);
    };
    window.addEventListener('keydown', onKey);
    window.addEventListener('nc-native-back', onBack);
    return () => {
      window.removeEventListener('keydown', onKey);
      window.removeEventListener('nc-native-back', onBack);
    };
  }, [pending, settle]);

  useEffect(() => () => window.clearTimeout(timer.current), []);

  return (
    <ConfirmContext.Provider value={confirm}>
      {children}
      {pending && (
        <div
          className={`confirm-backdrop${closing ? ' is-closing' : ''}`}
          role="presentation"
          onClick={() => settle(false)}
        >
          <div
            className={`confirm-sheet${closing ? ' is-closing' : ''}`}
            role="alertdialog"
            aria-modal="true"
            aria-label={pending.title}
            onClick={(event) => event.stopPropagation()}
          >
            <h3 className="confirm-sheet__title">{pending.title}</h3>
            {pending.message && <p className="confirm-sheet__message">{pending.message}</p>}
            <div className="confirm-sheet__actions">
              <button type="button" className="btn btn--ghost" onClick={() => settle(false)}>
                {pending.cancelText || '取消'}
              </button>
              <button
                type="button"
                className={pending.danger ? 'btn btn--danger' : 'btn btn--primary'}
                onClick={() => settle(true)}
              >
                {pending.confirmText || '确定'}
              </button>
            </div>
          </div>
        </div>
      )}
    </ConfirmContext.Provider>
  );
}