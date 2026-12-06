# Python 旧实现归档（archive/python-legacy）

> **这里不是发布物的一部分，也不参与构建。** 保留它只为三件事：查历史行为、做 API 契约比对、临时跑一次旧后端。

## 为什么在这里

安装版自 1.7.13 起是 **C# 宿主（WebView2）+ 内置 Kestrel 后端**，发布链路（`.github/workflows/release.yml`）
不再安装 Python、不再跑 PyInstaller、不再打包 `backend/` 目录。原来的 Python 后端在 2026-12-06 整体移到这里。

## 目录内容

| 路径 | 说明 |
| --- | --- |
| `gui_server.py` | 旧后端（HTTP + 全部 `/api/*` 路由），C# 实现的语义基线 |
| `novel/` | 旧业务模块（书源、下载、导出、漫画、OPDS、配对、TLS、sshd、隧道、诊断） |
| `server_entry.py` / `main.py` / `start.py` / `start.bat` / `desktop.py` / `window2.py` | 旧的源码运行入口与 pywebview 窗口 |
| `NovelCrawler.spec` / `NovelCrawlerBackend.spec` / `build_exe*.bat` / `tools/build-backend.mjs` | 旧的 PyInstaller 打包链（已停用） |
| `requirements.txt` | 旧后端的 Python 依赖 |
| `m2/` | 旧契约比对工具与结果（`routes.json`、`python.json` vs `csharp.json`） |
| `tools/gen_pinyin_index.py` | **仍在用**：给 C# 后端重新生成拼音反查索引 |

## 想临时跑旧后端

```bash
cd archive/python-legacy
python -m venv .venv && .venv/Scripts/pip install -r requirements.txt
.venv/Scripts/python gui_server.py --port 8899
```

注意：数据目录用 `NOVEL_DATA_DIR` 指到临时目录，**不要**碰真实的用户数据。

## 版本号

旧后端曾用 `novel/__init__.py` 的 `__version__` 参与 CI 版本门禁；该门禁已改为只读四个
`package.json`（根 / web / web-mobile / desktop），所以这里的版本号已经**不参与发布**，改不改都行。
