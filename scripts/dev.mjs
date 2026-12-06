import fs from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const NPM = process.platform === 'win32' ? 'npm.cmd' : 'npm';
const PORT = Number(process.env.NOVEL_DEV_BACKEND_PORT || 8765);
const BACKEND = `http://127.0.0.1:${PORT}`;
const VITE = 'http://127.0.0.1:5173/';
const children = [];

function resolveDotnet() {
  const candidates = [
    process.env.NOVEL_DOTNET,
    process.platform === 'win32' && process.env.USERPROFILE
      ? path.join(process.env.USERPROFILE, '.dotnet', 'dotnet.exe')
      : null,
    'dotnet',
  ];
  for (const candidate of candidates) {
    if (!candidate) continue;
    if (path.isAbsolute(candidate)) {
      if (fs.existsSync(candidate)) return candidate;
      continue;
    }
    const probe = spawnSync(candidate, ['--version'], { windowsHide: true });
    if (probe.status === 0) return candidate;
  }
  throw new Error('未找到 dotnet：请安装 .NET 10 SDK，或设置 NOVEL_DOTNET');
}

async function ping(url) {
  try {
    const response = await fetch(url, { signal: AbortSignal.timeout(1200) });
    return response.ok;
  } catch {
    return false;
  }
}

async function waitFor(url, timeoutMs, label) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (await ping(url)) return;
    await new Promise((resolve) => setTimeout(resolve, 300));
  }
  throw new Error(`${label} 启动超时：${url}`);
}

function run(command, args, options = {}) {
  const child = spawn(command, args, {
    cwd: ROOT,
    stdio: 'inherit',
    ...options,
  });
  children.push(child);
  return child;
}

function shutdown(code = 0) {
  for (const child of children) {
    try {
      if (process.platform === 'win32' && child.pid) {
        spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], {
          windowsHide: true,
          stdio: 'ignore',
        });
      } else {
        child.kill('SIGTERM');
      }
    } catch {
      /* 进程可能已退出 */
    }
  }
  process.exit(code);
}

process.on('SIGINT', () => shutdown(0));
process.on('SIGTERM', () => shutdown(0));

try {
  const backendReady = await ping(`${BACKEND}/api/ping`);
  if (backendReady) {
    console.log(`[dev] 复用已运行的后端 ${BACKEND}`);
  } else {
    // 后端是 C#（NovelCrawler.ApiDev 只跑 Kestrel，不开窗口），Python 旧后端已归档。
    const dotnet = resolveDotnet();
    const apiDev = path.join(ROOT, 'spike', 'csharp-webview2', 'NovelCrawler.ApiDev', 'NovelCrawler.ApiDev.csproj');
    const dataDir = path.join(ROOT, '.tmp-dev-data');
    console.log(`[dev] 启动 C# 后端：${dotnet} run --project ${path.relative(ROOT, apiDev)} --port ${PORT}`);
    const backend = run(dotnet, [
      'run',
      '--project', apiDev,
      '-c', 'Debug',
      '--',
      '--port', String(PORT),
      '--data-dir', dataDir,
      '--app-version', 'dev',
    ]);
    backend.on('exit', (code) => {
      if (code !== null && code !== 0) {
        console.error(`[dev] 后端异常退出（${code}）`);
        shutdown(1);
      }
    });
    // 首次启动要 restore + 编译，给足时间
    await waitFor(`${BACKEND}/api/ping`, 180000, 'C# 后端');
  }

  console.log('[dev] 启动 Vite…');
  run(NPM, ['run', 'dev', '-w', 'web'], {
    shell: process.platform === 'win32',
    env: { ...process.env, NOVEL_DEV_BACKEND_URL: BACKEND },
  });
  await waitFor(VITE, 45000, 'Vite');

  console.log('[dev] 启动 Electron…');
  const electron = run(NPM, ['run', 'dev', '-w', 'desktop'], {
    shell: process.platform === 'win32',
    env: {
      ...process.env,
      VITE_DEV_SERVER_URL: VITE,
      NOVEL_BACKEND_URL: BACKEND,
    },
  });
  electron.on('exit', (code) => shutdown(code ?? 0));
} catch (error) {
  console.error(`[dev] ${error instanceof Error ? error.message : error}`);
  shutdown(1);
}
