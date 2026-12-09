import { App } from '@capacitor/app';
import { Browser } from '@capacitor/browser';
import { Capacitor, registerPlugin } from '@capacitor/core';

export const IS_NATIVE = Capacitor.isNativePlatform();

const RELEASE_API = 'https://api.github.com/repos/Origin-XiChen/NovelCrawler/releases/latest';
/** Dev 通道:列全部 release,允许预发布(prerelease)版本 */
const RELEASES_API = 'https://api.github.com/repos/Origin-XiChen/NovelCrawler/releases?per_page=100';
const APK_PATTERN = /\.apk$/i;

export interface ApkUpdate {
  version: string;
  url: string;
  notes?: string;
}

interface ReleaseAsset {
  name?: string;
  browser_download_url?: string;
}

interface ReleaseInfo {
  tag_name?: string;
  body?: string;
  prerelease?: boolean;
  draft?: boolean;
  assets?: ReleaseAsset[];
}

function versionParts(version: string): number[] {
  return version
    .replace(/^v/i, '')
    .split(/[.+-]/)
    .slice(0, 3)
    .map((part) => Number.parseInt(part, 10) || 0);
}

/**
 * 语义化版本比较,支持 `1.7.9-dev.2` 这类预发布后缀:
 *   1.7.9-dev.1 < 1.7.9-dev.2 < 1.7.9
 * Dev 版靠这个后缀递增,正式版号(1.7.9)不被占用 —— 转正后所有 Dev 用户都能升上去。
 */
function prereleaseParts(version: string): { name: string; num: number } | null {
  const match = version.replace(/^v/i, '').match(/[-+]([a-z]*)\.?(\d*)$/i);
  if (!match) return null;
  return { name: (match[1] || '').toLowerCase(), num: Number.parseInt(match[2] || '0', 10) || 0 };
}

export function compareVersions(a: string, b: string): number {
  const left = versionParts(a);
  const right = versionParts(b);
  for (let i = 0; i < 3; i += 1) {
    const diff = (left[i] || 0) - (right[i] || 0);
    if (diff !== 0) return diff;
  }
  const pa = prereleaseParts(a);
  const pb = prereleaseParts(b);
  if (!pa && !pb) return 0;
  if (!pa) return 1;    // 正式版 > 预发布
  if (!pb) return -1;
  if (pa.name !== pb.name) return pa.name < pb.name ? -1 : 1;
  return pa.num - pb.num;
}

export async function currentAppVersion(): Promise<string> {
  if (!IS_NATIVE) return __APP_VERSION__;
  try {
    const info = await App.getInfo();
    return info.version || __APP_VERSION__;
  } catch {
    return __APP_VERSION__;
  }
}

/**
 * 查最新 APK。
 *
 * includePrerelease=true 时走 Dev 通道:列出全部 release 并允许预发布版本。
 *
 * ⚠️ **不能按列表顺序取第一条**：GitHub 的 /releases 返回顺序并不是按时间
 * （实测 v1.7.10-dev.11 被排到第 9 位，前面全是 dev.9/dev.8…），
 * 按顺序取会一直停在旧版本上。这里统一按版本号降序排，取版本最高的那个。
 */
export async function fetchLatestApk(includePrerelease = false): Promise<ApkUpdate | null> {
  if (!IS_NATIVE) return null;
  const controller = new AbortController();
  const timeout = window.setTimeout(() => controller.abort(), 12000);
  try {
    const url = includePrerelease ? RELEASES_API : RELEASE_API;
    const res = await fetch(url, {
      headers: { Accept: 'application/vnd.github+json' },
      signal: controller.signal,
      cache: 'no-store',
    });
    if (!res.ok) throw new Error(`更新接口返回 ${res.status}`);
    const payload = (await res.json()) as ReleaseInfo | ReleaseInfo[];
    const ranked = (Array.isArray(payload) ? payload : [payload])
      .filter((item) => item && !item.draft)
      .filter((item) => includePrerelease || !item.prerelease)
      .map((item) => ({ item, version: String(item.tag_name || '').replace(/^v/i, '') }))
      .filter((entry) => entry.version)
      .sort((a, b) => compareVersions(b.version, a.version));
    // 只认带手机安装包的那条，且必须是版本最高的：GitHub 顺序不可信（见上）
    const picked = ranked.find((entry) =>
      (entry.item.assets || []).some(
        (asset) => APK_PATTERN.test(asset.name || '') && /mobile/i.test(asset.name || ''),
      ),
    );
    if (!picked) return null;
    const release = picked.item;
    const version = picked.version;
    const local = await currentAppVersion();
    if (compareVersions(version, local) <= 0) return null;
    const asset = (release.assets || []).find(
      (item) => APK_PATTERN.test(item.name || '') && /mobile/i.test(item.name || ''),
    );
    if (!asset?.browser_download_url) {
      throw new Error('最新版本尚未提供 Android 安装包');
    }
    // 死循环防线:release 的 tag 与包内实际版本必须一致。
    // 如果 tag 是 dev.5 但挂的仍是 dev.4 的 APK,用户会"装完还提示更新",
    // 一路循环下去 —— 这种情况宁可先不提示,也不要发一个装不掉的包。
    const assetVersion = (asset.name || '').match(/(\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?)\.apk$/i)?.[1] || '';
    if (assetVersion && compareVersions(assetVersion, version) !== 0) {
      console.warn('[update] 安装包版本与发布不一致,已跳过', { tag: version, asset: assetVersion });
      return null;
    }
    return { version, url: asset.browser_download_url, notes: release.body };
  } finally {
    window.clearTimeout(timeout);
  }
}

export async function openApkDownload(url: string): Promise<void> {
  await Browser.open({ url });
}

/* ------------------------------ 安装 APK ------------------------------ */

interface NativeApkInstaller {
  install(options: { path: string }): Promise<{ ok: boolean; needPermission?: boolean }>;
}

const ApkInstaller = registerPlugin<NativeApkInstaller>('ApkInstaller');

/** 原生安装器可用时，下载完可以直接拉起系统安装界面（否则退回浏览器下载）。 */
export const APK_INSTALL_AVAILABLE = (() => {
  try {
    return Capacitor.isNativePlatform() && Capacitor.isPluginAvailable('ApkInstaller');
  } catch {
    return false;
  }
})();

export function installApk(path: string): Promise<{ ok: boolean; needPermission?: boolean }> {
  return ApkInstaller.install({ path });
}

/* ------------------------------ 下载通道(镜像) ------------------------------ */

export interface ApkChannel {
  id: string;
  name: string;
  /** 拼在 GitHub 资产地址前面的镜像前缀；空 = 直连 */
  prefix: string;
}

export interface ApkChannelProbe extends ApkChannel {
  /** 加上前缀后的完整下载地址 */
  url: string;
  /** true=测到速度；false=确认不可用；null=无法测速(多半被 CORS 拦，浏览器里仍可能能打开) */
  ok: boolean | null;
  /** 字节/秒；0 表示没测到 */
  speed: number;
}

const APK_CHANNELS: ApkChannel[] = [
  { id: 'direct', name: 'GitHub 直连', prefix: '' },
  { id: 'ghproxy', name: 'gh-proxy.com', prefix: 'https://gh-proxy.com/' },
  { id: 'ghfast', name: 'ghfast.top', prefix: 'https://ghfast.top/' },
  { id: 'moeyy', name: 'moeyy', prefix: 'https://github.moeyy.xyz/' },
  { id: 'ghproxynet', name: 'ghproxy.net', prefix: 'https://ghproxy.net/' },
  { id: 'gitproxy', name: 'gitproxy.click', prefix: 'https://gitproxy.click/' },
];

const CHANNEL_STORAGE_KEY = 'nc.update.channel';
// 手机端测速采样策略：
//   桌面端可以开 6 条连接各拉 128KB 取最快，但手机上这么干 6 个通道会互相抢带宽，
//   测出来的秒数和排名都是噪声。这里改成最多 3 条并发 + 单通道「≥400ms 且 ≥128KB」的
//   观察窗口（上限 1.5s / 512KB），并把明显不是安装包的响应（HTML 错误页/限流页）判为不可用。
const PROBE_CONCURRENCY = 3;
const PROBE_MIN_BYTES = 128 * 1024;
const PROBE_MAX_BYTES = 512 * 1024;
const PROBE_MIN_MS = 400;
const PROBE_MAX_MS = 1500;
const PROBE_TIMEOUT_MS = 8000;

export function channelUrl(channel: ApkChannel, url: string): string {
  return channel.prefix ? `${channel.prefix}${url}` : url;
}

export function loadPreferredChannel(): string {
  try {
    return localStorage.getItem(CHANNEL_STORAGE_KEY) || 'auto';
  } catch {
    return 'auto';
  }
}

export function savePreferredChannel(id: string): void {
  try {
    localStorage.setItem(CHANNEL_STORAGE_KEY, id);
  } catch {
    // 隐私模式忽略
  }
}

/** 最多 limit 条并发地跑同一批任务，按原顺序返回结果。 */
async function mapLimited<T, R>(
  list: T[],
  limit: number,
  task: (item: T) => Promise<R>,
): Promise<R[]> {
  const results: R[] = new Array(list.length);
  let cursor = 0;
  const workers = Array.from({ length: Math.max(1, Math.min(limit, list.length)) }, async () => {
    for (;;) {
      const index = cursor;
      cursor += 1;
      if (index >= list.length) return;
      results[index] = await task(list[index]);
    }
  });
  await Promise.all(workers);
  return results;
}

/** APK 是 ZIP：正常响应头两个字节一定是 "PK"。 */
function looksLikeApk(head: Uint8Array): boolean {
  return head.length >= 2 && head[0] === 0x50 && head[1] === 0x4b;
}

/**
 * 单通道测速：Range 取前 512KB，至少观察 400ms 再给速度。
 * 之前的 128KB 采样在手机上太快就读完，耗时被建连抖动主导，快慢通道区分不出来；
 * 另外镜像 200 返回 HTML 错误页会被当成"很快"，这里一并判成不可用。
 */
async function probeChannel(channel: ApkChannel, url: string): Promise<ApkChannelProbe> {
  const target = channelUrl(channel, url);
  const controller = new AbortController();
  const timer = window.setTimeout(() => controller.abort(), PROBE_TIMEOUT_MS);
  try {
    const res = await fetch(target, {
      headers: {
        Range: `bytes=0-${PROBE_MAX_BYTES - 1}`,
        Accept: 'application/octet-stream',
      },
      signal: controller.signal,
      cache: 'no-store',
    });
    if (!res.ok) return { ...channel, url: target, ok: false, speed: 0 };
    const contentType = (res.headers.get('content-type') || '').toLowerCase();
    const reader = res.body?.getReader();
    if (!reader) {
      // 拿不到流（老 WebView）：只能判可用性，不报速度，免得编一个数出来
      const blob = await res.blob().catch(() => null);
      if (!blob || blob.size === 0) return { ...channel, url: target, ok: false, speed: 0 };
      const head = new Uint8Array(await blob.slice(0, 2).arrayBuffer());
      if (!looksLikeApk(head) && contentType.includes('html')) {
        return { ...channel, url: target, ok: false, speed: 0 };
      }
      return { ...channel, url: target, ok: true, speed: 0 };
    }

    const start = performance.now();
    let bytes = 0;
    try {
      for (;;) {
        const elapsed = performance.now() - start;
        if (bytes >= PROBE_MAX_BYTES || elapsed >= PROBE_MAX_MS) break;
        if (bytes >= PROBE_MIN_BYTES && elapsed >= PROBE_MIN_MS) break;
        const chunk = await reader.read();
        if (chunk.done) break;
        const value = chunk.value;
        if (!value || value.byteLength === 0) continue;
        if (bytes === 0) {
          const isHtml = contentType.includes('html') || value[0] === 0x3c; // '<'
          if (!looksLikeApk(value) && isHtml) {
            return { ...channel, url: target, ok: false, speed: 0 };
          }
        }
        bytes += value.byteLength;
      }
    } finally {
      await reader.cancel().catch(() => undefined);
    }

    const seconds = Math.max(0.001, (performance.now() - start) / 1000);
    if (bytes <= 0) return { ...channel, url: target, ok: null, speed: 0 };
    return { ...channel, url: target, ok: true, speed: Math.round(bytes / seconds) };
  } catch (cause) {
    // AbortError=连接超时判不可用；其余(多为 CORS TypeError)标 null 交给用户决定
    const aborted =
      (cause instanceof DOMException && cause.name === 'AbortError') ||
      (cause instanceof Error && cause.name === 'AbortError');
    return { ...channel, url: target, ok: aborted ? false : null, speed: 0 };
  } finally {
    window.clearTimeout(timer);
  }
}

/**
 * 并行(限 3 条)探测各通道速度：Range 取前 512KB，至少观察 400ms。
 * 响应头到了就算可用（真实网络下可能只有几 KB/s），按已读字节给速度；
 * 手机 WebView 受 CORS 限制测不了速的通道标 null 而不是不可用。
 */
export async function probeApkChannels(url: string): Promise<ApkChannelProbe[]> {
  return mapLimited(APK_CHANNELS, PROBE_CONCURRENCY, (channel) => probeChannel(channel, url));
}

/** 按选择解析下载地址：优先用户所选的可用通道，否则最快，最后直连兜底。 */
export function resolveApkUrl(
  probes: ApkChannelProbe[],
  choice: string,
  fallback: string,
): string {
  if (choice !== 'auto') {
    const picked = probes.find((probe) => probe.id === choice);
    if (picked && picked.ok !== false) return picked.url;
  }
  const fastest = probes
    .filter((probe) => probe.ok === true)
    .sort((a, b) => b.speed - a.speed)[0];
  return fastest?.url ?? fallback;
}

/** 通道列表展示顺序：可用的按速度降序，测不了速的居中，不可用的排后。 */
export function sortApkChannels(probes: ApkChannelProbe[]): ApkChannelProbe[] {
  const rank = (probe: ApkChannelProbe) => (probe.ok === true ? 0 : probe.ok === null ? 1 : 2);
  return [...probes].sort((a, b) => rank(a) - rank(b) || b.speed - a.speed);
}

export function formatSpeed(speed: number): string {
  if (speed >= 1024 * 1024) return `${(speed / (1024 * 1024)).toFixed(1)} MB/s`;
  if (speed >= 1024) return `${Math.round(speed / 1024)} KB/s`;
  return `${speed} B/s`;
}
