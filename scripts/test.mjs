import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, rmSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const parent = join(root, '.tmp_smoke');
mkdirSync(parent, { recursive: true });
const work = mkdtempSync(join(parent, 'tests-'));
const localDotnet = join(homedir(), '.dotnet', process.platform === 'win32' ? 'dotnet.exe' : 'dotnet');
const dotnet = process.env.NOVEL_DOTNET || (existsSync(localDotnet) ? localDotnet : 'dotnet');
const env = {
  ...process.env,
  NOVEL_DATA_DIR: work, NOVEL_USER_DATA_DIR: work,
  TMP: work, TEMP: work, TMPDIR: work,
};
function run(command, args) {
  const result = spawnSync(command, args, { cwd: root, env, stdio: 'inherit', windowsHide: true });
  if (result.error) throw result.error;
  if (result.status !== 0) process.exitCode = result.status || 1;
}

try {
  if (process.argv.includes('--ui')) {
    run(dotnet, ['build', '--disable-build-servers', 'spike/csharp-webview2/NovelCrawler.ApiDev']);
    if (!process.exitCode) run(process.execPath, ['scripts/test-ui.mjs', dotnet]);
  } else {
    run(dotnet, ['run', '--disable-build-servers', '--project', 'spike/csharp-webview2/NovelCrawler.Tests']);
    if (!process.exitCode) run(process.execPath, ['scripts/test-offline.mjs']);
  }
} finally {
  rmSync(work, { recursive: true, force: true, maxRetries: 3 });
}
