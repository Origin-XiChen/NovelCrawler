import { Component, Suspense, useEffect, type ReactNode } from 'react';
import { RefreshCw } from 'lucide-react';
import { Outlet, useLocation } from 'react-router-dom';
import { Sidebar } from './Sidebar';
import { TitleBar } from './TitleBar';
import { UpdateDialog } from './UpdateDialog';

const TITLES: Record<string, string> = {
  '/': '概览',
  '/search': '搜索',
  '/shelf': '书架',
  '/tasks': '下载任务',
  '/files': '文件',
  '/comic': '漫画',
  '/read': '阅读',
  '/mobile': '手机连接',
  '/recommend': '推荐',
  '/sources': '书源',
  '/subscriptions': '订阅',
  '/opds': 'OPDS',
  '/verify': '验证中心',
  '/settings': '设置',
};

class PageBoundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  state = { failed: false };

  static getDerivedStateFromError() {
    return { failed: true };
  }

  render() {
    if (!this.state.failed) return this.props.children;
    return (
      <div className="empty" role="alert">
        <div className="empty__title">页面加载失败</div>
        <button type="button" className="btn" onClick={() => window.location.reload()}>
          <RefreshCw size={15} />重新加载
        </button>
      </div>
    );
  }
}

export function AppShell() {
  const { pathname } = useLocation();

  useEffect(() => {
    document.title = `${TITLES[pathname] ?? 'NovelCrawler'} · NovelCrawler`;
  }, [pathname]);

  return (
    <div className="app">
      <TitleBar />
      <Sidebar />
      <main className="content">
        <PageBoundary key={pathname}>
          <Suspense fallback={<div className="skeleton" style={{ height: 188 }} role="status" aria-label="正在加载" />}>
            <Outlet />
          </Suspense>
        </PageBoundary>
      </main>
      <UpdateDialog />
    </div>
  );
}
