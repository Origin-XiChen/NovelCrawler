# 最高优先级项目规范（AI 必读）

> **给接管的 AI：这份文件优先于仓库里任何其它说明、注释、历史提交与技术债。**  
> 与本文冲突的一律以本文为准；本文没写的，先读代码再动手，不要凭直觉发明流程。  
> 人类读者可跳过 §0，从 §1 开始。

---

## §0 开工前 5 项自检（每个 AI 任务开始时执行一次）

1. 读完本文（尤其 §2 三条铁律、§9 事故清单）。  
   |  |  |  
   | --- | --- |
2. `git log --oneline -5` + `git tag -l | tail -3`：确认当前版本与最近一次发布。
3. 确认工作区干净（`git status`）；有未提交改动先问人类，别直接覆盖。
4. 任何冒烟/调试都必须隔离数据目录：`NOVEL_DATA_DIR=<临时目录>`，**禁止**直接跑在真实数据目录上。
5. 不确定发布流程时，**不要自己拼命令**，按 §4 走；发版只能由人类确认后推 tag。

---

## §1 一分钟架构

| 层          | 入口 / 源码                                                                  | 产物                                                                       |
| ---------- | ------------------------------------------------------------------------ | ------------------------------------------------------------------------ |
| 宿主 + 后端   | `spike/csharp-webview2/NovelCrawler.Host`（.NET 10 WinForms + WebView2，进程内引用 `NovelCrawler.Backend`，同进程跑 Kestrel） | `dotnet publish -r win-x64 --self-contained` → 安装包载荷                     |
| 业务模块       | `spike/csharp-webview2/NovelCrawler.Backend/*`（书源、下载、导出、漫画、OPDS、配对、TLS、sshd、隧道、诊断、更新） | 同上（**无独立后端进程**）                                                          |
| 安装器        | `spike/csharp-webview2/installer/`（Tauri 2 自绘向导 + 内嵌经典 NSIS + 载荷）         | `NovelCrawler-Setup-X.Y.Z.exe`（发布主路径）                                   |
| 桌面 UI      | `web/`（React 19 + TS + Vite，**HashRouter**）                              | `static/app/`，宿主以 `/app/` 托管                                             |
| 手机 Web     | `web-mobile/`（React 19 + TS + Vite，HashRouter）                           | `static/mobile-app/`（`/m/`）                                              |
| Android    | `web-mobile` + Capacitor 7，原生插件在 `web-mobile/android/app/src/main/java/` | `static/mobile-app-native/` → APK                                        |
| 旧路线（归档）   | `archive/python-legacy/`（`gui_server.py` + `novel/*.py` + PyInstaller）、`desktop/`（Electron 壳） | **不参与构建与发布**，只供查阅/契约比对                                             |

前后端同源、单端口：C# 宿主一个进程同时托管全部 `/api/*` 与静态站点（`/app`、`/m`、经典页面、`/downloads`、`/icon`），没有 Python 子进程。桌面路由是 `#/` 形式：真实地址是 `/app/#/read?file=xxx`，直接访问 `/app/read` 会掉回首页。

> **Python 已退出主路径（2026-12-06）**：安装包是自包含 .NET，运行期不需要 Python；`archive/python-legacy` 只是参考实现。看旧行为去那里读，**不要**把新功能写进 Python。

---

## §2 三条铁律（违反即事故）

1. **发版只走 tag，发布交给 CI。**  
   `git tag vX.Y.Z && git push origin vX.Y.Z` → `.github/workflows/release.yml` 校验五处版本号后构建并发布。  
   本地**不要**手工用 `gh release create` 造 release（本机 `npm run build:installer` 只用于自测）。
2. **机密与运行数据禁止入库。**  
   不得提交：`web-mobile/android/release.keystore`、`keystore.properties`、`*.keystore`、`tls/`（含 CA 私钥）、`sshd/host_rsa`、`reading_progress.json`、`config.json`、`bookshelf.json`、`mobile_devices.json`、任何令牌/密码/配对码。  
   新增任何落盘文件，**同时**补 `.gitignore`。
3. **不许关沙箱、不许放宽鉴权。**  
   禁止 `--no-sandbox`、`sandbox:false`、`nodeIntegration:true`、`contextIsolation:false`。  
   鉴权模型：仅本机回环默认可信；局域网/手机必须带 `Authorization: Bearer <配对令牌>`。  
   匿名白名单**只有** `/api/ping`、`/api/mobile/ping`、`/api/mobile/pair/confirm`，不得扩大。  
   自签证书的指纹固定（`web-mobile/src/lib/pinned.ts`）不得降级成"长期忽略证书"；二维码里的 `pin` 是信任根，校验失败必须断开。

---

## §3 版本号：四处 + 锁文件必须完全一致

```
package.json               (根，workspace 版本)
web/package.json
web-mobile/package.json
desktop/package.json       (Electron 壳仍在本地调试用，保留同号)
package-lock.json          其中的 "version" 字段（约 5~6 处）
```

`novel/__init__.py` 的 `__version__` **已不参与发布门禁**（随 Python 归档，仅历史参考）；CI 只校验上面四处。

- tag 必须是小写 `vX.Y.Z`。**大写 `V` 不匹配 CI 的 `v*` 过滤器，会静默不触发**（真实事故，见 §9）。
- Android versionCode 由 `web-mobile/android/app/build.gradle` 从根 `package.json` 自动算：`major*10000 + minor*100 + patch`，不要手写死。
- 提交信息格式：`发布 X.Y.Z: 一句话主题`，正文 2~4 条要点。

---

## §4 发布流程（唯一正确路径）

**桌面端（自动更新依赖它）**

1. 五处版本号 + `package-lock.json` 同步 → 提交（`发布 X.Y.Z: ...`）。
2. `git tag vX.Y.Z && git push origin main && git push origin vX.Y.Z`。
3. 等 CI `Release` 成功，产物必须齐三个：`latest.yml`、`NovelCrawler-Setup-X.Y.Z.exe`、`*.exe.blockmap`。  
   缺 `latest.yml` = **所有老用户的自动更新失效**（真实事故，见 §9）。

**手机端（CI 自动构建签名 APK）**

tag 推送后 CI 的 `android` job 用仓库 secrets 生成 `release.keystore`/`keystore.properties`，执行 `npm run apk:release -w web-mobile`，并把 `NovelCrawler-Mobile-X.Y.Z.apk` 上传到同一 release，**无需手工构建**。仅当 CI android job 故障时才本机兜底：

```bash
export JAVA_HOME="C:/Program Files/Android/openjdk/jdk-21.0.8"   # 必须 ≥21 且 <24；路径失效时换本机可用 JDK 21
export ANDROID_HOME="C:/Users/XiChen/AppData/Local/Android/Sdk"
npm run apk:release -w web-mobile
gh release upload vX.Y.Z <apk>#NovelCrawler-Mobile-X.Y.Z.apk --clobber
```

- 产物命名是约定：`NovelCrawler-Setup-X.Y.Z.exe`、`NovelCrawler-Mobile-X.Y.Z.apk`。App 内更新按"文件名含 `Mobile` 且以 `.apk` 结尾"匹配。
- 上传后核对：`gh release view vX.Y.Z --json assets`，并确认 `gh release list` 里该版本 `isLatest=true`。
- **发版策略（用户要求，2026-10-28 起默认执行）**：
  凡改动**需要真机验证**（连接链路、配对、离线包导入、SSH、扫码等），一律先发 **Dev 预发布**，
  由用户测过再转正；无需验证的纯修复/文档改动才可以直接发正式版。
  发 Dev 版的完整动作 = 推 tag → 等 CI → 上传 APK → `gh release edit vX.Y.Z --prerelease`。
  **Dev 用预发布后缀递增**：`1.7.9-dev.1 → .2 → .3`，正式版号 `1.7.9` 始终留给转正（semver 里 `1.7.9 > 1.7.9-dev.N`，转正后 Dev 用户能正常升上去）。
  每轮 Dev 只改后缀，五个版本号 + tag 同步，CI 正常构建；转正时把所有版本号改成 `1.7.9` 并 `--prerelease=false`。
- **Dev 预发布**：CI 默认建正式 release；要发 Dev 版，CI 成功后执行
  `gh release edit vX.Y.Z --prerelease`。此时 `/releases/latest` 与桌面 `allowPrerelease=false`
  都看不到它，只有开了 Dev 通道的客户端能收到。
- **`BUNDLE_VERSION` 是协议版本，两端必须同步**：改后端就得同步 `web-mobile/src/lib/offline/transfer.ts` 的
  `SUPPORTED_BUNDLE_VERSION` 与 `localImport.ts` 的 `BUNDLE_VERSION`，否则手机会报"离线包版本过新"拒绝导入；
  同时它已进后端缓存键，改它才会真正重打缓存。
- **桌面构建链**：`release.yml` 的顺序是「`npm run build:web` / `build:mobile` → `installer/build-installer.ps1`（.NET publish + Tauri 向导 + NSIS）→ `scripts/make-update-info.mjs`」。
  **不跑 PyInstaller，不进 `desktop/` 的 electron-builder**；`npm run dist` 已删除，本机要打包用 `npm run build:installer`。
- **更新逻辑只在一处**：C# 的 `NovelCrawler.Backend/Update/UpdateService.cs`。`desktop/updates.js`、`updater.js` 是 Electron 旧壳的遗留（仅本地调试窗口会用到），改更新行为时别只改一边。
- **不要依赖 GitHub release 列表顺序**：`/releases` 的返回顺序实测会出现新版本排在旧版本之后（dev.11 排第 9）。
  任何"取第一条"的写法都会卡在旧版本上，必须按版本号排序或全量比大小。`releases.atom` 的顺序是正常的。
- **APK 版本必须等于 tag**：上传前核对文件名里的版本（手机端会校验，不一致直接不提示更新）。
  历史事故：tag 升到 dev.5 但资产仍挂着 dev.4 的 APK，用户装完版本没变 → 反复提示更新，像死循环。
- **发布署名**：Release 作者由令牌决定。仓库配了 `RELEASE_TOKEN`（Origin-XiChen 的 PAT，需 `repo` 权限）时
  作者显示为本人，否则回退 `GITHUB_TOKEN`（作者是 `github-actions[bot]`，正文仍有「发布：Origin-XiChen」署名）。
  **门禁只警告不阻断**——曾把它写成正式版硬失败，而仓库 secrets 为空，等于把整条发布链路卡死。
- **转正**：`gh release edit vX.Y.Z --prerelease=false`（必要时 `gh release edit vX.Y.Z --latest`）。

---

## §5 依赖与产物

- **能用标准库就用标准库**；确需第三方时优先 NuGet 里维护活跃、体积小的包（现在只有 AngleSharp / BouncyCastle / FxSsh / OpenCvSharp / QRCoder / SIPSorcery / SkiaSharp / WebView2）。
- 新增 C# 依赖只改对应 `.csproj`（`NovelCrawler.Backend` 或 `Host`）；**新增原生库要确认自包含发布会带上**，`installer/pack.ps1` 有 `$required` 断言兜底。
- 新增嵌入资源（json/图片）记得在 csproj 加 `<EmbeddedResource>`，运行时按 `NovelCrawler.Backend.Resources.<文件名>` 读取。
- `static/app`、`static/mobile-app*` 是**构建产物**，不要手改；改样式去 `web/` 或 `web-mobile/`。
- 数据目录解析在后端 `BackendPaths`（`--data-dir` / `NOVEL_USER_DATA_DIR` / 安装态 `%APPDATA%\NovelCrawler`）；测试一律传 `--data-dir` 临时目录，不要写死路径。
- **拼音反查索引是生成物**：`Backend/Resources/pinyin_index.json`，由 `archive/python-legacy/tools/gen_pinyin_index.py` 从旧 `ALIAS_MAP` 生成；给 `Fuzzy.cs` 加全新书名的汉字时要重跑，否则该书名只能靠英文别名命中。

---

## §6 构建环境（真实可用值，别照抄别处）

```bash
# 桌面/安卓构建
export JAVA_HOME="C:/Program Files/Java/jdk-21"   # 必须正好 21：Capacitor 的 source/target 是 21
# 本机现装的 jdk-17 / jdk-24 都不能打 APK：17 报「无效的源发行版：21」，24 被 Gradle 8.11 拒绝
# CI 的 android job 用 setup-java 21；本机要出 APK 需先装 Temurin 21（或让 CI 出包）
export ANDROID_HOME="C:/Users/XiChen/AppData/Local/Android/Sdk"  # 缺了报 SDK location not found

# 前端构建（报 “esbuild ... Access is denied” 时必读）
# esbuild 会在临时目录建文件再删除；本仓库路径含中文，esbuild 认不出中文 TMP，会退回 %TEMP%，
# 而那里删除会被拦（沙箱/安全软件）→ 构建在最后一步失败，且 static/app 已被清空。
# 解法：给一个纯 ASCII 且位于工作区内的联接目录，再把它设成 TMP：
#   cmd: mklink /J C:\nc-tmp2 "<仓库>\.tmp-esbuild"
#   export TMP="C:/nc-tmp2" TEMP="$TMP" TMPDIR="$TMP"
# 本机已建好 C:\nc-tmp2 → .tmp-esbuild（该目录已进 .gitignore）。

# cap sync（会被安全删除钩子卡死时）
export NODE_OPTIONS="" CODEBUDDY_SAFE_DELETE_ENABLED=0
```

- `web-mobile/vite.config.ts` 的 `manualChunks` **不能删**：它是绕"单 chunk >1MB 触发 esbuild 临时文件 Access denied"的补丁。
- 桌面工具链：**.NET 10 SDK**（`global.json` 钉 `10.0.100` + `rollForward: latestFeature`；本机无 PATH 时用 `~/.dotnet/dotnet.exe`）、Node 20+；打安装包还要 **Rust（Tauri 向导）** 与 **NSIS**（`macensis` 找不到时 `choco install nsis`）。
- 标准入口：根目录 `npm run dev` = C# ApiDev 后端（8765）+ Vite（5173）+ Electron 窗口；`npm run dev:host` = 构建前端后启动真实 C# 宿主。

---

## §7 已弃置 / 半弃置（别往这些地方加功能）

| 对象                                                                  | 状态                                                             |
| ------------------------------------------------------------------- | -------------------------------------------------------------- |
| `archive/python-legacy/`（`gui_server.py`、`novel/*.py`、`main.py`、`start.*`、`*.spec`、`build_exe*.bat`） | Python 旧后端与 PyInstaller 链路，**已归档，不参与构建**；只读参考，不要再改功能 |
| `desktop/`（Electron 壳 `main.js`/`preload.js`/`updater.js`）              | 仅本地调试窗口；electron-builder 打包配置已移除，**发布物是 C# 宿主**             |
| `static/index.html`                                                 | 经典单页已下线，但仍是 `reader.html` 的**生成源**；改样式后重跑 `scripts/build-reader.py`（注意会带入未发布的主题改版） |
| `static/reader.html`、`reader-core.js`                               | 经典阅读器窗口，**生成物勿手改**；新 UI 在 `web/src/pages/Reader.tsx`           |
| `static/mobile.html`                                                | 扫码默认入口（`/mobile`），与新 `/m/` 并存；`static/direct.html` 是它的生成物，重跑 `scripts/build-direct.py` |
| `sw.js`                                                             | 已被新 UI 主动注销，不要再接                                               |

---

## §8 事故清单（都是真实发生过的，别再踩）

1. **用错发布脚本**：拿 PyInstaller 时代的脚本发了 zip，缺 `latest.yml` → 全体用户自动更新失效。发布只认 §4。
2. **tag 打成大写 `V1.7.0`**：CI 过滤器是 `v*`，静默不触发，误以为"发布没生效"。
3. **漏同步 `package-lock.json`**：五处 package.json 改了，锁文件还是旧版本。
4. **把 `sshd/host_rsa` 提交进公开仓库**：主机私钥泄露，只能 `filter-branch` 重写历史 + 重新生成。
5. **本机跑 `electron-builder` 打包 NSIS**：稳定报 `Exit code: 2`，产物只有 0.4MB。**这是已知现象，不要在本机排查**，交给 CI。
6. **不要再用 electron-updater 下载/安装**：它的 `download-progress` 在分段续传重试时会从 0 重报（"下满又归零"），`quitAndInstall` 被取消或文件占用时静默失败（"重启还是旧版"）。桌面端现用自己的 `desktop/updates.js`（HTTPS + Range 续传 + sha256 校验 + 调系统安装器）。
7. **`/api/mobile/ping` 崩溃会让手机显示"这个地址没有响应"**：TCP 能连上但服务端一个字节不回（`ERR_EMPTY_RESPONSE`）。排查时先看服务端日志有没有 traceback，别一头扎进网络/防火墙。
8. **在真实数据目录跑冒烟**：污染 `config.json` / 书架。一律 `NOVEL_DATA_DIR` 隔离。
9. **本机 `electron-builder --win nsis` 必失败**（makensis 成功，随后运行安装包生成卸载器时报
   「Error writing temporary file」）。本机自测改用 `npx electron-builder --win --dir`，
   产出 `release/win-unpacked/NovelCrawler.exe` 直接运行；正式安装包一律交给 CI。

---

## §9 版本进度

> 只记录**已发布的事实**，不写计划。每条四行：状态（含发布证据）/ 新增 / 修复 / 风险遗留。

### 1.7.33 — 2026-12-24
- 状态：已发布（正式版，用户确认直接正式版）。CI success（windows 9m41s + android 2m37s 双 job），四产物齐全（`latest.yml` 355B + `NovelCrawler-Setup-1.7.33.exe` 94,439,424B + blockmap 98,419B + `NovelCrawler-Mobile-1.7.33.apk` 6,652,780B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.33，作者 `Origin-XiChen`；CI 另附 `playwright-driver.zip` 43,266,506B
- 新增：测试入口 `npm test`（`NovelCrawler.Tests` + `scripts/test-offline.mjs`）与 `npm run test:ui`（`scripts/test-ui.mjs` 无头端到端）；`Download/DownloadTarget.cs` 同名同源不同链接按 URL SHA256 摘要区分输出文件（默认名冲突时用 `[hash]` 后缀），EPUB 注释/TXT 来源行写入归属标识；桌面端阅读器/漫画/手机连接路由懒加载 + `PageBoundary` 错误边界；`/api/shelf` 新增 `download_active`，缺失数按 `dl_written` 计算
- 修复：手机端 IndexedDB 写入事务化（`storeBundle`/`updateProgress`/`markUploaded`/`removeBookData` 原子提交，防半截写入与复活已删书）；离线包导入前 `checkBundle` 校验章节/页数齐全（缺章拒绝覆盖可用书）；重新分章按标题顺序映射旧进度（同名章节不错位）；同步/上传/后台下载检测 `samePairing`，切换配对后中止并提示；进度合并 `mergeChapterMap`，后端旧设备不回退标题/位置、章节表 `MaxChapters` 截断；EPUB 断点校验 `bookKey`/来源/章节，失败保留旧 EPUB 与断点；TXT 无标记整本兜底、`ParseMarked` 去 BOM、半截尾章与缺章重排；书架本地文件按来源+链接匹配（旧收藏仅唯一匹配时沿用标题）；OPDS/下载任务与运行数据补 `.gitignore`
- 风险遗留：按用户要求直接发正式版，未单独发 Dev 真机验证（离线导入/同步/配对切换、下载文件归属与断点恢复为本机单测/无头端到端验证）；同名同源不同链接的旧下载文件仍按来源+标题唯一匹配，冲突时需重新下载；`test:ui` 依赖本机 Edge/Playwright 与 .NET 10

### 1.7.32 — 2026-12-16
- 状态：已发布（正式版，用户确认直接正式版）。CI success（windows 9m05s + android 2m49s 双 job），四产物齐全（`latest.yml` 355B + `NovelCrawler-Setup-1.7.32.exe` 94,426,624B + blockmap 98,350B + `NovelCrawler-Mobile-1.7.32.apk` 6,651,467B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.32，作者 `Origin-XiChen`；CI 另附 `playwright-driver.zip` 43,266,506B
- 新增：本地占位封面兜底（`Download/Covers.cs`：SkiaSharp 生成 300x420 PNG，渐变背景 + 书名首字 + 折行书名，哈希取色相，无网络/内嵌封面时落 `.covers` 缓存）；TXT 续传旁路 `<书名>.txt.chapters.json` 记录已确认字节长度，整本完成后清理
- 修复：TXT/EPUB 补齐缺失章后章节顺序错乱（TXT 尾章顺序追加、缺失旧章先暂存再整文件按序号重排；EPUB 按 idx 去重重排并改 `.partial.json` 原子写）；TXT 强杀/断电留下的半截章节被误判为已完成（按旁路长度回截）；同书/同漫画新下载与旧任务并发写同一文件（旧任务含运行中先中止并等待退出，`Obsolete` 防回写书架）；暂停状态被进度落盘覆盖回 `downloading`（进度/暂停/停止共用锁，终态不写）；恢复任务 payload 缺失时 resume 卡成 `running` 空壳（改为 409 并移除任务与持久化）；`JsonPathLite` 数字索引 int 溢出；`TaskLogStore.List` 遇 null 项 500；`SnapshotJob` 状态无锁读写与失败残留 zip；`MobileAuth` 未自增 `Attempts` 死代码
- 风险遗留：按用户要求直接发正式版，未单独发 Dev 真机验证（续传重排、半截截断、占位封面、任务取消竞态为本机 mock 端到端/单测验证）；TXT 分块重排依赖现行 `【章节】第N章` 标记格式；占位封面中文字体依赖系统字体（Microsoft YaHei，缺失时退回默认字体）

### 1.7.31 — 2026-12-16
- 状态：已发布（正式版）。CI success（windows 9m30s + android 2m3s 双 job），四产物齐全（`latest.yml` 355B + `NovelCrawler-Setup-1.7.31.exe` 94,423,040B + blockmap 98,431B + `NovelCrawler-Mobile-1.7.31.apk` 6,651,458B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.31，作者 `Origin-XiChen`；CI 另附 `playwright-driver.zip` 43,266,506B
- 新增：下载状态持久化（`Download/DownloadStateStore.cs`）：任务记录 `state/done/total/current/payload`，启动 `RestorePersisted` 恢复为 `paused`（`NeedWorker=true`），继续时小说按已有章节/TXT、EPUB 按 `.partial.json`、漫画 `ResumeRestored` 跳过已完成话补齐；漫画 `.partial.json` 记录 `source/comic_id` 元信息；抓取自适应限速（`Download/AdaptiveRate.cs` + `HttpFetcher` `pace`/限流回调/`Retry-After`）：连续成功提速、429/503 降速并动态调节在途池；书架/漫画区新增 `paused` 状态、断点徽章、继续下载按钮
- 修复：暂停或杀进程重启后重新下载会从头开始/丢进度的问题；修复 `HtmlBookParser` 目录中重复「最新章节」整页兜底块导致章节顺序错乱（同 URL 只保留最后一次）；`HttpFetcher` 与漫画连接统一接入验证 Cookie 与限流回调
- 风险遗留：下载任务状态文件（`download_tasks.json`）已加入 `.gitignore`，升级/备份时需连同数据目录保留；自适应提速上限依赖站点容忍度，高频 429 时仍会退回保守间隔；前端状态为静态构建产物，旧客户端需更新安装包才能看到暂停徽章

### 1.7.30 — 2026-12-15
- 状态：已发布（正式版）。CI success（windows 9m44s + android 2m29s 双 job），四产物齐全（`latest.yml` 355B + `NovelCrawler-Setup-1.7.30.exe` 94,417,920B + blockmap 98,386B + `NovelCrawler-Mobile-1.7.30.apk` 6,651,464B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.30，作者 `Origin-XiChen`；CI 另附 `playwright-driver.zip` 43,266,506B
- 新增：Cimoc 移植漫画源 `tencent`（腾讯动漫，`Comic/TencentComics.cs`，源自 `Tencent.java @891eb3f7`，GPL-3.0）：iPhone UA 访问 `m.ac.qq.com` 搜索/目录，章节页 `data` 混淆串先求值 `window["no"+"nce"]` 表达式（自研 JsArithmetic 支持算术/位运算/Math.*/charCodeAt/substring/parseInt/三元）再按 `\d+[a-zA-Z]+` 逆序删段后 Base64 解 JSON 取 `picture[].url`，解析失败重试 3 次；`dongmanmanhua`（咚漫漫画，`Comic/DongManManHua.cs`，源自 `WebtoonDongManManHua.java @891eb3f7`）：静态搜索/目录 + `div.paginate` 自动翻页 + 按 `episode_no` 排阅读序、章节 `div#_imageList img[data-url]`；另含搜索页同名折叠选源、验证中心修复、规则 `origin` 来源标注（见 `7fef92b`）
- 修复：验证中心保存 Cookie 清同站点待验证项、待验证列表按有效记录覆盖过滤、删除接受 URL/裸 host、旧记录日期回退 ts、自动验证需存在浏览器内核；小说多源搜索同名结果折叠并可选来源；Cimoc 移植规则补 `origin` 元数据
- 风险遗留：Cimoc 49 源中多数已停运/停放（dmzj1 跳转失效、qimiaomh/manganel/mh160 停放、webtoon 403），仅腾讯动漫与咚漫实测可用；腾讯章节 nonce 表达式为随机变体，极少数新构造可能解码失败（已有 3 次重试兜底）；两源依赖站点改版风险

### 1.7.29 — 2026-12-15
- 状态：已发布（正式版）。CI success（windows 8m12s + android 2m34s 双 job），四产物齐全（`latest.yml` 355B + `NovelCrawler-Setup-1.7.29.exe` 94,409,728B + blockmap 98,301B + `NovelCrawler-Mobile-1.7.29.apk` 6,651,458B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.29，作者 `Origin-XiChen`；CI 另附 `playwright-driver.zip` 43,266,506B
- 新增：内置漫画源 `bunmanhua`（Bun漫画/包子新版/G社，覆盖 `m.baozimh.one` 与 `m.g-mh.org`；搜索 `/s?q=`、目录详情页 `data-mid` + `v2.apikk.top/api/manga/get?mode=all`、章节图 `v2.apikk.top/api/v2/chapter/getinfo`，后端解码 `J7r…nQ` 混淆串：去 `kD`/`W4s` 固定段三段重排 → 字符表替换 → 7 字符分组奇数反转 → base64url JSON，图床按 `line==2` 选 `c-nd2-1.6wm.top`/`c-nd3-1.6wm.top`）；内置漫画源 `haoduoman`（好多漫，静态搜索/目录 + 章节 `params` 做 Base64→[16B IV][AES-128-CBC/PKCS7] 解密，密钥 hex `355626526f52254a6640704a50796446`，图片来自 `s1.bzcdn.net`）
- 修复：原包子漫画旧域名触发防护挑战不可直连，由 Bun漫画提供同源新版替代；章节图片 JS/加密混淆导致无法抓取
- 风险遗留：大树漫画 packer 已解出但 `p3.byteimg.com` 图片 403 domain forbidden 未接入；漫画160 图床 `mangafiles.com` DNS 失效未接入；新源依赖第三方站点模板/接口/图床，结构或域名变更可能失效

### 1.7.28 — 2026-12-15
- 状态：已发布（正式版）。CI success（windows + android 双 job），四产物齐全（`latest.yml` 355B + `NovelCrawler-Setup-1.7.28.exe` 94,405,632B + blockmap 98,285B + `NovelCrawler-Mobile-1.7.28.apk` 6,651,460B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.28，作者 `Origin-XiChen`；CI 另附 `playwright-driver.zip` 43,266,506B
- 新增：Cimoc 地址修正默认订阅扩至 7 条（海外 raw.githubusercontent 直链改 `cdn.jsdmirror.com` 镜像；新增 GitHub 修复版 `1074655144/cimoc-source`、社区维护 `qzj1472/Venera-Cimoc-ziyong`、最新合集 `PFPT/CimocPlus` 157 源）；`ComicSubs.Load` 对旧 `comic_subs.json` 一次性迁移（替换旧海外直链、按 URL 去重补 3 条新默认订阅、保留自建订阅）；地址修正状态文案区分「当前地址均为最新」与未收录源数量；内置规则包子漫画 base 改 `cn.baozimhcn.com`、CC漫画改 `m.ccmh16.com`
- 修复：海外订阅直链国内不可达导致无法同步；旧数据不会自动拿到新增 GitHub 维护订阅；`cdn.jsdelivr.net` 在部分网络不可达（改用 `cdn.jsdmirror.com`）
- 风险遗留：订阅依赖第三方镜像（jsdmirror/PFPT/qzj 仓库）持续可用；内置源包子漫画旧域名触发防护挑战需验证中心过盾；Bun漫画/好多漫等新源见后续（未随本版发布）

### 1.7.27 — 2026-12-15
- 状态：已发布（正式版）。CI success（windows 9m14s + android 2m12s 双 job），四产物齐全（`latest.yml` 355B + `NovelCrawler-Setup-1.7.27.exe` 94,403,072B + blockmap 98,387B + `NovelCrawler-Mobile-1.7.27.apk` 6,651,463B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.27，作者 `Origin-XiChen`；CI 另附 `playwright-driver.zip` 43,266,506B
- 新增：验证中心 Cookie 接入全部主抓取链路（`HttpFetcher` 小说搜索/下载/书源测试、`ComicHttp`/`CopyGet`/`FetchImage` 漫画请求与图片、`CoverStore` 封面、`OpdsClient`/`OpdsTasks` OPDS），401/403 自动用已验证 Cookie + 验证时 UA 重试，成功刷新 `last_ok`，仍失败或缺失则清理并登记待验证；Cookie 匹配支持 cookie domain 与父子域回退；新增 `POST/GET /api/verify_check`（`VerifyStore.CheckAll` 逐条真实请求复检，失效标 `invalid` 并重新待验证），验证页「重新体检」按钮改为真实体检并展示有效/失效/过期与失效原因；新增 `CopyBlockGuard`（`copymanga_guard.json` 持久化 210 + 封禁关键词后的 1 小时冷却，冷却期请求快速失败不触网）、`/api/comic_sources` 返回 `copy_cooldown` 与备注提示、`POST /api/comic_clear_cooldown`、保存新代理自动解除冷却；漫画页顶部冷却横幅（剩余时间/站点原话/清除按钮），收藏更新检查失败显示原因
- 修复：验证中心此前只在 EPUB 在线阅读生效、其余链路遇 403 直接失败且不登记待验证；`/api/verify_capability` 内置驱动来源误显示为数据目录；漫画收藏批量检查失败被提示成「没有发现新更新」
- 风险遗留：验证中心自动浏览器通过 Cloudflare 弹窗流程未实际弹窗验证（手动粘贴 Cookie 链路已端到端验证）；拷贝漫画线上封禁冷却仅用持久化文件 + mock 验证，未真实撞拷贝接口；验证中心对新启用的其它抓取链路依赖 Cookie 实际有效性，失效后需用户重新粘贴或体检

### 1.7.26 — 2026-12-15
- 状态：已发布（正式版，用户确认直接正式版）。CI success（windows 9m8s + android 2m17s 双 job），四产物齐全（`latest.yml` 355B + `NovelCrawler-Setup-1.7.26.exe` 94,397,952B + blockmap 98,333B + `NovelCrawler-Mobile-1.7.26.apk` 6,651,438B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.26，作者 `Origin-XiChen`；CI 另附 `playwright-driver.zip` 43,266,506B
- 新增：小说/漫画下载断点状态持久化到书架与收藏（`dl_state/dl_total/dl_written/dl_failed/dl_missing/dl_mode` 等），异常截断、取消或部分失败后可在书架与漫画收藏/「已下载」看到「未下载完 · 缺 N 章/话」并点「继续下载」；新增 `POST /api/comic_resume`（按收藏/已下载目录元数据重拉目录、跳过已完成话，活跃任务冲突返回 409）；EPUB 未完成保留 `.partial.json`；漫画 `.partial.json`/`meta.json` 增加书名/来源/漫画 ID；小说源新增并启用新笔趣阁BBB、笔趣阁5200、笔趣阁镜像Biquche、八一中文网（停用实测失效源），漫画源新增动漫啦 `dongmanla`（搜索/目录/`all.html` 全页图片）
- 修复：`HtmlBookParser.ParseToc` 整页兜底同一 URL 只保留最后一次出现，解决笔趣阁5200 顶部「最新章节」重复块导致目录顺序错乱；漫画续传时全部话已完成却因未产出新 PDF 误报「全部话下载失败」；笔趣阁镜像Biquhua 响应不稳定默认停用
- 风险遗留：按用户要求直接发正式版、未逐项真机验证（书架/漫画续传按钮、断点徽章、新源真实网络稳定性）；新源依赖第三方站点结构，改版或限流可能失效；笔趣阁镜像Biquche/八一中文网正文为模板聚合内容，质量参差

### 1.7.23 — 2026-12-09
- 状态：已发布（正式版，用户拍板跳过 Dev 直发）。CI success（windows 10m10s + android 2m1s 双 job），四产物齐全（`latest.yml` 356B + Setup 130,165,248B + blockmap 135,905B + Mobile APK 6,643,441B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.23，作者 `Origin-XiChen`
- 新增：本地 TXT 导入三级分章（`【章节】`标记 → 通用标题（第N章/回/卷、Chapter N、序章/番外等，带误判过滤）→ 无标题按 9000 字在段落边界分段），单章超 14000 字二次切开并标（1/n）；TXT 详情页新增「重新分章」（用保留的原文件重跑解析，旧进度按章节标题映射到新目录）；阅读设置新增「翻页动画」三档（平移 / 翻书 3D / 无）
- 修复：翻页右边缘漏出下一页文字（分页宽度改用 `getBoundingClientRect` 小数并用实测列距 `scrollWidth/pages` 作平移步长，消除列宽取整的累积错位）；章节加载无超时导致断网/电脑睡眠时一直转圈（加 15s 超时与重试，翻页动画中忽略连点）；去掉翻页轨道 `will-change`、窗口加 `contain: paint`，避免几十屏宽多栏轨道合成超大纹理导致低端机卡死；重排时禁用过渡并跳过无变化的 transform
- 风险遗留：按用户要求直接发正式版、未逐项真机验证（翻书动画、重新分章、15s 超时、低端机渲染）；分章规则对特殊排版的 TXT 仍可能误判，可用「重新分章」重跑

### 1.7.22 — 2026-12-09
- 状态：已发布（正式版）。CI success（windows+android 双 job），四产物齐全（`latest.yml` 356B + Setup 130,150,912B + blockmap 135,190B + Mobile APK 6,641,623B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.22，作者 `Origin-XiChen`
- 新增：手机端「推荐」页与底栏入口（网文按书源题材筛选、轻小说接 OPDS 十种榜单，可加入电脑书架或导入本地阅读）；手机端应用更新改为原生下载后调系统安装器（新增 `ApkInstallerPlugin`、`REQUEST_INSTALL_PACKAGES` 与 `FileProvider` 路径，缺安装授权时跳设置页）；桌面推荐/分页样式改用 `--surface-1` / `--on-brand`，修复暗色模式白卡片与选中态对比度
- 修复：OPDS 下载失败按源站 5xx / 404 / 断网给不同提示（`opds.wol.moe` 的 epub 接口当前 500 属站点故障）
- 风险遗留：推荐数据依赖书源首页栏目与 OPDS 源站结构，源站改版会失效；应用内安装需系统「安装未知应用」授权，真机授权流程未在本文件留下验证记录

### 1.7.21 — 2026-12-08
- 状态：已发布（正式版）。CI success（windows+android 双 job），四产物齐全（`latest.yml` 356B + Setup 130,183,168B + blockmap 137,049B + Mobile APK 6,638,379B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.21，作者 `Origin-XiChen`
- 新增：推荐页（网文分类 / 轻小说 OPDS 榜单）、阅读器滚动翻页双模式、书架搜索分页、书签百分比与改名删除，由 dev.1 转正；后端接口由 C# 实现（`/api/recommend_web`、`/api/recommend_light`、`/api/discover`、`/api/bookmarks_all`），运行期不依赖 Python
- 修复：无（手机端连接状态与更新通道测速沿用 1.7.20 修复）
- 风险遗留：转正以用户确认为准，未逐项收集真机验证结论

### 1.7.21-dev.1 — 2026-12-07
- 状态：Dev 预发布（CI success，windows+android 双 job 通过，四产物齐全：`latest.yml` 374B + Setup 130,170,880B + blockmap 136,583B + Mobile APK 6,638,422B，APK 文件名版本与 tag 一致）；`--prerelease` 已置，latest 仍指向 1.7.20
- 新增：合并 PR #4——推荐页（网文按书源首页栏目/题材标签分类、轻小说接 OPDS 十种榜单）、阅读器滚动/翻页双模式与按视口自适应分页、书架与搜索结果分页、书签记录章节+百分比并支持改名/删除、首页最近书签与新书发现；C# 后端补齐 `/api/recommend_web`、`/api/recommend_light`、`/api/discover`、`/api/bookmarks_all`，`/api/notes` 扩展 `bookmark_rename`、`bookmark_del` 与 scroll/name/chapter/book/mode 字段
- 修复：旧整数书签读取时自动升级；合并冲突把 PR 新增的 Python 文件归档到 `archive/python-legacy/`（仅参考实现，不参与构建），HomePage 保留 1.7.20 的真实连接状态（心跳三态）
- 风险遗留：推荐/书签均需真机验证，先发 Dev 预发布

### 1.7.20 — 2026-12-06
- 状态：已发布（正式版）。CI success（windows+android 双 job），四产物齐全（`latest.yml` 356B + Setup 130,180,608B + blockmap 136,373B + Mobile APK 6,635,244B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.20，作者 `Origin-XiChen`
- 新增：首页与设置页连接状态跟随 15s 心跳，电脑离线显示「电脑未响应」并可一键重连；离线时不再发起进度同步与设备列表请求；`checkServer` 主地址失败后探测候选地址并自动切换；手机端通道测速改为「限 3 条并发 + 至少 400ms/512KB 观察窗口」并过滤镜像 200 返回的 HTML 错误页
- 修复：「有配对记录就算已连接」的假在线状态；单次超时 10s→4s、心跳重试 3 次→2 次，电脑关机场景更快落到离线；旧版 128KB 一次采样被建连抖动主导导致快慢通道分不清
- 风险遗留：心跳与测速表现依赖真机网络环境，未逐项记录验证结论

### 1.7.19 — 2026-12-06
- 状态：已发布（正式版）。CI success（windows+android 双 job），四产物齐全（`latest.yml` 356B + Setup 130,165,760B + blockmap 135,868B + Mobile APK 6,634,848B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.19，作者 `Origin-XiChen`
- 新增：拼音反查改由 C# 内置索引实现（78 条 `EmbeddedResource`，运行期不再依赖 pypinyin），`ha li bo te` / `santi` 等输入恢复命中中文书名；摄像头扫码组件缺失的报错改为 OpenCvSharp 语义；开发入口改为 C# ApiDev，CI 版本门禁改为只读四个 `package.json`
- 修复：拼音搜索失效；报错仍提示 `pip install` 的旧文案；仓库误入库的临时测试产物与过期构建缓存（补全 `.gitignore`）
- 风险遗留：拼音反查索引是生成物，给 `Fuzzy.cs` 新增含全新书名的汉字时需重跑 `archive/python-legacy/tools/gen_pinyin_index.py`；Python 旧后端已整体归档到 `archive/python-legacy/`，不再参与构建

### 1.7.18 — 2026-12-05
- 状态：已发布（正式版，用户拍板跳过 Dev 直发）。CI success（windows+android 双 job），四产物齐全（`latest.yml` + Setup 130,181,632B + blockmap + Mobile APK 6,634,824B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.18，作者 `Origin-XiChen`
- 新增：电脑「手机连接」页拆成 7 个独立页签（局域网扫码 / 热点接力 / 公网穿透 / 任意网络直连 / 手机同步 / 安全通道 / 离线手机包），同步状态与本地书、内建 SSH/自签 HTTPS/连接体检/OpenSSH 转发各自成区；热点页内嵌局域网开关并按 HTTPS scheme 生成地址；穿透页临时与自定义隧道共用一张扫码配对卡；手机返回键改为回历史上一页（无历史回落首页，首页才最小化）；手机导入/内容源下载的书新增「传到电脑」，电脑「手机同步」收进书库；OPDS 轻小说源转正（去 Dev 门禁，设置页新增「内容源」入口，默认源 `opds.wol.moe/zh_CN` 预置）；更新下载测速改 128KB×6 并行分块采样（剔除建连/302 耗时），更新弹窗新增「重新测速」按钮（C# `updater:probe` IPC + 手机端读数窗口修正）
- 修复：书架头部标题/操作区挤压布局；C# 宿主 `/api/mobile/sync/upload` 的 30MB 默认请求体上限（改为 1GB+1MB，大书不再 413）；`SettingsPage` OPDS 入口原先只藏在开发者选项里
- 风险遗留：按用户要求直接发正式版、未逐项真机验证（返回键、OPDS 下载、书回传、桌面新页签均已本机无头冒烟）；手机端 OPDS 搜索 0 条属源站行为

### 1.7.17 — 2026-12-05
- 状态：已发布（正式版，用户确认转正）。CI success（windows+android 双 job），四产物齐全（`latest.yml` + Setup 130,142,208B + blockmap + Mobile APK 6,634,552B，APK 文件名版本=tag），`prerelease=false`，`/releases/latest` = v1.7.17
- 新增：更新下载 6 连接并行分块（默认 6、`NOVELCRAWLER_UPDATE_CONNECTIONS` 可调 1~12、≥4MB 启用；本地 mock 130MB 17.2s→3.6s 即 4.8x；`{part}.json` 跨重启/跨通道续传、不支持 Range 回退单流、慢通道换道，详见 dev.4 条目）；安装器同目录升级提速 205.2s→18.3s（dev.3）；C# 宿主补齐 17 个后端接口 + 安卓暗色启动屏（dev.2）；系统栏跟随系统深浅色（dev.1）
- 修复：手机连接 CORS 根因——手机 WebView 源 `https://localhost` 跨源 fetch 全被浏览器拦截，表现为「所有候选地址都不通」（dev.1）；`/api/sync_status` 未同步时 `elapsed` 巨值、sid 为空时缺书源仓库同步字段（dev.2）；校验失败删 `.part` 时句柄未关误报「文件被占用」（dev.4）
- 风险遗留：转正以用户确认为准，未逐项收集真机验证结论；弱网/代理镜像下多连接更新下载的稳定性待日常使用观察

### 1.7.17-dev.4 — 2026-12-05
- 状态：Dev 预发布（CI success，windows+android 双 job 通过，四产物齐全：`latest.yml` + Setup + blockmap + Mobile APK，APK 文件名版本与 tag 一致）；`--prerelease` 已置，latest 仍指向 1.7.16
- 新增：**更新下载多连接并行分块**（C# 宿主 `UpdateService.cs`）——默认 6 连接，`NOVELCRAWLER_UPDATE_CONNECTIONS` 可覆盖 1~12，仅 ≥4MB 启用、块 ≥2MB；本地 mock 实测 130MB：单连接 17.2s → 并行约 3.6s（4.8x）。断点续传状态进 `{part}.json`（各块已收字节，1s 落盘容 1MB 滞后；预分配后以字节**和**判定完成，不看文件长度），支持跨重启/跨通道续传与旧单连接 `.part` 前缀折算接手；通道回 200（不支持 Range）自动回退单流；单块失败立即取消其余块；慢通道 15s 低于 16KB/s 自动换道
- 修复：校验失败删除 `.part` 时读句柄未先关闭，Windows 上误报「文件被另一个进程使用」，掩盖真实的「下载内容不是有效的安装包 / 校验失败」
- 风险遗留：真实 GitHub CDN（302→`objects.githubusercontent.com`）已实测 6 块并行推进（Range 跨跳转保留）；本机到 GitHub 总带宽仅 ~170-260KB/s，提速倍率与弱网/代理镜像下的稳定性需真机验证

### 1.7.17-dev.3 — 2026-12-05
- 状态：Dev 预发布（CI success，windows+android 双 job 通过，四个产物齐全：`latest.yml` + Setup + blockmap + Mobile APK，APK 文件名版本与 tag 一致）；latest 仍指向 1.7.16
- 新增：无（只做了安装提速，安装包体积未动）
- 修复：**同目录升级慢（3 分钟级）**——旧逻辑升级时先让旧卸载器整目录删除 591 个文件（Defender 逐文件扫描）、等 `~nsu*` 消失（最长 180s），再原样重写全部文件；现在同目录升级（有 `.novelcrawler` 接管标记）跳过旧卸载器，就地覆盖并 `SetOverwrite ifnewer` 跳过时间戳未变的文件。本地冒烟：全新 29.9s / 旧逻辑升级 205.2s / 新逻辑升级 18.3s（无变化）、19.3s（部分文件变化，被删文件全部恢复）；601 文件齐全、启动存活、卸载干净（目录+注册表）。换目录升级与 Electron 旧版目录（无标记）仍走原「执行旧卸载器 + 等待」路径
- 风险遗留：真机升级（wizard 外壳 + 老版本覆盖安装）未实测，需用户确认升级耗时与完整性

### 1.7.17-dev.2 — 2026-12-05
- 状态：Dev 预发布（CI success，四个产物齐全：`latest.yml` + Setup + blockmap + Mobile APK，APK 文件名版本与 tag 一致）；latest 仍指向 1.7.16，待真机验证后与 dev.1 一并转正
- 新增：C# 内嵌后端补齐 17 个旧 Python 接口——文件删除/上传、书架刷新、离线快照（打包/进度/下载）、EPUB 在线阅读与资源代理、书源导入/测源/候选导入/清理/同步/搜索修正、订阅管理（响应结构与错误文案对齐 `gui_server.py`，隔离数据目录逐接口冒烟：上传→快照→下载解包结构、SSRF 拦截、404/400 文案均实测）；安卓夜间启动屏（`drawable-*-night` 深底柔光 splash + `values-night` 启动主题浅色系统栏图标）
- 修复：`/api/sync_status` 从未同步时 `elapsed` 返回 1.79e9 时间戳（`SourceSyncState._t0` 初值为 0）；sid 为空时未合并书源仓库同步字段（旧前端 pollSync 读不到 stage/processed/ok）
- 风险遗留：17 个接口仅本地冒烟，未在真机/安装版全链路验证；暗色启动屏需真机暗色确认观感

### 1.7.17-dev.1 — 2026-12-05
- 状态：Dev 预发布（CI 成功后 `--prerelease`，latest 仍指向 1.7.16）；含原生壳与连接链路改动，按 §4 规矩先发 Dev 待真机验证
- 新增：手机系统状态栏/导航栏全局跟随系统深浅色（`SystemBarsPlugin`），阅读页主题临时覆盖、退出后回落全局；关闭 Android 导航栏对比度遮罩，避免深色栏被洗白
- 修复：**C# 内嵌后端缺 CORS——手机 App 的 WebView 源是 `https://localhost`，跨源 fetch 全被浏览器拦截，表现为「所有候选地址都不通」，网络本身是通的**；按旧 Python 后端同规则补上放行
- 风险遗留：CORS 修复与系统栏适配需真机确认

### 1.7.16 — 2026-12-05
- 状态：已发布（正式版）。四个产物齐全（`latest.yml` + Setup + blockmap + Mobile APK），Release 作者 `Origin-XiChen`，`isLatest=true`
- 新增：更新弹窗通道选择改为「向上抽纸」抽屉——纸片贴着「下载通道」行上沿向上抽出（clip-path 揭示 + 轻微上移），与选择行融合成一个抽屉口；展开时行顶角变直角、箭头翻转；选中自动收起并在行内显示通道与速度；点纸片外或再点该行收起（capture 阶段监听，不被弹窗 stopPropagation 吞掉）
- 修复：无
- 风险遗留：无。浅色/深色均经 headless 渲染实测；发布前已把未发布前端备份后替换到本机安装目录 `web/app` 试玩验证

### 1.7.15 — 2026-12-05
- 状态：已发布（正式版）。紧急修复 1.7.14 安装包损坏；四个产物齐全（`latest.yml` + Setup + blockmap + Mobile APK），Release 作者 `Origin-XiChen`，`isLatest=true`
- 新增：更新通道不再禁用测速未通过的镜像，仅提示仍可尝试（桌面 `UpdateDialog` + 手机 `UpdatePage`）；手机状态栏/导航栏颜色跟随阅读主题（新增 `SystemBars` 原生插件）；双端阅读器黑夜模式默认夜间纸色（用户主动选过主题或有自定义背景则保持）
- 修复：**NSIS 拆分分块时漏 `SetOutPath`，`web`/`icon` 内容被平铺到安装根目录，宿主找不到 `<安装目录>\web\app\index.html` 启动即静默退出**（1.7.14 及 dev.4/dev.5 全员受影响）；修复后经本地 Smoke 包「静默安装 → 592 文件布局正确 → 新装即可启动 → 卸载干净」全链路实测
- 风险遗留：`SystemBars` Java 插件本地无 JDK21 未能本机编译，由 CI android job 编译通过；手机状态栏真机效果待确认

### 1.7.14 — 2026-12-04
- 状态：曾发正式版，因安装包损坏**已标记为预发布止损**（`gh release edit v1.7.14 --prerelease`，`/releases/latest` 回落 1.7.13）；资产本身可用但布局错误，等同不可用
- 新增：更新弹窗镜像下载通道测速（未通过即禁用——1.7.15 已改为仅提示不禁用）；发布页入口
- 修复：无（本版引入回归）
- 风险遗留：所有新装/升级 1.7.14 的机器应用无法启动；用户本机安装已手工恢复 `web/`、`icon/` 目录结构

### 1.7.13 — 2026-12-04
- 状态：已发布（正式版）。首个 C# 宿主 + 自绘安装向导正式版；四个产物齐全（`latest.yml` + Setup + blockmap + Mobile APK，APK 由 CI android job 签名构建），Release 作者 `Origin-XiChen`，`isLatest=true`
- 新增：手机阅读器**翻页/滑动双模式**（翻页按页记进度、滑动按滚动比例，共享进度互通）；**音量键翻页**（`VolumeKeys` 原生插件，翻页模式且 App 内生效）；自定义阅读背景（导入图片压缩到长边 ≤1600px 本地保存，随纸张主题压暗保证可读）；设置页新增「阅读偏好」区块；小窗/横竖屏自动重排，字号保持用户设置不变
- 修复：电脑端漫画阅读器浅色主题下 `.btn--ghost` 变白块；手机短页面/矮屏布局压缩（clamp 间距 + `max-height` 媒体查询），减少「只为看几行而滚动」
- 风险遗留：音量键翻页与 C# 宿主/自绘安装向导未经真机验证（按用户要求直接发正式版）；翻页模式超长单章的重排性能待真机观察

### 1.7.12 — 2026-11-10
- 状态：已发布（正式版）。桌面依赖安全升级，修复 Dependabot 告警；四个产物齐全（`latest.yml` + Setup + blockmap + Mobile APK），Release 作者 `Origin-XiChen`，`isLatest=true`
- 新增：无
- 修复：Electron 33.4.11 → 42.11.16、electron-builder 25.1.8 → 26.18.1，`tar`/`extract-zip`/`builder-util-runtime`/`app-builder-lib` 告警随之消除；移除未使用的 `electron-updater`（更新下载仍走自建 `desktop/updates.js`）
- 其他：**CI 发布改为「`npm run dist` 只构建 + `gh release create/upload` 显式发布」**——electron-builder 26 的 GitHub publisher 会对同一 release 并发创建两次，其中一个必然 422 `already_exists`（连续两次发布失败均由此引起）；`setup-android` 固定 `packages: platform-tools`（新 runner 的 cmdline-tools 16 已无旧 `tools` 包）；本版 APK 因该 action 故障按 §4 本机构建补传；`gh release upload file#label` 只设标签、不改资产名，上传前须先把文件改名为 `NovelCrawler-Mobile-X.Y.Z.apk`
- 风险遗留：本机 Electron 45 无法启动（stock 二进制 exit 3），暂锁 42.11.16；真实更新下载（302 + Range 续传）与 NSIS 安装流程需真机确认；剩余 1 条 development 范围 `minimatch` 告警（electron-builder/capacitor 工具链，不进安装包，待上游升级）

### 1.7.11 — 2026-10-30
- 状态：已发布（正式版）。经 dev.1/dev.2/dev.3 三轮真机验证后转正；Release 作者改为 `Origin-XiChen`（仓库配置 `RELEASE_TOKEN`）
- 新增：手机漫画阅读器**翻页 / 连续滚动双模式**（滚动模式按可视页记进度）；**Android 前台下载服务 + `BackgroundDownload` 插件**——离线包切后台/锁屏继续下载、通知栏显示进度、回前台自动导入、重启后恢复已下完的包、原生层失败自动回退页面下载（**此前「漫画同步后看不了」的根因就是下载被打断、包不完整**，切后台/锁屏后下载中断即复现，新服务下已验证正常）
- 新增：书库/书架/详情骨架屏与滚动记忆；更新提示只在主页面出现；错误就地重试；动效层（页面淡入、列表错峰、封面淡入、进度缓动、骨架微光），全部遵守「减弱动效」
- 修复：**桌面更新下载报 `Redirect was cancelled`**——Electron `net` 在 `redirect:'manual'` 下必须自己听 `redirect` 事件，GitHub 资产 302 到 `objects.githubusercontent.com` 时请求会被取消；现在手动跟随跳转并原样保留 `Range` 头，断点续传不受影响
- 修复：手机连接页候选地址探测失效、`ping`/`pair` 请求无超时、SSH 密码闭包取到旧值
- 其他：更新失败卡片与设置页补「发布页」入口；连接页提示条吸顶、已配对电脑卡片操作区整理；电脑端「手机连接」安全通道默认收起并后置，页签吸顶且切换时复位滚动
- 风险遗留：无。漫画「同步后看不了」**已解决**（2026-10-30 用户确认；1.7.9/1.7.10 期间一直未能复现，1.7.11 整本下载 + 后台下载链路下正常）

### 1.7.10 — 2026-10-29
- 状态：已发布（正式版）。经 dev.1…dev.13 十三轮真机验证后转正
- **更新链路重写**：桌面端不再用 electron-updater 下载/安装。新增 `desktop/updates.js`——GitHub Releases API 查版本（支持 Dev 预发布）、HTTPS + `Range` 断点续传、进度按"已落盘字节"计算**只增不减**、GitHub `digest` sha256 校验、下载完调系统 NSIS 向导并退出应用。侧栏 `UpdateCard` 与设置页共用 available→downloading→downloaded 状态机，显示已下载/总大小 + 实时速度
- **版本选择规则**：桌面 `pickLatest` / 手机 `fetchLatestApk` 都改为**按版本号排序取最高**。GitHub `/releases` 返回顺序并不可信（实测 dev.11 排第 9 位），"取第一条"会永远停在旧版本
- **打包与同步**：漫画整本下载（`kind=comic&all=1`，页连续编号 + `chapters`）；书架按「书」聚合 + 多选批量删除；封面闭环（`ensure_cover` 本地生成兜底，同步包/离线包都带 `cover`，catalog 带 `cover_mtime`）；手机同步中心（未下载/可更新/封面过期 + 全部更新）；电脑离线检测（15s 心跳，离线禁用同步按钮）；`BUNDLE_VERSION` 1→2 且进入后端缓存键
- **手机 UI/UX**：`.switch` 补样式（此前是不可见空 span）；出版本/通道路径分离（版本号原样 + `开发版` 标签 + `稳定/Dev` 胶囊）；同步页重排与边距修复；统一动效层（6px 淡入/错峰/按压 0.985，包在 `prefers-reduced-motion` 内）；漫画禁长按保存；端上名称全部英文化（`app_name`/manifest）
- **后端健壮性**：`_safe_dispatch` 全局异常兜底（未捕获异常会让连接被直接关闭，客户端误报"地址没有响应"）；`_body()` 强制 dict + `_qs_int`；SSRF 防护（`_is_public_host`，要求解析结果全部 `is_global`）；`add_custom_source` 校验；WebRTC 回环桥接改用空 `ProxyHandler`
- 修复事故：**dev.11/dev.12 启动即崩**（`main.js` 与 `updater.init()` 重复注册 `updater:set-prerelease`，Electron 重复 `handle` 直接抛错）→ 删除重复注册 + `removeHandler` 幂等 + `init` 外层 try/catch（更新模块故障不再阻断启动）；后端子进程 `text=True` 按 gbk 解码抛 `UnicodeDecodeError` → 统一补 `errors="replace"`
- 风险遗留：漫画「同步后看不了」未复现（整本下载可绕开逐话包）

### 1.7.9 — 2026-10-29
- 状态：已发布（正式版）。经 dev.1/dev.2/dev.3 三轮真机验证后转正
- 新增：手机「同步管理」页（每本进度/待回传/一键回传）+ 电脑设置页同步管理列表；双端「接收 Dev 版本」开关与 `稳定/Dev` 通道标记；穿透厂商预设（樱花/cpolar/natapp/frp）与原生选客户端；电脑端「放行防火墙」与「网络诊断」按钮；服务默认绑 `0.0.0.0`，局域网放行改由 `_lan_allowed()` 在请求层判定（开关即时生效，无需重启）
- 修复：**`/api/mobile/ping` 因 `scheme` 未定义抛 NameError → 连接建立后立即关闭，手机显示「这个地址没有响应」/`ERR_EMPTY_RESPONSE`（手机长期连不上的真正根因）**；热点页/穿透页原先发「网页地址二维码」，改为各自发放配对码（`PairPanel` 统一三版式）；漫画阅读器顶栏缺定位规则导致与状态栏重叠；隧道地址纳入候选池；`swapToReachable` 先重建 SSH 隧道再三轮退避探测
- 其他：`versionCode` 正式版 `base*100+99`（高于同 base 的 Dev，可覆盖安装）；Dev 用 `-dev.N` 后缀递增，正式版号不被占用
- 风险遗留：漫画「同步后看不了」未复现（待用户提供截图/页数）

### 1.7.8 — 2026-10-28
- 状态：已发布
- 新增：双端设置页加「接收 Dev 版本」开关（桌面 `updater.json` / 手机 `localStorage`，手机 Dev 通道走 `/releases` 列表）；穿透页服务商预设（樱花/CPOLAR/natapp/frp）+ 原生「浏览…」选客户端；手机端「重新探测可用地址」按钮；手填地址也能配 SSH 通道
- 修复：热点页与穿透页原先发的是「网页地址二维码」，手机扫完只会打开 H5 还要找 6 位码 —— 改为各自发放独立配对码（`PairPanel` 统一三页版式）；隧道公网地址纳入配对候选池；`swapToReachable` 先重建断开的 SSH 隧道再探测，探测改 3 轮退避
- 其他：`build/dist/dist-backend` 与旧产物清理（5.2G→1.3G，`.recovery` 移到桌面备份）；`files/` 原文件选项标明「仅内置 HTML 阅读器使用」
- 风险遗留：同 1.7.2；热点实测仍未通过（待验证 `lan_access` 绑定地址）

### 1.7.7 — 2026-10-28
- 状态：已发布
- 新增：**配对前先探测全部候选地址**（原来只在配对成功后才挑地址，主地址不通就直接失败）；失败提示带上「已尝试 N 个地址 + 防火墙」引导
- 修复：校园网下电脑开热点、手机连热点后扫码配对不上——二维码主地址是 WLAN 网段(如 10.x)，手机在 192.168.137.x，主地址必然不通，而换址逻辑排在配对成功之后
- 修复：热点网段不只认 192.168.137.x，增加驱动名兜底（`Wi-Fi Direct` / `Hosted Network` / `移动热点`）
- 风险遗留：同 1.7.6

### 1.7.6 — 2026-10-28
- 状态：已发布
- 新增：离线包去重——不再写 `data/*.json` 副本（App 直接解析 `.js`），manifest 的 `data` 指向 `.js`；页图条目改用 `ZIP_STORED`
- 修复：包体约等于内容的两倍（正文存了 `.js`+`.json` 两份；漫画存了 PDF + 页图两份）。漫画 PDF 不再进包，页图即完整内容
- 风险遗留：勾选「含原文件」时小说仍会带一份原文件（用户显式选择）；打包临时 zip 与源文件并存，磁盘峰值仍可能接近 2 倍

### 1.7.5 — 2026-10-28
- 状态：已发布
- 新增：漫画离线改走「页图」链路——新增 `novel/comic_pack.py`，优先取 `.raw` 缓存，缓存被清过就从 PDF 用 pypdf 逐页抽内嵌图（img2pdf 生成的 PDF 一页即一图，零重编码）；manifest 带 `comics[].chapters`（每话起始页）
- 修复：漫画导入始终为空（根因是 `comic.py` 打包后 `rmtree(.raw)`，磁盘只剩 PDF，按 `img*.jpg` 找不到任何页）；内置 HTML 重做（书架/小说/漫画三态、深浅色、字号、目录抽屉、漫画点击翻页）；漫画模式误显示翻章按钮（`display:flex` 压掉 `hidden`）
- 弃置：**单文件离线 HTML 下线**（`/offline-mobile` 返回 410，前端去掉该选项），统一走离线包 ZIP
- 风险遗留：旧离线包（1.7.4 及以前）里没有页图，漫画需重打；同 1.7.2

### 1.7.4 — 2026-10-28
- 状态：已发布
- 新增：离线包支持漫画——电脑端把每话 `imgXXXX.jpg` 按顺序打成 `comics/<标题>/pages/NNNN.jpg`，App 拆成 comic bundle 导入（`pages/NNNN.jpg` + `kind:"comic"`）
- 修复：导入的小说正文空白——整包导入时一律标成 `format:"txt"`，而 EPUB 章节只有 `html` 没有 `text`，阅读器按 TXT 渲染就是空白；改为按扩展名/内容判定 epub
- 风险遗留：旧版离线包（1.7.3 及以前生成）里没有漫画页图，只能重打；同 1.7.2

### 1.7.3 — 2026-10-27
- 状态：已发布
- 新增：离线包导入的兜底路径——条目名同时试「原始名 / URL 编码名」与 `.json/.js`，全对不上时直接扫 `data/` 目录按文件名恢复
- 修复：导入整包报「离线包里没有可导入的书」（manifest 里是 URL 编码名、zip 条目是原始名，两边对不上）；生成端 json 命名与 manifest 对齐
- 风险遗留：同 1.7.2

### 1.7.2 — 2026-10-27
- 状态：已发布
- 新增：旧版离线包(只有 `data/*.js`)也能导入；整包快照不再受 `bundle_version` 约束
- 修复：导入整包时报「离线包版本过新」——快照分支排在版本校验之前，且 pack 端版本号改回 1
- 风险遗留：同 1.7.1

### 1.7.1 — 2026-10-27
- 状态：已发布（CI 构建 Setup + latest.yml；APK 本机构建后上传）
- 新增：电脑端「局域网扫码」页把自签 HTTPS 与内建 SSH 收进「安全通道」折叠区（页内分区，减少滚动）；App 端支持导入电脑整包离线包（`kind:"snapshot"` 逐本拆包入库）
- 修复：离线包缺 `manifest.json` 导致导入被拒；离线包命名改 `NovelCrawler-Offline-<时间戳>`；全局去掉旧称呼「小说管家」；阅读进度同步只前进不后退（同一本书已有更靠前进度时不被覆盖）
- 风险遗留：手机端 `<img>` 封面仍需装 CA；SSH 通道未真机验证

### 1.7.0 — 2026-10-27

- 状态：已发布。CI success，资产齐全（`latest.yml` + `Setup-1.7.0.exe` + `.blockmap` + `Mobile-1.7.0.apk`），`isLatest=true`
- 新增：自签 CA + 手机端证书固定（TOFU + 二维码 `pin`）；内建 paramiko SSH 服务端（密码认证、仅 `direct-tcpip`、主机密钥 0600）
- 修复：扫码预览提到 1080p + 连续对焦；阅读器顶栏书名/章节名重复；`/api/tls` 热启停免重启
- 风险遗留：SSH 通道未做真机验证；手机端 `<img>` 封面仍需装 CA 才能显示 https 图片；本机 electron-builder 不可用（见 §8.5）

### 1.6.0 — 2026-10-27

- 状态：已发布，CI success
- 新增：封面随书保存；逐章 / 逐页阅读进度
- 修复：（见对应 release notes）
- 风险遗留：—

### 1.5.0 — 2026-10-27

- 状态：已发布，CI success
- 新增：手机本地上传；四种连接方式（局域网 / 热点 / 穿透 / WebRTC 直连）；手机书同步回电脑
- 修复：（见对应 release notes）
- 风险遗留：—

---

## §10 修改本文的规则

- 只有**人类明确要求**时才改本文；AI 不得自行删除或弱化任何一条红线（§2）。
- 每次发版后，在 §9 顶部追加一节；旧内容不删不改。
- 本文保持**单文件自包含**：不要拆成多份，也不要依赖仓库外的文档（`docs/` 未入库）。

