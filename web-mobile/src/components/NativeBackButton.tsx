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
      if (
        path.startsWith('/read/') ||
        path.startsWith('/book/') ||
        path.startsWith('/comic/') ||
        path.startsWith('/local/')
      ) {
        navigate(-1);
        return;
      }
      if (path === '/settings' || path === '/library') {
        navigate('/home', { replace: true });
        return;
      }
      if (path === '/connect') {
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
