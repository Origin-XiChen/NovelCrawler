/**
 * 阅读器主题联动系统状态栏/导航栏(仅 Android 原生壳):
 * 夜间主题时状态栏跟着变暗,避免亮白条切断沉浸感;旧安装包没有插件时静默忽略。
 */
import { Capacitor, registerPlugin } from '@capacitor/core';

interface SystemBarsPlugin {
  setTheme(options: { color: string; dark: boolean }): Promise<void>;
}

const SystemBars = registerPlugin<SystemBarsPlugin>('SystemBars');

/** color 为系统栏区域底色,dark 表示内容为深色(图标改用浅色)。 */
export async function setSystemBarsTheme(color: string, dark: boolean): Promise<void> {
  if (!Capacitor.isNativePlatform()) return;
  try {
    await SystemBars.setTheme({ color, dark });
  } catch {
    // 旧安装包没有这个插件
  }
}
