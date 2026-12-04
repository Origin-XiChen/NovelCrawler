/** 开发者选项：默认关闭，开启后才显示内测功能入口 */
const KEY = 'nc.dev.options';

export function isDevOptionsEnabled(): boolean {
  try {
    return localStorage.getItem(KEY) === '1';
  } catch {
    return false;
  }
}

export function setDevOptionsEnabled(on: boolean): void {
  try {
    localStorage.setItem(KEY, on ? '1' : '0');
  } catch {
    /* 隐私模式下不可写，忽略 */
  }
}
