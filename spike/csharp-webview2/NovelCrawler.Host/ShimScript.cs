using System.Text.Json;

namespace NovelCrawler.Host;

internal static class ShimScript
{
    public static string Build(string backendUrl, string version, bool packaged)
    {
        return Template
            .Replace("__VERSION_JSON__", JsonSerializer.Serialize(version))
            .Replace("__BACKEND_URL_JSON__", JsonSerializer.Serialize(backendUrl))
            .Replace("__PACKAGED_JSON__", packaged ? "true" : "false");
    }

    private const string Template = """
        (() => {
          if (!window.chrome || !window.chrome.webview) return;
          const version = __VERSION_JSON__;
          const backendUrl = __BACKEND_URL_JSON__;
          const packaged = __PACKAGED_JSON__;
          let seq = 1;
          const pending = new Map();
          const listeners = { 'window:maximized': new Set(), 'updater:status': new Set() };
          const call = (method, args) => new Promise((resolve, reject) => {
            const id = seq++;
            pending.set(id, { resolve, reject });
            window.chrome.webview.postMessage({ id, method, args: args ?? null });
          });
          window.chrome.webview.addEventListener('message', (event) => {
            let message = event.data;
            if (typeof message === 'string') {
              try { message = JSON.parse(message); } catch { return; }
            }
            if (!message || typeof message !== 'object') return;
            if (message.id && pending.has(message.id)) {
              const entry = pending.get(message.id);
              pending.delete(message.id);
              if (message.error) entry.reject(new Error(message.error));
              else entry.resolve(message.result);
              return;
            }
            const set = message.event ? listeners[message.event] : null;
            if (set) set.forEach((callback) => {
              try { callback(message.value); } catch (error) { console.error(error); }
            });
          });
          const subscribe = (name, callback) => {
            listeners[name].add(callback);
            return () => listeners[name].delete(callback);
          };
          window.desktop = {
            isElectron: true,
            platform: 'win32',
            version,
            packaged,
            backendUrl,
            window: {
              minimize: () => call('window:minimize'),
              toggleMaximize: () => call('window:toggle-maximize'),
              close: () => call('window:close'),
              isMaximized: () => call('window:is-maximized'),
              onMaximizedChange: (callback) => subscribe('window:maximized', callback),
            },
            openDir: (name = '') => call('shell:open-dir', { name }),
            pickExe: () => call('dialog:pick-exe'),
            openDataDir: () => call('shell:open-data-dir'),
            notify: (message) => call('app:notify', { message: String(message ?? '') }),
            openExternal: (url) => call('shell:open-external', { url: String(url ?? '') }),
            updater: {
              setPrerelease: (flag) => call('updater:set-prerelease', { flag: Boolean(flag) }),
              getPrerelease: () => call('updater:get-prerelease'),
              check: () => call('updater:check'),
              probe: () => call('updater:probe'),
              download: (channel) => call('updater:download', { channel: channel || '' }),
              install: () => call('updater:install'),
              onStatus: (callback) => subscribe('updater:status', callback),
            },
          };
          const interactive = 'button,a,input,textarea,select,option,[role="button"],[contenteditable="true"]';
          let dragStart = null;
          // WebView2 子窗口铺满客户区，Form 的 WM_NCHITTEST 收不到边缘命中，
          // 因此用 6px 透明覆盖层把边缘拖动转成宿主的原生 resize。
          const EDGE = 6;
          let maximized = false;
          let edgeLayer = null;
          const applyMaximized = (value) => {
            maximized = Boolean(value);
            if (edgeLayer) edgeLayer.style.display = maximized ? 'none' : 'block';
          };
          call('window:is-maximized').then(applyMaximized, () => {});
          listeners['window:maximized'].add(applyMaximized);
          const buildEdgeLayer = () => {
            if (edgeLayer) return;
            edgeLayer = document.createElement('div');
            edgeLayer.id = '__novelcrawler_resize__';
            edgeLayer.style.cssText = 'position:fixed;left:0;top:0;right:0;bottom:0;z-index:2147483647;pointer-events:none;';
            const corner = EDGE * 2;
            const zones = [
              ['top', 'n-resize', 'left:0;right:0;top:0;height:' + EDGE + 'px'],
              ['bottom', 's-resize', 'left:0;right:0;bottom:0;height:' + EDGE + 'px'],
              ['left', 'w-resize', 'top:0;bottom:0;left:0;width:' + EDGE + 'px'],
              ['right', 'e-resize', 'top:0;bottom:0;right:0;width:' + EDGE + 'px'],
              ['top-left', 'nwse-resize', 'left:0;top:0;width:' + corner + 'px;height:' + corner + 'px'],
              ['top-right', 'nesw-resize', 'right:0;top:0;width:' + corner + 'px;height:' + corner + 'px'],
              ['bottom-left', 'nesw-resize', 'left:0;bottom:0;width:' + corner + 'px;height:' + corner + 'px'],
              ['bottom-right', 'nwse-resize', 'right:0;bottom:0;width:' + corner + 'px;height:' + corner + 'px'],
            ];
            for (const [edge, cursor, css] of zones) {
              const zone = document.createElement('div');
              zone.style.cssText = 'position:fixed;pointer-events:auto;cursor:' + cursor + ';' + css;
              zone.addEventListener('mousedown', (event) => {
                if (event.button !== 0 || maximized) return;
                event.preventDefault();
                event.stopPropagation();
                dragStart = null;
                call('window:resize', { edge });
              }, true);
              edgeLayer.appendChild(zone);
            }
            (document.body || document.documentElement).appendChild(edgeLayer);
            applyMaximized(maximized);
          };
          if (document.readyState === 'loading') {
            document.addEventListener('DOMContentLoaded', buildEdgeLayer, { once: true });
          } else {
            buildEdgeLayer();
          }
          const hitTitlebar = (event) => {
            const target = event.target instanceof Element ? event.target : null;
            if (!target || !target.closest('.titlebar')) return false;
            return !target.closest(interactive);
          };
          window.addEventListener('mousedown', (event) => {
            if (event.button !== 0 || !hitTitlebar(event)) { dragStart = null; return; }
            dragStart = { x: event.screenX, y: event.screenY };
          }, true);
          window.addEventListener('mousemove', (event) => {
            if (!dragStart) return;
            if (Math.hypot(event.screenX - dragStart.x, event.screenY - dragStart.y) < 4) return;
            dragStart = null;
            call('window:drag');
          }, true);
          window.addEventListener('mouseup', () => { dragStart = null; }, true);
          window.addEventListener('dblclick', (event) => {
            if (hitTitlebar(event)) call('window:toggle-maximize');
          }, true);
        })();
        """;
}
