/**
 * 音量键翻页(仅 Android 原生壳):
 * MainActivity 在 dispatchKeyEvent 里把音量键交给 VolumeKeysPlugin,
 * 只有阅读器明确开启时才拦截,其余场景音量键保持系统行为。
 */
import { Capacitor, registerPlugin, type PluginListenerHandle } from '@capacitor/core';

export interface VolumeKeyEvent {
  direction: 'up' | 'down';
}

interface VolumeKeysPlugin {
  setEnabled(options: { enabled: boolean }): Promise<void>;
  addListener(
    eventName: 'volumeKey',
    listener: (event: VolumeKeyEvent) => void,
  ): Promise<PluginListenerHandle>;
}

const VolumeKeys = registerPlugin<VolumeKeysPlugin>('VolumeKeys');

export async function setVolumeKeysEnabled(enabled: boolean): Promise<void> {
  if (!Capacitor.isNativePlatform()) return;
  try {
    await VolumeKeys.setEnabled({ enabled });
  } catch {
    // 旧安装包没有这个插件,静默忽略
  }
}

export function onVolumeKey(handler: (event: VolumeKeyEvent) => void): () => void {
  if (!Capacitor.isNativePlatform()) return () => {};
  let handle: PluginListenerHandle | null = null;
  let removed = false;
  void VolumeKeys.addListener('volumeKey', handler)
    .then((value) => {
      handle = value;
      if (removed) void value.remove();
    })
    .catch(() => undefined);
  return () => {
    removed = true;
    if (handle) void handle.remove();
  };
}
