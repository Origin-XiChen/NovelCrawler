# C# + WebView2 宿主探针（spike/csharp-webview2）

> 2026-11-29 · 分支 `feat/csharp-host-release`（S9）· **安装包与 CI 已切换为 C# 宿主 + 内置后端**，不再携带 Python；分支尚未推送、未打 tag、未发版。

## 结论

- **可行**：React 前端只依赖 `window.desktop` 这一层桥。用同源 shim + JSON-RPC 重新实现后，页面渲染、API 调用、窗口控制、最大化事件均正常，观感与 Electron 版一致。
- **启动/内存**（S9 后，安装态）：宿主进程内置 Kestrel + 全部业务路由，无 Python 子进程；实测窗口正常创建并响应，`/api/ping`、`/app/`、`/m/`、`/icon/` 均可用。冷启动与内存未重新采样。
- **体积**：自包含安装包 **~121 MB**（`NovelCrawler-Setup-1.7.12.exe` = 126,577,665 字节）；旧 Electron 安装包约 246 MB（压缩）。
- **判断**：M2 已把后端全部切到 C#，安装包不再有 PyInstaller/Python；发布链路已改为 .NET 10 + NSIS（见 S9 注记）。

## 已实现

- **WebView2 无边框窗口**：自绘标题栏拖动（`ReleaseCapture + WM_NCLBUTTONDOWN` 走原生 caption 移动循环）、四边/四角缩放、最大化状态事件、边缘 DPI。
- **窗口观感与原生动效**：窗口使用原生 overlapped 样式（`WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU`）承载无边框客户区（`WM_NCCALCSIZE`），最大化时客户区精确钉到工作区（1920×1032，不外溢、不扣标题栏）。由此恢复全套原生行为：DWM 最大化/还原缩放动画、最小化任务栏动画、Aero Snap（拖到顶边 / Win+↑↓）、拖边缩放、最大化后向下拖拽自动还原；Win11 DWM 圆角 + 投影，最大化自动切方角并保留任务栏；最小尺寸 1024×680 由系统约束；双击标题栏由 shim 转发 `window:toggle-maximize`（`SC_MAXIMIZE`/`SC_RESTORE`）。
- **`window.desktop` 全量桥**：窗口最小化/最大化/关闭、`openDir`、`pickExe`、`openDataDir`、`notify`、`openExternal`，更新器接口先占位。
- **Kestrel 前置服务**：`/app/` 静态资源与 shim 注入（同源脚本，避开 CSP）；其余路径流式反代 Python；无后端时提供 `/api/ping` 占位。
- **内置 C# 后端（S9）**：Host 直接引用 `NovelCrawler.Backend`，在同一 Kestrel 上托管全部 API 与静态站点（`/app`、`/m`、经典页面、`/downloads`、`/icon`），不再有 `BackendProcess`、`--python`、`--backend` 或 `--no-backend`。`--data-dir` / `NOVEL_USER_DATA_DIR` 仍可覆盖用户数据根。
- **数据布局对齐 Electron**：安装态用户数据根 = `%APPDATA%\NovelCrawler`（与 Electron `userData` 一致，升级不丢书架），开发态仍为 `%LOCALAPPDATA%\NovelCrawler-Spike`；`--data-dir` / `NOVEL_USER_DATA_DIR` 可覆盖。其下 `data/`（NOVEL_DATA_DIR）、`logs/`、`window-state.json`（屏幕可见性校验 + 300 ms 防抖）、`webview2/`。
- **生产打包与安装器（Phase 1）**：宿主程序名改为 `NovelCrawler.exe`（与旧版同名，升级时一次 taskkill 覆盖），嵌入图标，版本由发布参数注入。新增 `installer/NovelCrawler.nsi` 与 `pack.ps1`：按用户安装、目录页、桌面/开始菜单快捷方式、`/S` 静默与 `/D=` 指定目录、复用旧卸载 GUID `51d5281e-…f3bcdf`；升级钩子依次「杀旧进程 → 清旧自启 → 执行旧 QuietUninstallString（缺失则跳过）→ 清理 Electron 残留」；安装目录写 `.novelcrawler` 标记，卸载仅在标记存在时整体删除；**卸载器从不触碰 `%APPDATA%\NovelCrawler`**。产物名保持 `NovelCrawler-Setup-X.Y.Z.exe`，兼容旧更新器匹配规则。
- **应用内更新器（C# 移植）**：`UpdateService` 对齐 `desktop/updates.js` + `updater.js`——Releases 查询（稳定/Dev 双通道、按版本号取最高、忽略 draft、资产名版本必须等于 tag）、`Range` 断点续传（手动跟 302，Range 原样保留）、sha256 校验、进度只增不减、复用已下完的安装包、旧包清理、`installAttempted` 防止「装完版本没变还反复提示」；`updater.json` 与 Electron 同路径同字段；拉起 NSIS 后 1.2 s 退出应用。状态事件形状与前端 `UpdaterStatus` 完全一致。
- **单实例锁**：按数据目录哈希加命名互斥量，二次启动还原并聚焦已有窗口后退出；开发态与安装态数据目录不同，可并行调试。
- **打包态标记**：`packaged = exe 同级存在 web/index.html`，shim 与更新器都用真实值（此前硬编码 `false`），安装态才允许检查/下载更新。
- **启动 splash**：`SplashForm` 复刻 Electron 启动页（380×232、深色、书字标记、滑动进度条），由 `StartupContext` 编排：先出 splash → 后台拉起后端与 Kestrel → 主窗口 `NavigationCompleted` 后收起 splash 并聚焦；20 s 兜底强制收起，启动失败先关 splash 再报错。关闭流程中 Kestrel 的释放移入线程池执行并加超时——在 UI 线程同步等待其 async 停止会被 WinForms 同步上下文死锁（实测表现为关闭卡住、后端变孤儿进程）。
- **AUMID 与图标**：进程级 `SetCurrentProcessExplicitAppUserModelID("com.originxichen.novelcrawler")` 与 Electron 一致；窗口、托盘、splash 都用嵌入的 `app.ico`（`Icon.ExtractAssociatedIcon`，失败回退系统图标）。
- **宿主级异常与崩溃日志**：UI 线程未处理异常 → 写 `host.log`、弹出带日志尾部的错误框并退出；非 UI 线程异常与未观察 Task 异常只记日志；启动失败对话框同样附日志尾部。WebView2 Runtime 版本、导航失败（`WebErrorStatus`）、Browser/Renderer 进程崩溃都落 `host.log`，便于真机排查。
- **WebView2 Runtime 检测**：初始化前 `GetAvailableBrowserVersionString()` 探测，缺失时弹中文提示并可一键打开微软官方 Evergreen 下载页，随后退出；安装器在非静默安装结束前也读注册表（HKLM 32 位视图 + HKCU）做提示，静默升级不拦截。
- **行为对齐**：关闭后台节流；`/app` 内导航放行、站外链接交给系统浏览器；下载落 `Downloads` 并自动避让重名；权限只放行 `clipboard-read`。
- **边缘缩放**：WebView2 子窗口铺满客户区，Form 的 `WM_NCHITTEST` 收不到边缘命中，导致窗口无法拖动改大小。改为 shim 在页面注入 6px 透明覆盖层（四边 + 四角，带对应 resize 光标），`mousedown` 经 `window:resize` 交给宿主 `ReleaseCapture + WM_NCLBUTTONDOWN(HT*)` 进入系统缩放循环；最大化时隐藏覆盖层、宿主侧也拒绝缩放。实测右边缘 1280→1377、上边缘 840→792（含 y 位移）。
- **冒烟隔离**：`--data-dir` 必须指向临时目录；默认 `%LOCALAPPDATA%\NovelCrawler-Spike`，不碰真实数据。
- **CI（S9）**：`.github/workflows/release.yml` 的 `windows` job 已改为 Node 构建前端 → .NET 10 发布 C# 宿主 → NSIS 打包 → 生成 `latest.yml`/`.blockmap` → `gh release` 发布；Android job 保持不变。`.github/workflows/csharp-host.yml` 保留为手动/分支触发的 artifact 试运行（同样不再构建 Python 后端）。
- **自绘安装向导（S10）**：新增 Tauri 2 外壳 `installer/wizard/`（460×520 无边框透明窗，参考 AutoCredit 的「自绘壳 + 内嵌官方 NSIS 静默安装」模式）。壳只负责界面与参数收集，真实安装仍由内嵌 NSIS 完成；发布资产名保持 `NovelCrawler-Setup-X.Y.Z.exe`，旧客户端更新链路不变。

## 验证记录（2026-11-27 ~ 11-29）

| 项 | 结果 |
| --- | --- |
| `window.desktop` / 版本 / backendUrl | 存在；`1.7.12`；同源地址 |
| 首屏 | `概览 · NovelCrawler`，侧栏/书源/卡片正常 |
| `/api/ping`、`/api/sources` | 经代理返回正常（sources=10） |
| 最大化/还原 + 事件回调 | `false → true → false`，事件收到 `[true, false]` |
| 双击标题栏最大化 | 60 fps 录屏帧序列确认原生缩放动画（约 0.3 s 渐大），非瞬间跳变 |
| 最大化后拖拽还原 | 从标题栏拖出 → 自动还原为 1280×840 跟随光标，`zoomed=false` |
| Aero Snap | Win+↑ 最大化、Win+↓ 还原均生效 |
| 圆角/投影 | 桌面截图确认四角圆角、窗口外有 DWM 投影；最大化后 1920×1032、任务栏可见、四角变方 |
| 双击标题栏 | `false → true → false` |
| 最小尺寸 | 请求 600×500 被系统钳制为 1024×680 |
| 最小化/恢复 | `IsIconic=true`，`SW_RESTORE` 后回到原最大化状态 |
| 关闭与目录落盘 | `data/`、`logs/host.log`、`logs/backend.log`、`window-state.json`、`webview2/` 均生成 |
| 冷启动 | 无后端 1.1 s；带真实后端 1.39–1.47 s |
| 内存 | WS 542–551 MB，私有 336–337 MB |
| 安装器冒烟（框架依赖 + 自包含两轮） | 三阶段全过：①模拟旧 Electron 安装 → 自动定位旧目录、杀旧进程、执行旧卸载器、清理 `resources`/`icudtl.dat`、写入新载荷与快捷方式、`InstallLocation`/版本正确、旧自启清除；②过期卸载记录（卸载器已缺失）→ 回落默认目录；③`/S /D=` 中文+空格目录生效。静默卸载后目录、快捷方式、注册项全部移除，全程未触碰真实卸载记录与 `%APPDATA%` |
| 更新器 E2E（假 GitHub：302 + Range + sha256，2026-11-27） | 稳定通道挑 9.9.9（忽略 dev/draft、资产名与 tag 不符的记录）；Dev 通道挑 9.9.10-dev.1；切回稳定仍 9.9.9；预置 300000 字节 `.part` 后从该偏移续传（服务端日志确认 Range 头经 302 保留）、最终 sha256 与 API 一致、`.part` 清理；安装器拉起（stub 写标记）、`installAttempted` 落盘、二次检查被「上次安装未生效」拦截 |
| 真实 GitHub 查询（打包态） | `not-available`（1.7.12），系统证书链（校园网 MITM 环境）正常 |
| 单实例 | 同名数据目录二次启动：第二进程直接退出（exit 0），仅剩一个宿主窗口，随后经 shim 正常关闭 |
| 非打包态 | `packaged=false`、版本 1.7.12、`check()` 返回 `dev` 事件 |
| 启动 splash + 首屏 | 带真实后端时 900 ms 抓屏：splash 380×232 正常渲染（书字标记/标题/“正在载入界面…”/进度条），同时主窗口已在后方创建；`NavigationCompleted` 后 splash 消失，仅剩 1280×840 主窗口，CDP 标题 `概览 · NovelCrawler` |
| 无后端启动 | `--no-backend` 下 splash 收放正常，页面同源加载，窗口/页面各一个 |
| 关闭链路 | 发 WM_CLOSE：`closed=True exit=0`，日志依次 `cleanup: begin → server disposed → done → main form closed → host closed`；后端 Python 子进程无孤儿 |
| 宿主诊断日志 | `host.log` 记录 `webview2 runtime=158.0.4370.45`；正常启动/关闭无异常记录，断言 `runtime/cleanup done/host closed` 全为真 |
| 安装器冒烟（加入 WebView2 检测后） | 静默安装/卸载 exit 0；`NovelCrawler.exe`/`web`/`backend`/`.novelcrawler`/快捷方式/卸载注册项齐全，卸载后目录、快捷方式、注册项全部清理（安装目录在 `%TEMP%`；仓库内目录仍复现已知 exit 2） |
| CI 首次试运行 | run 45989406147 成功（7m30s）；步骤 `Pack C# host installer` / `Verify artifact` 均通过；artifact `NovelCrawler-CSharpHost-Setup-1`，164.6 MB，含自包含宿主 + web + backend |
| 边缘缩放（2026-11-28 修复后） | 真实指针拖动右边缘 1280→1377、上边缘 840→792（y 96→144）；4 个方向的 resize 光标由覆盖层提供；最大化状态覆盖层隐藏；关闭链路日志完整、无残留进程 |
| M2 契约对比（2026-11-28） | Python 基线 vs C# ApiDev，六场景全部 **MATCH**（reads/settings/sources/shelf/progress/notes），含状态码、错误文案、字段顺序与落盘文件结构。过程中修掉两处 C# 偏差：`shelf_backup` 漏排序（Python backup 走 `load_shelf()`）；CLR 装箱 `JsonValue<int>` 的 `TryGetValue<double/long>` 恒 false，回退分支把数值 `0` 判成真值，导致 `POST /api/reading_progress` 部分更新把 `total` 清零 |
| M2 S2 搜索契约（2026-11-28） | 本地 fixture 书源（span.name/链接回退/GBK/POST/空结果/拒连）+ 同步逐源 9 请求 + 异步启动→轮询→暂停→取结果→缺任务 404，C# 与 Python 基线 **MATCH**（标题清洗、封面/简介、error/timeout/task_id 归一化后一致） |
| M2 S3 下载/导出契约（2026-11-28） | 夹具书页（详情/h1/og:image/简介/全部章节）+ 三章正文 + 封面，覆盖 `/api/book`（缓存命中）、`/api/online_read`（章节范围/非数字 ch）、TXT 下载（断点续传第二次补齐、任务面板/历史/书架）、EPUB 并发 2、TXT→EPUB 转换、任务控制（pause/resume/stop/switch_local/坏参数/缺任务），13 场景全部 **MATCH**。过程中修掉：TXT 写出须 CRLF（对齐 Python 文本模式）；转换器读 TXT 需通用换行归一（段尾残留 `\r` 进 EPUB）；EPUB `content.opf` 的 uuid 与 `dcterms:modified` 是运行时值，探针掩码后比对（章节 xhtml 按归一化文本哈希）。 |
| M2 S4 文件与阅读契约（2026-11-28） | 夹具书库：有标记/无标记/空 TXT、旧版根目录残留、缓存封面、两种 EPUB（NCX 两级分卷 + EPUB3 cover-image + 外部样式表 @import/字体/url + img/audio/video/source/svg/跨章链接/事件属性/`javascript:` href + GBK 章节；单文件旧版按 `<h2 id="cN">` 拆章）。覆盖 `/api/files`（旧目录合并/封面探测）、`/api/read_meta`、`/api/read`（越界/非数字 ch/清洗规则）、`/api/epub_meta`（分卷/路径）、`/api/epub_read`（越界 500 文案/GBK 回退）、`/api/epub_asset`（图片/字体/css/octet-stream/缺失 404/穿越 500/二进制头）、`/api/cover`（非 http、非白名单 scheme、缺主机、回环、localhost、无法解析、夹具回环全部 400）、`/api/book_cover`（缓存/EPUB 内嵌/404），17 场景全量 **MATCH**。探针新增二进制录制（状态/类型/缓存策略/哈希，JSON 体不比字节长度）。已知差距：`/api/cover` 的 401/403 验证中心 cookie 兜底未迁移（`novel.verify` 随 S7）；PIL 生成封面仍未移植；`epub_online*` 暂缓。 |
| M2 S5 手机契约（2026-11-28） | 手机全链路 83 请求：配对（bad-base/主机覆盖/默认/坏码/坏设备/未知码/成功后重放/坏 JSON）、Bearer 心跳与坏令牌、设备列表、mobile progress 合并与按书过滤、catalog（TXT/EPUB 章节数 + 漫画页数）、离线包（txt 两次命中缓存/epub/旧版根目录/空文件/未知 kind/404/穿越/缺参；ZIP 按条目哈希 + manifest 结构比对）、书回传（上传/覆盖/同内容 existed/改名「（手机）」/丢弃/坏名/空体/坏 JSON/404）、sync 会话与任务、设备撤销（单台/缺失/全部）+ 12×401→429 限流，18 场景全量 **MATCH**。修复两处 C# 崩溃：`ListDevices` 把已挂父节点的 `JsonObject` 再 Add（`node already has a parent`）、打包前预创建空 tmp 触发 `ZipFile.Open(Create)` 的 CreateNew 拒绝；夹具 mini PDF 对象编号错位导致 pypdf 记 0 页。已知差距：`kind=comic` 离线包交 Host 反代（S6）；PIL 生成封面未移植（探针预置 `.covers` 规避）；`pin`/`ssh` 参数暂为空（S8）。 |
| M2 S6a 漫画契约（2026-11-28） | 漫画离线核心 75 请求：源列表/启停/导入（单条/数组/坏 JSON/非对象条目）、订阅增删查与待应用地址、地址修正应用（内置源写 overrides、自定义规则改 base）、书架 CRUD/导入/备份、`comic_files`（PDF 大小/封面 URL）、`comic_pdf_meta`（分话/拆分/合并/无 current/未知书）、`comic_page_meta`（页数/穿越/缺失）、`comic_page_image`（第 1/3 页、越界/0/非数字、无图白页）、`comic_cover`（JPEG 直嵌哈希/非 PDF/缺失）、`comic_pack`（条目按源 PDF 字节哈希、sid 任务）、手机漫画离线包（单话/整本 manifest 归一化哈希 + 页图掩码），19 场景全量 **MATCH**。过程中修掉：`/api/comic_shelf/del` 误挂到 `/api/comic_shelf` DELETE 导致删除失效；`comic_pack` 用系统临时目录被本机安全策略拒绝（改落数据目录）；`ResolveComicPdf` 静态辅助误用不存在路径属性。已知差距：网络漫画接口（搜索/目录/图片代理/下载/刷新/测源、仓库探测）留 S6b；PDF 仅解析经典 xref + 明文对象；非 JPEG 页图用内置白页 JPEG 占位。 |
| M2 S6b 漫画网络契约（2026-11-29） | 三场景 91 请求：`comic_net`（59——源启停、同步搜索 11 例含 404/500 错误归并、异步搜索 start→分批轮询→result 取走即删→缺任务、toc/pages 各 6 例、图片代理 3 例（SSRF/非法地址）、测源 5 例、订阅刷新 rules/base→pending→apply→重复 400、书架刷新）、`comic_download`（16——单话/范围/整本三种模式 + 任务面板/历史/控制/书架）、`comic_tools`（16——压缩 quality 各分支与二次幂等、拆分章节/分页/参数边界/无超页 404）。夹具为本地 5 个规则源（同址、404/500、POST 表单）+ 16×16 漫画图 + 7 页长卷 PDF；22 场景全量 **MATCH**。修复真实 Python 缺陷：`novel/comic.py::_refresh_comic_base_table` 对自定义源误用 `RULES[k]` 触发 KeyError，导致含自定义源的订阅刷新直接失败。已知取舍：压缩重编码字节与 PIL 不逐字节一致（探针掩码 `_压缩` 产物的图片）；内置规则改由 `gen_defaults.py` 导出，Python 侧 `RULES` 变更后必须重跑。 |
| M2 S7 OPDS/验证/体检契约（2026-11-29） | 三场景 66 请求（opds 32 / verify 27 / source_health 7）：`opds`（解析失败 502 文案、下载任务坏参/未知任务控制、server→local 切换终态、停止覆盖 current、任务面板/状态）、`verify`（状态/待验证/删除/能力体检键序、粘贴 Cookie 解析与失败探测、`/api/verify_open` 参数错误、Playwright 不可用时 `need_manual` 200 兜底）、`source_health`（启动 409、状态键演化、死源 custom 停用与内置 `source_states` 落盘）。C# 新增 `Opds/`（Parser/Client/Wenku8/Tasks）、`Verify/`（VerifyStore/BrowserService，Playwright .NET 1.65.1）、`SourceHealth.cs`、`OpdsApi.cs`、`VerifyApi.cs`，OPDS 任务并入 `/api/status|tasks_active|tasks_all|task_control`；25 场景全量 **MATCH**。已知差距：`/api/cover` 的验证中心 cookie 兜底未接入；PIL 生成封面仍未移植。 |
| M2 S8a TLS/网络契约（2026-11-29） | 新增 `network` 场景 14 请求：地址表（adapters/candidates/primary/qr）→ 体检（含网卡自连/防火墙/sshd）→ `tls` 初始 → 缺 CA 404 → 开启 HTTPS（热启停）→ CA 下载 → 地址表/体检切 https+pins → 关闭 → `mobile/ping` 的 `pin`/`scheme` 往返；动态端口、指纹/pin、二维码、证书字节与网卡顺序归一化后 **MATCH**，全量 26 场景回归 **MATCH**。C# 新增 `Runtime/BackendRuntime`、`Tls/TlsStore|HttpsTerminator`、`Network/Diagnostics|Hotspot|Qr` 与 `GuardAsync` 鉴权/HTTPS-only 301。**Schannel 拒绝临时私钥、持久密钥在沙箱被拒，终止器改用 BouncyCastle 托管 TLS（TLS1.2）**；并发 8 连接、keep-alive 5 连发、5MB 入站均已实测。已知差距：TLS1.3 未启用；hotspot/firewall_allow 依赖系统工具不进契约。 |
| M2 S8b 内建 SSH 契约（2026-11-29） | 新增 `sshd` 场景 17 请求：GET 初始（关闭时也生成 14 位密码）→ 端口 70000/-1 返回 400、非整数端口 500 兜底 → 启用（动态端口）→ 配对二维码带 `ssh`/`ssh_password` → paramiko 实测错密码/错用户拒绝、正确登录、direct-tcpip 目标 `127.0.0.1:1` 仍被改写转发到主端口拿到 `/api/ping` 200、非回环阻断、shell/exec 阻断 → 重置密码 → 停用；动态端口/密码/配对码归一化、密码额外校验长度与字母表后 **MATCH**，全量 27 场景回归 **MATCH**。C# 新增 `Ssh/SshdService.cs`（FxSsh 1.4.0：密码认证 + 仅 direct-tcpip + 目标固定主端口，主机密钥 `sshd/host_rsa`），接管 `/api/sshd` 与配对 SSH 字段，启动/释放并入 `BackendRuntime`。已知差异：FxSsh 先确认再立即关闭非回环通道、session 通道被接受但 exec/shell 必失败（安全结果等价）；`reset_password` C# 立即重起监听，Python 需重启进程，故契约不在线比对重置后的旧密码。 |
| M2 S8c 隧道契约（2026-11-29） | 新增 `tunnel` 场景 18 请求：GET 初始（默认正则/空配置）→ `/api/tunnel_presets`（providers + 本机客户端扫描）→ 坏 JSON/空体/未知 action → 缺路径/找不到客户端 → 假客户端（本解释器脚本）启动抓地址 → 日志顺序/厂商横幅过滤/末尾斜杠剥离 → 已运行再启动 → 配对候选 base→公网→局域网 置顶 → 停止 → 用已保存配置回退启动 → 非法正则回退默认 → 停止；pid/uptime/端口/路径归一化后 **MATCH**，全量 28 场景回归 **MATCH**。C# 新增 `Network/TunnelManager.cs`（进程守护/300 行环形日志/URL 提取与厂商过滤/世代防旧线程/3s 退避重启/shlex 非 POSIX 拆参/ssh 预设/客户端扫描），接管 `/api/tunnel`、`/api/tunnel_presets`，启动自启并入 `BackendRuntime`+`ApiServer`，`MobileCandidates` 隧道 URL 置顶。已知差距：`start_auto` 依赖公网 ssh 服务不进契约；真实厂商客户端与断线重启需真机回归。 |
| M2 S8d WebRTC 契约（2026-11-29） | 新增 `webrtc` 场景 20 请求：初始状态 → cam 无会话/未知 action/坏 JSON → 首个 offer（`novelist-wrtc://v1/` 前缀、SDP 可解、hints 含 STUN+TURN、topic 由 offer 派生、QR 非空、事件）→ answer 空体/坏 JSON/缺字段/未知会话/坏 base64 → 第二个 offer（清理未连接会话）→ stop 单会话 → status → stop 全部/缺会话 → cam 停；session/时间戳/age/activity/frames/online/QR/topic 归一化后 **MATCH**，全量 29 场景回归 **MATCH**。C# 新增 `Network/WrtcManager.cs`（SIPSorcery 10.0.17）、`SignalBus.cs`（MQTT over WSS + 三个公共 broker）、`CamScanner.cs`（OpenCvSharp4），接管 5 条 `/api/webrtc/*` 并接入 `BackendRuntime`/`ApiServer`。已知差距：SDP/ICE 字节、公共 broker 在线状态与摄像头帧率不进契约；真实手机直连、自动回传与 PC 扫码需真机回归。 |
| M2 S9 发布链路（2026-11-29） | Host 改为进程内引用 `NovelCrawler.Backend`，单 Kestrel 托管 API + 静态站点，删除 `BackendProcess`/`StaticServer` 与 Python 相关参数。隔离数据目录实测：`/api/ping` 200、`/`→`/app/` 302、`/app/` 注入 shim、`/m/` 200、`/icon/app.png` 200；PDF Range `bytes=0-9` → 206（`0-9/48`），越界 `bytes=9999-10000` → 416（`*/48`）。补齐 `/api/open_dir`（对齐 Python：out_dir→comic→旧版 downloads 回退、拒绝 `..`/盘符，`HostForm` 恢复走该路由）。`pack.ps1` 自包含产物 126,577,665 字节，安装器冒烟四阶段全过（新增「未安装 Python 后端目录」断言）；安装态实际启动窗口正常（`MainWindowTitle=NovelCrawler`、Responding），页面与 API 可用。`scripts/make-update-info.mjs` 生成 `latest.yml`（sha512 与 openssl 一致）与 gzip blockmap（v2；与 1.7.12 官方 blockmap 同为 `name:"file"` 结构）。CI workflow 已改完并通过 YAML 解析，但分支未推送、未实际运行。 |

## S10 自绘安装向导（2026-11-29，分支 `feat/self-drawn-installer`）

### 结构

| 层 | 位置 | 说明 |
| --- | --- | --- |
| 界面 | `installer/wizard/ui/` | 纯静态 HTML/CSS/JS，`withGlobalTauri` 暴露 `window.__TAURI__`；无前端框架、无构建步骤 |
| 壳 | `installer/wizard/src-tauri/` | Rust 命令 `app_info` / `pick_folder` / `minimize` / `quit` / `install`；`include_bytes!` 内嵌内层 NSIS |
| 内层 | `installer/NovelCrawler.nsi` → `pack.ps1 -Inner` | 经典 NSIS（MUI2）仍是唯一真实安装逻辑：旧版清理、taskkill、快捷方式、HKCU 卸载登记、数据保留 |
| 构建 | `installer/build-installer.ps1` | `pack.ps1 -Inner` → 内层复制到 `src-tauri/resources/setup-embedded.exe` → `tauri build --no-bundle` → 产物落到 `out/NovelCrawler-Setup-X.Y.Z.exe` |
| 冒烟 | `installer/wizard-smoke.ps1` | 构建 `-Smoke` 包并跑 A/B/C 三阶段 |

### 运行与环境变量契约

- 用户双击 → 向导界面（WebView2 可用时）。
- `向导 /S`、`/S /D=路径`、`--silent`：壳内 `handle_silent()` 解出内层、转发 `/S`，自身不创建窗口。
- `--force-run`（旧 electron-updater 残留参数）识别并转交内层。
- WebView2 缺失：壳直接退化为「解包内层并跑经典 NSIS 界面」，与改造前行为一致（`run_classic()`）。
- 静默参数透传：

| 变量/参数 | 作用 |
| --- | --- |
| `/D=<dir>` 或 `NOVELCRAWLER_INSTALL_DIR` | 安装目录（`/D=` 优先；两者都会做安全校验） |
| `NOVELCRAWLER_SKIP_DESKTOP=1` | 跳过桌面快捷方式 |
| `NOVELCRAWLER_SKIP_STARTMENU=1` | 跳过开始菜单快捷方式 |
| `NOVELCRAWLER_LAUNCH_AFTER=1` | 安装完成后启动应用 |
| `NOVELCRAWLER_STAGE_FILE=<file>` | 内层把阶段写入该文件，壳轮询显示进度 |
| `NOVELCRAWLER_INSTALLER_DRY_RUN=1` | 仅壳：演示模式，不写任何文件（界面标注「演示模式」） |
| `NC_WIZARD_VERSION` / `NC_WIZARD_SMOKE` | 仅构建：界面展示版本 / 独立 Smoke GUID |

### 安全边界

- 壳与内层**双重**拒绝不安全目录：`validate_path`（壳，`/D=` 与环境变量都走）+ `ValidateInstallDir`（NSIS `.onInit`）。规则：必须绝对路径；不能是盘符/UNC 根；安装目录不能**等于或包含**受保护目录（`%SystemRoot%`、`Program Files`、`%ProgramData%`、`%USERPROFILE%`、`%LOCALAPPDATA%`、`%APPDATA%`、桌面/文档/下载等，否则卸载时 `RMDir /r` 会误删），也不能位于 `%SystemRoot%` / `%PUBLIC%` 之内。
- 安装进行中 `INSTALLING` 置位，壳阻止 `CloseRequested`（Alt+F4/F4/关闭按钮），避免只关窗口、后台继续写盘。
- 内层沿用既有约束：仅用户级安装、退出码语义不变、不触碰 `%APPDATA%\NovelCrawler`。

### 本机验证（2026-11-29）

- 构建（2026-11-29）：`build-installer.ps1` 产出正式包 `out/NovelCrawler-Setup-1.7.12.exe` 130,090,496 字节（约 124 MiB），内嵌内层 NSIS 126,549,227 字节；内嵌 `setup-embedded.exe` 与 `out/inner` 哈希一致；文件版本 `1.7.12`；产物完整性标签 `Medium`。冒烟包 130,128,384 字节。makensis 无编译警告。
- 界面：460×520 无边框透明窗、圆角/投影正常；标题栏拖动/最小化/关闭可用；默认路径、版本、演示模式文案正确；两项说明与底部「取消」在 520 高度内完整可见（无裁切）。正式产物同样验证：自动带出旧安装目录（用户桌面安装位置）。
- 流程：`NOVELCRAWLER_INSTALLER_DRY_RUN=1` 点「立即安装」→ 按钮变「正在安装…」并禁用 → 成功态「演示完成：未写入任何文件」，`%LOCALAPPDATA%\Programs\NovelCrawlerSmoke` 未创建。
- 静默冒烟（`wizard-smoke.ps1`）：A 阶段 `/S /D=` 中文+空格目录、快捷方式、注册项、卸载清理；B 阶段环境变量目录 + 跳过快捷方式；C 阶段 `/D=` 与环境变量指向系统目录均被拒绝且不落盘。A/B/C 全过（与 S9 相同的断言集）。NSI 常量修复后重建并再次全过。

### 构建命令

```bash
cd spike/csharp-webview2/installer
powershell -File build-installer.ps1            # 正式向导 → out/NovelCrawler-Setup-X.Y.Z.exe
powershell -File build-installer.ps1 -Smoke     # 冒烟向导 → out/NovelCrawlerSmoke-Setup-X.Y.Z.exe
powershell -File wizard-smoke.ps1               # 构建（冒烟）并跑 A/B/C
powershell -File wizard-smoke.ps1 -SkipBuild    # 复用已有冒烟产物
```

### 已知风险 / 注意

- **沙箱低完整性标签（本机特有）**：Qoder 会话给工作区树打了 `Mandatory Label\Low`（可继承），构建出的 exe 会带上它；Windows 用映像标签压低进程完整性，Low 进程写不了 `%LOCALAPPDATA%`/`%APPDATA%`，WebView2 初始化报 `拒绝访问 (os error 5)`（Tauri 表现为 `Failed to setup app`，进程直接退出、无窗口）。已确认与 Tauri 2.12.7/透明窗无关；`icacls <exe> /setintegritylevel M` 后立即正常。`pack.ps1`、`build-installer.ps1`、`wizard-smoke.ps1` 现在都会把产物提到 Medium（CI 无此标签，步骤无副作用）。换机/重开会话后若再次「构建成功但启动即崩」，先查 `icacls` 的 Mandatory Label。
- 外框依赖 WebView2 Runtime；缺失时回退经典 NSIS UI（安装能力不受影响，但看不到自绘界面）。
- Tauri 2.12.x 在部分环境有 `Failed to setup app` 报告（上游 issue #16587），本次已排除；若 CI/真机遇到同样日志，先按上一条件查完整性标签。
- 发布链路已切换（2026-11-29，人类确认）：`release.yml` / `csharp-host.yml` 改为调用 `build-installer.ps1`，并新增 Rust 工具链 + `Swatinem/rust-cache`；资产名仍是 `NovelCrawler-Setup-X.Y.Z.exe`，`latest.yml`/`.blockmap` 仍由 `scripts/make-update-info.mjs` 生成。首次换成向导后 CI 会多出一次 Rust 编译（约 5–8 分钟，有缓存后更快）。
- 旧 electron-updater 客户端（≤1.7.9）可能用 `--updated` 拉起新安装包：向导不把 `--updated` 当静默（与经典自研 NSIS 一致，会显示界面），`--force-run` 已识别；`/S`、`--silent` 为静默入口。
- 更新器拉起新安装包：`UpdateService.Install()` → `HostForm.LaunchInstaller()` **无参数**启动下载的 exe（`UseShellExecute=true`），经典 NSIS 与自绘向导都会显示安装界面，语义一致，无「静默升级变交互」回归。若以后要静默升级，再在 `LaunchInstaller` 里传 `/S`。
- 内层 NSIS 没有 `$COMMONAPPDATA` / `$COMMONPROGRAMS` 常量：ProgramData 用 `ReadEnvStr ... "PROGRAMDATA"`，公共程序目录用 `$COMMONSTARTMENU`；写错会让 makensis 报 `warning 6000` 并把对应比较变成空串。

## 未完成（按优先级）

### M1：换壳到可合并
1. ~~C# 更新器~~（已完成，见上）：仍需真机验证真实更新链路（302 + Range、NSIS 向导、退出重启）。
2. 单实例锁 + 二次启动聚焦（已完成）；按运行布局设置 `packaged`（已完成）；图标/AUMID（已完成）；启动 splash（已完成）。
3. 发布布局与打包：S9 已切换为 `NovelCrawler.exe + web/ + icon/`（无 `backend/`），`release.yml` 改为 .NET 10 + NSIS；真实更新链路（旧客户端 latest.yml、NSIS 向导、重启换版）仍需真机确认后再合并/发版。
4. 真机清单：真实更新下载（302+Range）、安装器拉起、通知、下载目录、外部链接、长时间后台轮询。

### M2：后端迁 C#
1. ~~先立 API 契约测试~~（已完成，见 `M2-PLAN.md` §2）：`m2/gen_route_inventory.py` 产出 159 条路由清单；`m2/contract_probe.py` 现有二十九场景（reads/settings/sources/shelf/progress/search/search_async/notes/book/online_read/download_txt/download_epub/task_control/files/read/epub/cover/mobile/comic/comic_net/comic_download/comic_tools/opds/verify/source_health/network/tunnel/sshd/webrtc）可对 Python 与 C# 分别录制并归一化（支持 `--only` 只跑指定场景）；`m2/compare_contracts.py` 做结构 diff。
2. ~~第一刀（S0+S1，存储层）~~（已完成，2026-11-28）：`NovelCrawler.Backend` 实现 ping/settings(GET/POST)/sources CRUD/source_toggle/source_rule/shelf CRUD/import/backup/reading_progress/notes，C# 侧六个契约场景与 Python 基线 **完全 MATCH**（含错误文案、字段顺序、落盘文件结构）。
3. ~~第二刀（S2，搜索）~~（已完成，2026-11-28）：`/api/search*` 五条路由已实现（HttpFetcher/Fuzzy/TitleClean/HtmlSearchParser/JsonPathLite/SearchService/SearchTasks）。夹具覆盖 GBK、POST、链接回退、空结果、拒连；sync + async 两场景与 Python 基线 **MATCH**。拼音反查（pypinyin 可选依赖）暂未移植。
4. ~~第三刀（S3，下载/导出）~~（已完成，2026-11-28）：实现 `Download/`（Downloader/DownloadTasks/Converter/BookDetail/BookFiles/Covers/EpubWriter/HtmlBookParser/TaskLog），接管 `/api/book`、`/api/online_read`、`/api/download`、`/api/status`、`/api/tasks_active`、`/api/tasks_all`、`/api/task_control`、`/api/task_history`、`/api/convert`；五场景与 Python 基线 **MATCH**。已知差距：PIL 本地封面生成未移植（无外链封面时不出图）；书源 `render`（Playwright）目录抓取按静态回退。
5. Kestrel 内部路由 + 未迁移路由继续反代 Python；全部迁完再拆 Python。Host 集成时 **`POST /api/settings` 暂不接管**（Python 侧带 TLS/隧道副作用，S8 再迁）。
6. ~~第四刀（S4，文件与阅读）~~（已完成，2026-11-28）：实现 `Reading/`（PyPath/PyQuote、TxtBookReader、EpubReader、HtmlExtract）并扩展 `CoverStore`（has_cover/内嵌封面/content_type），接管 `/api/files`、`/api/read_meta`、`/api/read`、`/api/epub_meta`、`/api/epub_read`、`/api/epub_asset`、`/api/cover`、`/api/book_cover`；四场景与 Python 基线 **MATCH**（全量十七场景回归 MATCH）。已知差距：`/api/cover` 验证中心 cookie 兜底未迁移；PIL 生成封面未移植；`epub_online*` 暂缓（依赖公网直链与临时缓存，随 S7 评估）。
7. ~~第五刀（S5，手机侧）~~（已完成，2026-11-28）：实现 `Mobile/`（MobileAuth 配对/令牌、MobileSync 暂存与导入、MobileBundle 离线包 v2、SyncSessions 会话任务、NetInfo 网卡、PdfPageCounter）并接管 `/api/mobile/*` 全部已迁路由与 `/api/sync_status`；mobile 场景（83 请求）与 Python 基线 **MATCH**（全量十八场景回归 MATCH）。已知差距：`kind=comic` 离线包交 Host 反代（S6）；PIL 生成封面未移植（探针预置 `.covers` 规避）；二维码 `pin`/`ssh` 暂为空（S8）。
8. ~~第六刀（S6a，漫画离线核心）~~（已完成，2026-11-28）：实现 `Comic/`（ComicSources 源与自定义规则、ComicSubs 订阅与地址修正、ComicShelf 书架、PdfImages PDF 页图/封面提取、ComicBundles 离线包）与 `ComicApi.cs`，接管 18 条漫画路由与 `/api/mobile/bundle?kind=comic`；comic 场景（75 请求）与 Python 基线 **MATCH**（全量十九场景回归 MATCH）。
9. ~~第七刀（S6b，漫画网络）~~（已完成，2026-11-29）：实现 `Comic/CimocEngine`（规则解释器）、`ComicHttp`（`_get`/`_req_plain`/`fetch_bytes` 语义）、`ComicService`（内置/自定义源分发与聚合）、`ComicImages`（SkiaSharp 图片与封面）、`ComicPdfFile`/`ComicDownloader`（PDF 写出/压缩/拆分/逐话下载）、`ComicSearchTasks`/`ComicTasks`（异步搜索与刷新任务）、`RepoResolver`（GitHub 仓库探测）、`ComicNetApi.cs`，接管 23 条路由并把漫画任务并入 `/api/status|tasks_active|tasks_all|task_control`（`tN` 序列与章节下载共享）；三场景（91 请求）与 Python 基线 **MATCH**（全量二十二场景回归 MATCH）。附带修复 Python 缺陷 `_refresh_comic_base_table` 的自定义源 KeyError。已知差距：压缩重编码与 PIL 不逐字节一致；PDF 仍只支持经典 xref + 明文对象。
10. ~~第八刀（S7，OPDS/验证中心/书源体检）~~（已完成，2026-11-29）：实现 `Opds/`（解析/客户端/本地直抓/任务）、`Verify/`（cookie 存储/Playwright 有头验证，`Microsoft.Playwright` 1.65.1）、`SourceHealth.cs`，接管 14 条路由并让 OPDS 任务并入 `/api/status|tasks_active|tasks_all|task_control`；三场景（66 请求）与 Python 基线 **MATCH**（全量二十五场景回归 MATCH）。已知差距：`/api/cover` 的验证中心 cookie 兜底未接入；PIL 生成封面仍未移植；有头浏览器/外部站点路径依赖网络，不在契约内。
11. ~~第九刀（S8a，TLS/网络诊断）~~（已完成，2026-11-29）：实现 `Runtime/BackendRuntime`、`Tls/`（TlsStore/HttpsTerminator，BouncyCastle TLS1.2）、`Network/`（Diagnostics/Hotspot/Qr），接管 `/api/network`、`/api/doctor`、`/api/net_probe`、`/api/tls`、`/tls/ca.crt`、`/api/hotspot*`、`/api/qr`、`/api/firewall_allow`，并新增 `GuardAsync`（403/401 与匿名白名单）与 HTTPS-only 301；`network` 场景（14 请求）与 Python 基线 **MATCH**（全量二十六场景回归 MATCH）。已知差距：TLS1.3 未启用；`/api/hotspot`、`/api/firewall_allow` 依赖系统工具不进契约。
12. ~~第十刀（S8b，内建 SSH）~~（已完成，2026-11-29）：实现 `Ssh/SshdService.cs`（FxSsh 1.4.0）并接管 `/api/sshd` GET/POST 与配对二维码的 `ssh`/`ssh_password` 字段；密码 14 位存 settings、主机密钥落数据目录 `sshd/host_rsa`，只允许密码认证、direct-tcpip 且目标固定主端口。`sshd` 场景（17 请求，含 paramiko 真实登录/转发/阻断）与 Python 基线 **MATCH**（全量二十七场景回归 MATCH）。已知差异：FxSsh 的非回环通道「先确认再关闭」、session 通道被接受但命令必失败（安全等价）；`reset_password` 在 C# 立即生效（Python 需重启）。真实手机 SSH 隧道仍需真机回归。
13. ~~第十一刀（S8c，隧道）~~（已完成，2026-11-29）：实现 `Network/TunnelManager.cs`（对齐 `novel/tunnel.py`：进程守护/环形日志/URL 提取与厂商过滤/世代防旧线程/3s 退避重启/非 POSIX 拆参/ssh 预设/客户端扫描），接管 `/api/tunnel` GET/POST 与 `/api/tunnel_presets`，启动自启并入 `BackendRuntime`/`ApiServer`，配对候选把隧道 URL 置顶；`tunnel` 场景（18 请求，假客户端脚本）与 Python 基线 **MATCH**（全量二十八场景回归 MATCH）。已知差距：`start_auto` 依赖公网 ssh 服务不进契约；真实厂商客户端与断线重启需真机回归。
14. ~~第十二刀（S8d，WebRTC/MQTT/摄像头）~~（已完成，2026-11-29）：实现 `Network/WrtcManager.cs`（对齐 `novel/webrtc.py`：offer 无 trickle、连接码压缩、ICE hints、DataChannel HTTP 桥接、会话过期清理）、`SignalBus.cs`（MQTT-over-WSS，三个公共 broker，主题由 offer 派生）、`CamScanner.cs`（OpenCvSharp4 扫码），接管 `/api/webrtc/offer|status|answer|stop|cam`；`webrtc` 场景（20 请求）与 Python 基线 **MATCH**（全量二十九场景回归 MATCH）。已知差距：SDP/ICE 字节与公共 broker/摄像头帧率不进契约；真实手机直连、自动回传与 PC 扫码需真机回归。
15. ~~第十三刀（S9，拆 Python/发布链路）~~（已完成，2026-11-29，分支 `feat/csharp-host-release`）：Host 进程内引用 Backend，删除 Python 子进程/反代；`installer/pack.ps1` 只拼装 `web/` + `icon/`，安装器复用旧 GUID/目录并清理 Electron 残留；`release.yml` 改 .NET 10 + NSIS，新增 `scripts/make-update-info.mjs` 产出 `latest.yml` + `.blockmap` 兼容旧 electron-updater 客户端。本地已完成四阶段安装器冒烟、安装态启动与 API/静态/PDF Range 实测。剩余：真实旧版→新版自动更新、真机 WebRTC/SSH/隧道回归；分支未推送、未打 tag。

## 运行

```bash
# 前端产物（仓库根）
npm run build:web

# 调试运行（.NET 10 SDK 在用户目录时用 dotnet 启动 dll）
spike/csharp-webview2/run.ps1 -DataDir <临时目录>

# 自包含发布（推荐本机验证，避免框架依赖找不到运行时）
cd spike/csharp-webview2
dotnet publish NovelCrawler.Host/NovelCrawler.Host.csproj -c Release -r win-x64 \
  --self-contained true -p:DebugType=None -o publish/sc

# 生产安装包（makensis 走 Tauri/electron-builder 缓存或 Program Files；产物在 installer/out/）
cd spike/csharp-webview2/installer
powershell -File pack.ps1                 # 自包含，需先有 static/app 与 static/mobile-app
powershell -File pack.ps1 -Smoke          # 独立 GUID/名称的冒烟包
powershell -File smoke.ps1                # 隔离四阶段冒烟（自动构建 + 清理）
node ../../../scripts/make-update-info.mjs  # 生成 latest.yml + .exe.blockmap（CI 同样执行）

# 安装器行为
NovelCrawler-Setup-X.Y.Z.exe /S /D=C:\path\to\install   # 静默指定目录


# 参数
--web-root <dir>      指定 static 根目录（含 app/、mobile-app/；默认 exe 同级 web/，回退仓库 static）
--data-dir <dir>      用户数据根（其下自动建 data/logs/webview2；别名 --user-data-dir）
--port <n>            固定主端口（默认随机回环端口）
--devtools-port <n>   开 CDP 调试端口

# 更新器调试（仅 Debug 构建读取，发布版忽略）
NOVEL_UPDATE_API=http://127.0.0.1:PORT   假 GitHub 服务地址（本机 E2E 用）
NOVEL_HOST_PACKAGED=1                    强制打包态（否则 check() 一律返回 dev 事件）
```

框架依赖版 exe 只认标准 .NET 安装路径；本机 SDK 在 `%USERPROFILE%\.dotnet` 时请用 `dotnet <dll>` 或设 `DOTNET_ROOT`，否则会弹「You must install or update .NET」。本机用 PowerShell `Start-Process`（走 ShellExecute）拉起 bin 下的未签名 apphost 还会先弹「打开文件-安全警告」；冒烟脚本改用 `ProcessStartInfo { UseShellExecute = false }` 直接 CreateProcess 绕过。

## 关键文件

- `NovelCrawler.Host/Program.cs`：启动入口、数据目录、AUMID、日志。
- `NovelCrawler.Host/StartupContext.cs`：splash → 内置 Kestrel 启动 → 主窗口的启动编排与清理。
- `NovelCrawler.Backend/BackendInfo.cs`：宿主注入的版本、静态根、图标根、shim 与首页 HTML 变换。
- `NovelCrawler.Host/SplashForm.cs`：自绘启动页（深色、书字标记、滑动进度条）。
- `NovelCrawler.Host/HostForm.cs`：WebView2、窗口控制、桥方法、下载/导航/权限、窗态、Runtime 检测。
- `NovelCrawler.Host/ShimScript.cs`：注入前端的 `window.desktop` 与 JSON-RPC。
- `NovelCrawler.Backend/ApiRouter.Web.cs`：静态站点（`/app`、`/m`、经典页面、`/icon`、`/downloads`、PDF Range、附件下载）与 shim 注入。
- `NovelCrawler.Host/UpdateService.cs`：更新检查/下载/校验/安装（对齐 Electron 版语义）。
- `NovelCrawler.Host/HostPaths.cs` / `HostOptions.cs`：路径解析与命令行。
- `NovelCrawler.Host/NativeMethods.cs`：标题栏拖动。
- `installer/NovelCrawler.nsi`：按用户安装、升级钩子、卸载器（复用旧 GUID）。
- `installer/pack.ps1`：发布宿主、拼装 `web/`（static 全量）+ `icon/`、调 makensis。
- `installer/smoke.ps1`：独立 GUID 的四阶段隔离冒烟。
- `scripts/make-update-info.mjs`：生成 `latest.yml` 与 `.exe.blockmap`。
- `.github/workflows/csharp-host.yml`：仅构建 artifact 的试运行 workflow（不发布）。
- `NovelCrawler.Backend/ApiRouter.cs`：全部已迁移路由（S1–S9；漫画/OPDS 任务并入状态/面板/控制路由；`GuardAsync` 鉴权与 HTTPS-only 301）。
- `NovelCrawler.Backend/Ssh/SshdService.cs`：内建 SSH 服务端（FxSsh 1.4.0，密码认证 + 仅 direct-tcpip + 目标固定主端口，主机密钥 `sshd/host_rsa`）；`BackendRuntime` 启动/释放时启停。
- `NovelCrawler.Backend/Runtime/BackendRuntime.cs`：主端口、TLS 热启停、地址缓存、TLS 反代来源识别、隧道自启，以及 WebRTC/云端信令/摄像头扫码实例的创建与释放。
- `NovelCrawler.Backend/Tls/`：`TlsStore`（CA + 网卡 SAN 重签 + pin/meta）、`HttpsTerminator`（BouncyCastle TLS1.2 终止器，转发回环）。
- `NovelCrawler.Backend/Network/`：`Diagnostics`（体检/自连/防火墙/sshd）、`Hotspot`（热点检测）、`TunnelManager`（隧道客户端守护/日志/地址抓取/预设与客户端扫描）、`WrtcManager`（SIPSorcery 会话/DataChannel 桥接/事件日志）、`SignalBus`（MQTT over WSS 信令）、`CamScanner`（OpenCvSharp 扫码）；二维码在 `ApiRouter` 内用 QRCoder 生成。
- `NovelCrawler.Backend/Comic/`：漫画切片——`ComicSources`（源注册与自定义规则导入）、`ComicSubs`（订阅、地址修正、刷新）、`ComicShelf`（书架存储）、`PdfImages`（零依赖 PDF 页图/封面提取）、`ComicBundles`（离线包 manifest）、`CimocEngine`（内置/自定义规则解释器）、`ComicHttp`（限速/冷却/退避/编码）、`ComicService`（源分发与搜索聚合）、`ComicImages`（SkiaSharp 图片嗅探/封面/重编码）、`ComicPdfFile`/`ComicDownloader`（PDF 写出、压缩、拆分、逐话下载）、`ComicSearchTasks`/`ComicTasks`（异步搜索与订阅/书架刷新任务）、`RepoResolver`（GitHub 仓库探测）；`ComicNetApi.cs` 为对应路由处理器，`Resources/comic_rules.json` 由 `gen_defaults.py` 导出。
- `NovelCrawler.Backend/{ConfigStore,ShelfStore,ReadingProgressStore,NotesStore}.cs`：数据层，语义逐项对齐 `novel/*.py`。
- `NovelCrawler.Backend/Search/`：搜索切片——`HttpFetcher`（UA/冷却/限速/退避/编码）、`Fuzzy`/`TitleClean`（候选词与书名清洗）、`HtmlSearchParser`（AngleSharp）、`JsonPathLite`（api_rules 书源）、`SearchService`（search_source/search_all）、`SearchTasks`（异步任务表）。
- `NovelCrawler.Backend/JsonUtil.cs`：Python 风格 truthiness/取整；CLR 数值走 JSON 字面量兜底。
- `NovelCrawler.ApiDev/`：独立控制台入口（`--data-dir`/`--port`），供契约采集拉起。
- `m2/contract_probe.py` / `m2/compare_contracts.py` / `m2/gen_route_inventory.py` / `m2/gen_defaults.py`：契约基线工具。
- `m2/fixture_server.py`：搜索契约用的本地书源夹具（不访问真实站点）。

## 已知风险

- WinForms 不支持裁剪，自包含体积锁在 ~147 MB；若体积是第一目标，可评估「原生 Win32 + WebView2（不用 WinForms）」换取可裁剪，但开发量更高。
- WebView2 Runtime 是外部依赖（Win10/11 通常自带 Edge 即有）；宿主与安装器均已加检测/提示，但“未安装 Runtime”的分支未在真机复现验证。
- 有本地崩溃日志（`host.log`）与 UI 线程兜底对话框，但**无远程崩溃上报**；真机遇到 WebView2 进程崩溃时目前只记录，不会自动重建页面。
- 最大化/还原动画跟随系统「最小化/最大化时动画」设置（本机已开启）；系统关闭该效果时原生窗口同样无动画。拖拽还原已用真实鼠标验证（含最大化 → 拖出 → 1280×840）。
- Win11「悬停最大化按钮弹出 Snap Layouts」未实现（自定义标题栏按钮位于 WebView 内，拿不到 `HTMAXBUTTON`）；Electron 现行自绘标题栏同样没有，非回退项。
- 真实更新链路（1.7.12 Electron → 新 C# 安装包）尚未真机走通：本地只验证了安装器升级钩子、静默安装/卸载与 C# 更新器假 GitHub E2E；`latest.yml`/blockmap 的 electron-updater 兼容性只做了格式与哈希校验，未用旧客户端实际升级。
- **本机环境限制**：从仓库目录直接运行 NSIS 安装器会立即退出 2（复制到 `%TEMP%`/桌面即正常，已排除 MOTW、Smart App Control、Defender ASR；疑为第三方安全软件对工作区路径的拦截）。冒烟脚本因此把安装包暂存到 `%TEMP%\NovelCrawlerSmoke` 再运行，与真实更新器「下载到临时目录再执行」一致；CI 构建目录为 ASCII 路径，不受影响。
- **本机沙箱（Qoder 终端）限制**：宿主进程在 `%TEMP%` 下 `Directory.CreateDirectory` 会被拒（UnauthorizedAccessException），冒烟数据目录因此放仓库内 `.tmp_verify/`（已 gitignore）；从资源管理器正常启动不受影响。
- CI 发布链路已改造但**未实际运行**（分支未推送）；首次跑通前不要把 tag 当作可发布。artifact 试运行 workflow 仍可手动触发，只出安装包/更新元数据。
- 新安装包为自包含 .NET 10（~121 MB）。如需缩小，可改框架依赖版（要求预装 .NET 10 Desktop + ASP.NET Core Runtime），但升级用户缺运行时会直接打不开。
- 更新器 E2E 用的是假 GitHub API 与本机 stub「安装器」，真实链路（302+Range 续传、NSIS 向导、安装后重启、SmartScreen 提示）仍需真机确认；更新设置与 Electron 共用 `<userData>/updater.json`，字段已兼容。
- 安装包未签名：用户从浏览器下载触发 MOTW 时仍可能出现 SmartScreen 提示（与现有 Electron 包一致）；后续若要消除需代码签名。
