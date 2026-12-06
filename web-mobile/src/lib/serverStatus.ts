import { useEffect, useState } from 'react';
import { checkServer } from './api';
import { getActiveServer } from './connection';

/**
 * 电脑在线状态(全局单例轮询)。
 *
 * 手机上"电脑在不在线"是几乎所有操作的共同前提:书架要显示离线标记、书库要禁下载、
 * 同步要说明为什么推不上去。以前各页面各自 try/catch 判断,结果互不一致。
 * 这里统一成一个 15 秒心跳 + 可见性变化立即探测,页面只订阅结果。
 */
export type ServerStatus = 'unknown' | 'checking' | 'online' | 'offline';

const INTERVAL = 15_000;
// 探测本身已经带 4s 超时并会试候选地址，这里只补一次重试：
// 之前 10s×3 次 + 4s 退避要 30 多秒才肯判离线，配对过但电脑关机时界面一直挂着“在线”。
const RETRY_DELAY = 1_500;
const RETRY_TIMES = 1;

let status: ServerStatus = 'unknown';
let timer: number | null = null;
let inflight: Promise<ServerStatus> | null = null;
const listeners = new Set<(value: ServerStatus) => void>();

function publish(next: ServerStatus) {
  if (next === status) return;
  status = next;
  listeners.forEach((fn) => fn(next));
}

/** 立刻探测一次(并发请求共用同一次)',返回最新状态 */
export function refreshServerStatus(): Promise<ServerStatus> {
  const server = getActiveServer();
  if (!server) {
    publish('offline');
    return Promise.resolve('offline');
  }
  if (inflight) return inflight;
  publish(status === 'unknown' ? 'checking' : status);
  inflight = (async () => {
    for (let attempt = 0; attempt <= RETRY_TIMES; attempt += 1) {
      if (await checkServer(server)) {
        publish('online');
        inflight = null;
        return 'online';
      }
      if (attempt < RETRY_TIMES) {
        await new Promise((resolve) => setTimeout(resolve, RETRY_DELAY));
      }
    }
    publish('offline');
    inflight = null;
    return 'offline';
  })();
  return inflight;
}

function startLoop() {
  if (timer !== null) return;
  timer = window.setInterval(() => void refreshServerStatus(), INTERVAL);
}

function stopLoop() {
  if (timer === null) return;
  window.clearInterval(timer);
  timer = null;
}

/** 页面级订阅:挂载时启动心跳,卸载时按引用计数停掉 */
export function useServerStatus(): ServerStatus {
  const [value, setValue] = useState<ServerStatus>(status);
  useEffect(() => {
    listeners.add(setValue);
    startLoop();
    void refreshServerStatus();
    const onVisible = () => {
      if (document.visibilityState === 'visible') void refreshServerStatus();
    };
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      listeners.delete(setValue);
      document.removeEventListener('visibilitychange', onVisible);
      if (listeners.size === 0) stopLoop();
    };
  }, []);
  return value;
}
