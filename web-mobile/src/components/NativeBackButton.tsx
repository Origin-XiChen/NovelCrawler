import { useEffect } from 'react';
import { useNavigate } from 'react-router-dom';
import { App } from '@capacitor/app';
import { IS_NATIVE } from '../lib/native';

export default function NativeBackButton() {
  const navigate = useNavigate();

  useEffect(() => {
    if (!IS_NATIVE) return;
    let listener: { remove: () => Promise<void> } | null = null;

    void App.addListener('backButton', () => {
      // 弹层（确认框/详情浮层）先接管返回键：关掉弹层而不是退页面
      const vetoed = !window.dispatchEvent(new CustomEvent('nc-native-back', { cancelable: true }));
      if (vetoed) return;
      const path = window.location.hash.replace(/^#/, '').split('?')[0] || '/';
      // 默认回上一页：只要历史栈里还有来路就后退（阅读器、书详情、同步页等都一样）
      const idx = (window.history.state as { idx?: number } | null)?.idx ?? 0;
      if (idx > 0) {
        navigate(-1);
        return;
      }
      // 深链/冷启动没有来路：先落到主页，已在主页才最小化到后台，不直接退出
      if (path !== '/home') {
        navigate('/home', { replace: true });
        return;
      }
      void App.minimizeApp();
    }).then((handle) => {
      listener = handle;
    });

    return () => {
      void listener?.remove();
    };
  }, [navigate]);

  return null;
}
