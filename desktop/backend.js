const fs = require('node:fs');
const net = require('node:net');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

function findFreePort() {
  return new Promise((resolve, reject) => {
    const server = net.createServer();
    server.unref();
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const address = server.address();
      const port = typeof address === 'object' && address ? address.port : 0;
      server.close(() => (port ? resolve(port) : reject(new Error('无法分配端口'))));
    });
  });
}

/**
 * Electron 壳只保留「连到一个已经跑起来的后端」这一种用法：
 * 正式发布物是 C# 宿主（自带 Kestrel），Python 旧后端已移到 archive/python-legacy。
 * 根目录 `npm run dev` 会先拉起 C# ApiDev，再通过 NOVEL_BACKEND_URL 把地址传进来。
 */
function startBackend() {
  throw new Error(
    'Electron 不再自行启动后端：请用根目录 `npm run dev`（C# ApiDev + Vite + Electron），或直接运行安装版。',
  );
}

async function waitForPing(baseUrl, timeoutMs = 60000) {
  const deadline = Date.now() + timeoutMs;
  let lastError = '';

  while (Date.now() < deadline) {
    try {
      const response = await fetch(`${baseUrl}/api/ping`, {
        signal: AbortSignal.timeout(2000),
      });
      if (response.ok) {
        const data = await response.json();
        if (data && data.ok) return true;
      }
      lastError = `HTTP ${response.status}`;
    } catch (error) {
      lastError = error instanceof Error ? error.message : String(error);
    }
    await new Promise((resolve) => setTimeout(resolve, 350));
  }

  throw new Error(`后端启动超时（${lastError || '无响应'}）`);
}

const killedBackends = new WeakSet();

function killBackend(child) {
  if (!child || !child.pid || child.killed || killedBackends.has(child)) return;
  killedBackends.add(child);
  if (process.platform === 'win32') {
    // 必须同步:before-quit / process.exit 后异步子进程来不及执行,
    // 会留下孤儿后端占用安装目录,导致自动更新安装失败。
    spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], {
      windowsHide: true,
      stdio: 'ignore',
    });
    return;
  }
  child.kill('SIGTERM');
}

function readLogTail(userData, lines = 40) {
  try {
    const file = path.join(userData, 'logs', 'backend.log');
    if (!fs.existsSync(file)) return '';
    const text = fs.readFileSync(file, 'utf8');
    return text.split(/\r?\n/).slice(-lines).join('\n');
  } catch {
    return '';
  }
}

module.exports = { findFreePort, startBackend, waitForPing, killBackend, readLogTail };
