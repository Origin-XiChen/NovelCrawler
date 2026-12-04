(() => {
  const $ = (id) => document.getElementById(id);

  const menu = $('menu');
  const menuBtn = $('menuBtn');
  const minBtn = $('minBtn');
  const closeBtn = $('closeBtn');
  const installBtn = $('installBtn');
  const browseBtn = $('browseBtn');
  const cancelBtn = $('cancelBtn');
  const pathInput = $('pathInput');
  const status = $('status');
  const statusText = $('statusText');
  const statusMeta = $('statusMeta');
  const statusBar = status ? status.querySelector('.status-bar') : null;
  const statusBarFill = statusBar ? statusBar.firstElementChild : null;
  const versionText = $('version');
  const optShortcut = $('optShortcut');
  const optStartMenu = $('optStartMenu');
  const optLaunch = $('optLaunch');

  const tauri = window.__TAURI__;
  const invoke = (command, args) => {
    if (!tauri || !tauri.core || typeof tauri.core.invoke !== 'function') {
      return Promise.reject(new Error('当前不是安装向导运行环境'));
    }
    return tauri.core.invoke(command, args);
  };
  const listen = (event, handler) => {
    if (!tauri || !tauri.event || typeof tauri.event.listen !== 'function') {
      return Promise.resolve(() => {});
    }
    return tauri.event.listen(event, handler);
  };

  let appInfo = { version: '', defaultPath: '', dryRun: false };
  let installPath = '';
  let installing = false;
  let finished = false;
  let currentPercent = 0;
  let creepCeiling = 0;
  let elapsedTimer = 0;

  // 内层 NSIS 只在解压阶段写真实百分比（installing:N），其余阶段按权重折算。
  const stageWeights = {
    preparing: 2,
    stopping: 4,
    uninstalling: 7,
    installing: 10,
    configuring: 94,
    done: 99,
  };

  function setPercent(value) {
    const target = Math.max(0, Math.min(100, Math.round(value)));
    if (target > currentPercent) currentPercent = target;
    if (!statusBar || !statusBarFill) return;
    statusBar.classList.add('determinate');
    statusBarFill.style.width = `${currentPercent}%`;
  }

  function startElapsed() {
    stopElapsed();
    const startedAt = Date.now();
    const update = () => {
      const seconds = Math.max(1, Math.round((Date.now() - startedAt) / 1000));
      if (statusMeta) statusMeta.textContent = `已用 ${seconds} 秒 · 通常需要 1~2 分钟`;
      // 解压大文件期间没有新百分比时缓慢爬升，避免进度条长时间静止。
      if (installing && creepCeiling > currentPercent) setPercent(currentPercent + 1);
    };
    update();
    elapsedTimer = window.setInterval(update, 1000);
  }

  function stopElapsed() {
    if (elapsedTimer) {
      window.clearInterval(elapsedTimer);
      elapsedTimer = 0;
    }
    if (statusMeta) statusMeta.textContent = '';
  }

  function setMenu(open) {
    menu.hidden = !open;
    menuBtn.classList.toggle('active', open);
  }

  function setStatus(kind, message) {
    if (kind === 'hidden') {
      status.hidden = true;
      return;
    }
    status.hidden = false;
    status.className = `status ${kind}`;
    statusText.textContent = message;
  }

  function setPath(value) {
    installPath = value;
    pathInput.value = value;
    pathInput.title = value;
  }

  function closeWindow() {
    if (installing) return;
    document.querySelector('.window').classList.add('closing');
    window.setTimeout(() => void invoke('quit'), 140);
  }

  function normalizePath(raw) {
    let value = raw.trim();
    if (value.length > 3) {
      value = value.replace(/[\\/]+$/, '');
    }
    return value;
  }

  function validatePath(value) {
    if (!value) return '请填写安装位置';
    const drive = /^[a-zA-Z]:[\\/]/.test(value);
    const unc = /^[\\/]{2}[^\\/]+[\\/][^\\/]+/.test(value);
    if (!drive && !unc) return '请填写完整的安装路径';
    if (/^[a-zA-Z]:[\\/]?$/.test(value) || /^[\\/]{2}[^\\/]+[\\/][^\\/]+[\\/]?$/.test(value)) {
      return '不能直接安装到磁盘或共享的根目录';
    }
    const rest = value.slice(2);
    if (/[<>"|?*\u0000-\u001f]/.test(rest) || rest.includes(':')) {
      return '安装路径包含无效字符';
    }
    return '';
  }

  async function init() {
    try {
      const info = await invoke('app_info');
      appInfo = info;
      versionText.textContent =
        `v${info.version} · 小说与漫画阅读器` + (info.dryRun ? ' · 演示模式' : '');
      setPath(info.defaultPath || '');
      if (info.dryRun) {
        document.body.classList.add('demo');
      }
    } catch (error) {
      versionText.textContent = '无法读取版本信息，仍可手动填写安装位置';
      console.error(error);
    } finally {
      installBtn.disabled = false;
      installBtn.focus();
    }
  }

  menuBtn.addEventListener('click', (event) => {
    event.stopPropagation();
    if (installing) return;
    setMenu(menu.hidden);
  });

  menu.addEventListener('click', (event) => event.stopPropagation());

  document.addEventListener('click', () => setMenu(false));

  document.addEventListener('keydown', (event) => {
    if (event.key !== 'Escape') return;
    if (!menu.hidden) {
      setMenu(false);
    } else if (!installing) {
      closeWindow();
    }
  });

  minBtn.addEventListener('click', () => void invoke('minimize'));

  closeBtn.addEventListener('click', () => closeWindow());

  cancelBtn.addEventListener('click', () => closeWindow());

  browseBtn.addEventListener('click', async () => {
    if (installing) return;
    try {
      const picked = await invoke('pick_folder');
      if (picked) {
        setPath(picked);
        if (!status.hidden && status.classList.contains('error')) {
          setStatus('hidden');
        }
      }
    } catch (error) {
      setStatus('error', String(error));
    }
  });

  pathInput.addEventListener('input', () => {
    installPath = pathInput.value;
    pathInput.title = pathInput.value;
  });

  pathInput.addEventListener('keydown', (event) => {
    if (event.key === 'Enter') {
      event.preventDefault();
      void startInstall();
    }
  });

  async function startInstall() {
    if (installing || finished) return;

    const target = normalizePath(installPath);
    const problem = validatePath(target);
    if (problem) {
      setStatus('error', problem);
      pathInput.focus();
      return;
    }
    setPath(target);

    installing = true;
    setMenu(false);
    installBtn.disabled = true;
    installBtn.textContent = '正在安装…';
    menuBtn.disabled = true;
    pathInput.disabled = true;
    browseBtn.disabled = true;
    cancelBtn.disabled = true;
    closeBtn.disabled = true;
    currentPercent = 0;
    creepCeiling = 0;
    if (statusBar) statusBar.classList.remove('determinate');
    setStatus('running', '正在准备安装包…');
    setPercent(stageWeights.preparing);
    startElapsed();

    let unlisten = null;
    try {
      unlisten = await listen('install:status', (event) => {
        const payload = event && event.payload;
        if (!payload) return;
        const message = payload.message;
        if (message) setStatus('running', message);
        if (typeof payload.percent === 'number') {
          setPercent(payload.percent);
          creepCeiling = Math.min(92, Math.max(currentPercent, Math.round(payload.percent)) + 6);
        } else if (typeof stageWeights[payload.stage] === 'number') {
          setPercent(stageWeights[payload.stage]);
          creepCeiling = currentPercent;
        }
      });
    } catch (error) {
      console.error(error);
    }

    try {
      await invoke('install', {
        options: {
          path: target,
          createShortcut: optShortcut.checked,
          createStartMenu: optStartMenu.checked,
          launchAfter: optLaunch.checked,
        },
      });

      installing = false;
      finished = true;
      setPercent(100);
      stopElapsed();
      const demo = Boolean(appInfo.dryRun);
      const launch = optLaunch.checked;
      setStatus(
        'success',
        demo
          ? '演示完成：未写入任何文件'
          : launch
            ? '安装完成，正在启动 NovelCrawler'
            : '安装完成',
      );
      installBtn.textContent = '安装完成';
      installBtn.disabled = true;
      cancelBtn.textContent = '关闭';
      cancelBtn.disabled = false;
      closeBtn.disabled = false;
      if (!demo && launch) {
        window.setTimeout(closeWindow, 2200);
      }
    } catch (error) {
      installing = false;
      stopElapsed();
      setStatus('error', String(error));
      installBtn.disabled = false;
      installBtn.textContent = '重试安装';
      menuBtn.disabled = false;
      pathInput.disabled = false;
      browseBtn.disabled = false;
      cancelBtn.disabled = false;
      closeBtn.disabled = false;
    } finally {
      if (unlisten) unlisten();
    }
  }

  installBtn.addEventListener('click', () => void startInstall());

  void init();
})();