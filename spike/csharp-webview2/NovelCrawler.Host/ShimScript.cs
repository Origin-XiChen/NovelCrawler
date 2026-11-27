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
              download: () => call('updater:download'),
              install: () => call('updater:install'),
              onStatus: (callback) => subscribe('updater:status', callback),
            },
          };
          const interactive = 'button,a,input,textarea,select,option,[role="button"],[contenteditable="true"]';
          let dragStart = null;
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
