/**
 * 系统状态栏/导航栏配色(仅 Android 原生壳):
 * 全局跟随系统深浅色;阅读器等页面临时用阅读主题覆盖,离开后回落全局。
 * 旧安装包没有插件时静默忽略。
 */
import { Capacitor, registerPlugin } from '@capacitor/core';

interface SystemBarsPlugin {
  setTheme(options: { color: string; dark: boolean }): Promise<void>;
}

const SystemBars = registerPlugin<SystemBarsPlugin>('SystemBars');

// 与 styles.css :root / prefers-color-scheme 的 --bg 保持一致
const LIGHT_COLOR = '#f7f5f1';
const DARK_COLOR = '#17181a';

let override: { color: string; dark: boolean } | null = null;
let started = false;

function preferredDark(): boolean {
  return window.matchMedia('(prefers-color-scheme: dark)').matches;
}

async function apply(color: string, dark: boolean): Promise<void> {
  if (!Capacitor.isNativePlatform()) return;
  try {
    await SystemBars.setTheme({ color, dark });
  } catch {
    // 旧安装包没有这个插件
  }
}

function applyGlobal(): void {
  if (override) return;
  const dark = preferredDark();
  void apply(dark ? DARK_COLOR : LIGHT_COLOR, dark);
}

/** App 启动时调用一次:系统深色模式下状态栏/导航栏跟随变暗,并随系统切换。 */
export function initSystemBars(): void {
  if (started || !Capacitor.isNativePlatform()) return;
  started = true;
  applyGlobal();
  window
    .matchMedia('(prefers-color-scheme: dark)')
    .addEventListener('change', applyGlobal);
}

/** 阅读器等页面临时接管系统栏颜色,阅读主题优先于全局深浅色。 */
export function overrideSystemBars(color: string, dark: boolean): void {
  override = { color, dark };
  void apply(color, dark);
}

/** 离开接管页面,恢复跟随系统深浅色。 */
export function clearSystemBarsOverride(): void {
  override = null;
  applyGlobal();
}
