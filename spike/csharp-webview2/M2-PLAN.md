# M2：后端迁 C#（执行计划）

> 分支 `feat/csharp-host-release` · 2026-11-28 起 · S9 已在该分支切换发布链路（`release.yml` 改 .NET 10 + NSIS），**未推送、未打 tag、未发版**。
> 目标：用 C# 替换 Python/PyInstaller 后端，最终安装包不再携带 `backend/NovelCrawlerBackend.exe`（S9 已达成）。

## 1. 总策略

```text
WebView2 ──→ C# Kestrel（同源，127.0.0.1:随机端口）
              ├─ 已迁移路由 → C# 实现（直接读写数据目录）
              └─ 未迁移路由 → 流式反代 Python 后端（迁移期兜底）
```

- **同源单端口**保持不变；前端、手机 Web、离线包路径全部继续由 C# 宿主托管。
- 每个切片必须满足：Python 契约基线 → C# 实现 → 同一 fixture 对比通过 → 才允许把该路由从反代名单移除。
- 后端进程在全部路由迁完前保留；`BackendProcess` 与 `--no-backend` 调试模式仅在 S9 前有效（S9 已删除，全部路由运行在 Host 进程内）。
- 迁移期 C# 只接管**本机回环**请求中的已迁移路由；局域网/手机请求暂时继续走 Python，避免在 C# 侧重复实现鉴权前扩大攻击面。
- 数据目录完全沿用现有布局（`NOVEL_DATA_DIR` → `%APPDATA%\NovelCrawler\data`），不迁移、不改名、不双写副本。

## 2. 验收基线：契约测试

1. `m2/gen_route_inventory.py` 静态解析 `gui_server.py` 的 GET/POST if 链，产出 `m2/routes.json` / `routes.md`（当前 159 条匹配）。
2. `m2/contract_probe.py` 用**隔离数据目录 + 合成 fixture**启动目标后端，按场景执行请求：
   - 归一化易变字段（临时路径、时间戳、随机端口、主机名）；
   - 记录 HTTP 状态、JSON 键结构/类型、错误文案、落盘文件结构；
   - 同一场景可分别对 Python 与 C# 运行并 diff。
3. 每个切片把对应场景加入 `m2/scenarios/*.json`；对比失败即视为未完成。
4. 网络相关接口（搜索/目录/正文）不访问真实站点：用本地 `http.server` 夹具模拟书源响应，保证可重复。

## 3. 切片顺序

| 切片 | 范围 | 状态 |
| --- | --- | --- |
| S0 | C# 数据目录、JSON 原子读写、路由框架、反代兜底、契约工具 | 已完成（2026-11-28，六场景契约 MATCH） |
| S1 | `paths/config/bookshelf/reading_progress/source_registry`：ping、settings、sources/toggle/rule、shelf CRUD/import/backup、reading_progress、notes | 已完成（同上；Host 集成未接，见 §4 注） |
| S2 | `search`：fetcher（编码/超时/代理/证书）、规则解析、聚合搜索、异步任务与进度 | 已完成（2026-11-28，search/search_async 契约 MATCH） |
| S3 | `download/export`：章节抓取、并发/限速、TXT/EPUB 写出、任务状态、下载历史 | 已完成（2026-11-28，book/online_read/download_txt/download_epub/task_control 契约 MATCH） |
| S4 | 文件与阅读：files/read/read_meta/cover/epub_*、task_history | 已完成（2026-11-28，files/read/epub/cover 契约 MATCH；`epub_online*` 暂缓，随 S7 评估） |
| S5 | 手机侧：mobile catalog/bundle/progress、配对与设备、同步 request/upload/ack/import | 已完成（2026-11-28，mobile 场景契约 MATCH；漫画离线包暂交 S6） |
| S6 | 漫画：搜索/目录/页图/PDF/书架/订阅/离线包/下载/压缩拆分 | S6a + S6b 已完成（2026-11-28 / 2026-11-29，comic/comic_net/comic_download/comic_tools 契约 MATCH） |
| S7 | OPDS、验证中心（Playwright）、书源健康检查 | 已完成（2026-11-29，opds/verify/source_health 契约 MATCH；全量二十五场景回归 MATCH） |
| S8 | 远程连接：TLS/证书固定、SSH、隧道、热点、WebRTC/MQTT | S8a/S8b/S8c/S8d 已完成（2026-11-29，network/tunnel/sshd/webrtc 契约 MATCH；全量二十九场景回归 MATCH）；真实手机直连、公共 MQTT 与摄像头扫码需真机回归 |
| S9 | 拆 Python：安装包移除后端、CI 改 C# 构建、发布链路切换 | 已完成（2026-11-29，分支 `feat/csharp-host-release`）：Host 进程内后端、安装器无 `backend/`、`release.yml` 改 .NET 10 + NSIS + latest.yml/blockmap；四阶段冒烟与安装态启动通过，真实更新与真机回归待做 |

## 4. 第一切片（S1）路由与依赖

默认数据文件（与 `novel/paths.py` 一致）：

```text
config.json  sources[] / source_states{} / settings{}
bookshelf.json
reading_progress.json
notes.json
source_candidates.json
```

首批接管：

| Method | 路由 | Python 处理器 | 说明 |
| --- | --- | --- | --- |
| GET | `/api/ping` | 内联 | `{ok:1,t}` |
| GET | `/api/settings` | `_api_settings` | 书源 + settings + data_dir/default_out |
| POST | `/api/settings` | `_api_save_settings` | 合并写回 settings |
| GET | `/api/sources` | 内联 | `{sources:[...]}` |
| POST | `/api/sources` | `_api_add_source` / `_api_update_source` | 按 body 是否含 `base` 分派 |
| POST | `/api/source_toggle` | `_api_toggle_source` | 内置源写 `source_states` |
| GET | `/api/source_rule` | `_api_source_rule` | 单源导出 JSON 文本 |
| GET | `/api/shelf` | `_api_shelf_list` | 需补 `local_chapters/local_file/local_epub` |
| POST | `/api/shelf` | `_api_shelf_add` | URL 去重 |
| POST | `/api/shelf/update` | `_api_shelf_update` | tags/category/rating |
| POST | `/api/shelf_import` | `_api_shelf_import` | 合并导入 |
| GET | `/api/shelf_backup` | `_api_shelf_backup` | 附件导出 |
| GET/POST | `/api/reading_progress` | `_api_reading_progress(_save)` | 逐章合并、连续前缀百分比 |
| GET/POST | `/api/notes` | notes 处理器 | 纯 JSON 存取 |

S1 阶段暂不接管（后续切片陆续迁移；WebRTC 已在 S8d 接管）：`/api/search*`、`/api/book`、`/api/download`、`/api/files`、`/api/mobile/*`（除 progress 外）、漫画/OPDS/TLS/SSH/隧道。

> **S1 实现注记（2026-11-28）**：C# 已实现上表全部路由并通过契约对比，代码在 `NovelCrawler.Backend/ApiRouter.cs`。
> Host 集成时 `POST /api/settings` 暂不接管——Python 侧该路由带 TLS/HTTPS/隧道副作用（S8 才迁移），
> 迁移期仍反代 Python，避免 C# 吞掉副作用导致设置不生效。

### S2 实现注记（2026-11-28）

- 路由：`/api/search`（同步）、`/api/search_async`、`/api/search_progress`、`/api/search_pause`、`/api/search_result`；
  直连读取 settings 的 `proxy`/`verify_ssl`/`search_timeout`，与 Python `_sync_fetcher` + `_run` 口径一致。
- 代码：`Search/HttpFetcher.cs`（UA 池/源冷却/同域限速/重试退避/GBK 兜底）、`Search/Fuzzy.cs` + `Search/TitleClean.cs`
  （候选词与书名清洗逐条移植）、`Search/HtmlSearchParser.cs`（AngleSharp 对齐 BeautifulSoup 选择器）、
  `Search/JsonPathLite.cs`（api_rules 书源）、`Search/SearchService.cs`（search_source/search_all/聚合/超时收口）、
  `Search/SearchTasks.cs`（异步任务表、失败源缓存、结果一次性取走）。
- 契约夹具：`m2/fixture_server.py` 本地书源（span.name 解析、链接回退、GBK、POST 表单、空结果、拒连），
  场景见 `m2/contract_probe.py` 的 `search` / `search_async`；错误文案与 task_id 已归一化。
- 取舍：拼音反查（pypinyin 可选依赖）未移植，仅影响拼音输入命中中文别名；`search_timeout` 为 0/负值时不限时。

### S5 实现注记（2026-11-28）

- 路由：`/api/mobile/ping`、`pair/start`、`pair/confirm`、`devices`（GET）、`devices/revoke`、
  `progress`（GET/POST）、`catalog`、`bundle`、`sync/pending|local|upload|request|ack|import|discard`、
  `/api/sync_status`；`/api/reading_progress` 的设备语义沿用 S1（本机直连视作 `local`，不认令牌）。
- 代码：`Mobile/MobileAuth.cs`（配对码 TTL、失败窗口与限流、令牌 SHA-256）、`Mobile/MobileSync.cs`
  （暂存区、导入改名「（手机）」）、`Mobile/MobileBundle.cs`（BUNDLE_VERSION=2）、`Mobile/SyncSessions.cs`
  （会话/任务，任务按 t0 排序）、`Mobile/NetInfo.cs`（GetAdaptersAddresses 网卡分类）、
  `Mobile/PdfPageCounter.cs`（页数正则）、`Reading/PyPath.cs`（与 urllib quote 对齐）。
- 契约：`m2/contract_probe.py` 新增 `mobile` 场景（83 请求），ZIP 离线包按条目哈希 + manifest 结构比对，
  JSON 条目归一化后按 `sort_keys` 算哈希、资源比原始字节；配对码/令牌/监听端口在录制期擦除，
  sync 任务的 `size/sent` 记 `<BYTES>`。夹具新增确定性 mini PDF（2 页）与无源封面的 `.covers` 预置。
- 事故注记：`ZipFile.Open(path, ZipArchiveMode.Create)` 是 **CreateNew** 语义，路径已存在直接抛
  IOException（曾因打包前预创建空 tmp 导致离线包全 500）；`JsonArray.Add` 不接受已挂父节点的节点
  （`ListDevices` 曾因此 500，需 `DeepClone()`）。
- 差距：`kind=comic` 离线包未实现，交 Host 反代（S6）；PIL 生成封面未移植（无源封面时 `has_cover=false`，
  探针用预置封面规避）；二维码 `pin`/`ssh` 参数暂为空串（S8）。

### S6 实现注记（2026-11-28）

- 路由（S6a 离线核心，18 条）：`/api/comic_sources`、`/api/comic_source_toggle`、`/api/comic_source_import`、
  `/api/comic_subscriptions`（GET/POST）、`/api/comic_subscriptions/pending`（GET/POST，url 走 query）、
  `/api/comic_base_apply`、`/api/comic_shelf`（GET/POST）、`/api/comic_shelf/del`、`/api/comic_shelf_import`、
  `/api/comic_shelf_backup`、`/api/comic_files`、`/api/comic_pdf_meta`、`/api/comic_page_meta`、
  `/api/comic_page_image`、`/api/comic_cover`、`/api/comic_pack`，以及 `/api/mobile/bundle?kind=comic`（单话 + `all=1`）。
- 代码：`Comic/ComicSources.cs`（10 个内置源、启停状态、自定义规则导入与键名清洗）、`Comic/ComicSubs.cs`
  （4 条默认订阅、GitHub `/blob/` 直链改写、地址修正应用）、`Comic/ComicShelf.cs`（added 倒序、
  source+comic_id 去重）、`Comic/PdfImages.cs`（PDF 对象扫描 + `/Kids` 页序 + DCT 直通，非 JPEG 页/越界回退
  内置白页 JPEG）、`Comic/ComicBundles.cs`（离线包 manifest 对齐 `novel/mobile_bundle.py`，页图 ZIP_STORED）、
  `ComicApi.cs`（路由处理器）。
- 封面：`PdfImages.ExtractFirstImage` 移植 `novel/pdfcover.py`（Flate + PNG/TIFF 预测器、CMYK/灰度转 RGB、
  纯托管 PNG 重建），封面二进制按哈希比对一致。
- 契约：comic 场景 75 请求——源启停/导入、订阅增删查与地址修正、书架 CRUD/导入、PDF 元数据与页数、
  页图/封面二进制、整本 ZIP（条目按源 PDF 字节哈希）、手机漫画离线包（manifest 归一化哈希 + 页图掩码），MATCH。
- 取舍：PDF 解析仅覆盖经典 xref + 明文对象（本项目 img2pdf 产物即此形态），对象流/加密 PDF 不支持；
  整文件读入内存，超大 PDF 需后续流式化；非 JPEG 页图用内置白页 JPEG 占位（Python 走 PIL 重编码，探针已掩码）。

### S6b 实现注记（2026-11-29）

- 路由（23 条）：`/api/comic_search`（同步，多源聚合与错误归并）、`/api/comic_search_async|progress|result`
  （异步任务，batches 为增量、errors/sources 全量，result 取走即删）、`/api/comic_toc`、`/api/comic_pages`、
  `/api/comic_img`（图片代理，SSRF 仅公网）、`/api/comic_download`、`/api/comic_compress`、`/api/comic_split`、
  `/api/comic_source_test`、`/api/comic_subscriptions/refresh`、`/api/comic_shelf/refresh`、
  `DELETE /api/comic_subscriptions`、`DELETE /api/comic_source`；漫画任务并入 `/api/status`、`/api/tasks_active`、
  `/api/tasks_all`、`/api/task_control`，任务号与章节下载共享 `tN` 序列（Python `_next_task_id` 全局自增）。
- 代码：`Comic/CimocEngine.cs`（规则解释器：selector json/regex/lazy/base64_json、`{kw}/{cid}/{ep}/{base}` 模板、
  域名候选轮换、404/500 分派）、`Comic/ComicHttp.cs`（`_get`/`_req_plain`/`fetch_bytes` 语义：429/503 冷却、
  5xx 退避、4xx 重试后 `HTTPError` 文案）、`Comic/ComicService.cs`（内置源 + 自定义源统一分发、搜索聚合）、
  `Comic/ComicImages.cs`（封面/页图、图片嗅探、SSRF 校验、PIL 等价 JPEG 生成改用 SkiaSharp）、
  `Comic/ComicPdfFile.cs`（PDF 读写/页抽取/压缩入口）、`Comic/ComicDownloader.cs`（逐话抓取→PDF、省流压缩、
  按页/按话拆分）、`Comic/ComicSearchTasks.cs`、`Comic/ComicTasks.cs`（订阅/书架刷新任务）、
  `Comic/RepoResolver.cs`（GitHub 仓库/文件探测）、`ComicNetApi.cs`；内置规则由 `m2/gen_defaults.py` 从
  `novel/comic_cimoc.py::RULES` 导出为 `Resources/comic_rules.json`（与 defaults.json 同脚本生成，逐字节一致）。
- 依赖：新增 `SkiaSharp` + `SkiaSharp.NativeAssets.Win32`（替代 Python PIL 做封面 JPEG 与省流重编码；
  打包体积会增大，S9 评估时一并核对）。
- 契约：新增 `comic_net`（59 请求）、`comic_download`（16）、`comic_tools`（16）三场景。夹具是本地
  `http.server` 上的 5 个规则源（含同址源、404/500 源、POST 表单源）；漫画图统一 16×16 JPEG
  （1×1 会被 img2pdf 的 3pt 页尺寸下限拒绝），并预置 7 页长卷 PDF 供压缩/拆分。异步搜索的 batches 按轮询时点
  分批取走，累计后按 source_key 排序合成一条记录再比对。
- 修复（Python 产品缺陷）：`novel/comic.py::_refresh_comic_base_table` 原用 `if k in rname` 判断却索引
  `RULES[k]`，自定义源命中该分支直接 `KeyError`（订阅含自定义源时刷新任务失败、pending 为空）；改为
  `if k in RULES`，自定义源按规则自身 base 比较。
- 取舍：Python 侧 `RULES` 变更后必须重跑 `gen_defaults.py`，否则 C# 内置源规则漂移；`comic_compress` 的
  重编码字节与 PIL 不可能逐字节一致，探针按页数与内嵌图哈希比对并对 `_压缩` 产物掩码图片字节。

### S7 实现注记（2026-11-29）

- 路由（14 条）：OPDS `/api/opds`（GET，默认 `https://opds.wol.moe/zh_CN`，搜索地址超时 35s/目录 20s，
  403 带 `opds_cookies.json` 重试、按响应 charset 解码含 GBK）、`/api/opds_download`（POST，mode 仅
  server/local）、`/api/opds_challenge`（POST，有头浏览器过验证后写 OPDS cookies）；验证中心
  `/api/verify_status`、`/api/verify_pending`（GET/DELETE）、`/api/verify_capability`、`/api/verify`（POST/DELETE）、
  `/api/verify_open`、`/api/verify_cookie`；书源体检 `/api/source_health`（POST 启动/GET 同义）、
  `/api/source_health_status`。OPDS 任务并入 `/api/status`、`/api/tasks_active`、`/api/tasks_all`、
  `/api/task_control`（暂停一律 400、仅服务端轮询可切换本地抓取、停止置 cancelled）。
- 代码：`Opds/OpdsParser.cs`（OPDS 1.x/2.x 导航与条目解析）、`Opds/OpdsClient.cs`（403 cookie 重试、
  charset 解码）、`Opds/Wenku8.cs`（本地直抓：目录/卷/章节 HTML 清洗完整移植）、`Opds/OpdsTasks.cs`
  （任务字典逐键复刻：server 轮询 indeterminate/elapsed、local 直抓不进 indeterminate、外层切换复位 mode
  而 30s 睡眠循环切换不复位、终态顺序 out_path/done/total/state→日志→书架上架→封面）；`Verify/VerifyStore.cs`
  （verify_cookies.json / verify_pending.json、7 天 TTL、粘贴 Cookie 解析）、`Verify/BrowserService.cs`
  （能力体检、有头 Chrome/Edge/内置 Chromium 启动、挑战页探测、`StorageStateAsync` 取 cookie）；
  `SourceHealth.cs`（8 并发探测、status<500 存活、死源逐个复核后 custom→停用源/内置→source_states）；
  `OpdsApi.cs`、`VerifyApi.cs`；`BackendPaths` 新增 `verify_cookies.json`、`verify_pending.json`、
  `opds_cookies.json` 三个数据路径。
- 依赖：新增 `Microsoft.Playwright` 1.65.1（驱动随输出目录 `.playwright/`，与 Python playwright 无共享要求）；
  `BrowserService` 以 storageState JSON 取 cookies，规避 .NET 端 Cookie.SameSite 类型差异。
- 契约：新增 `opds`（解析/下载任务三终态与切换/停止、坏参数）、`verify`（状态/待验证/能力/粘贴 Cookie 成功与
  失败文案/浏览器打开参数错误/手动兜底）、`source_health`（启动 409/状态键演化/死源停用落盘）三场景；
  有头浏览器合法路径与外部站点不进契约（只测参数错误与本地夹具）。全量二十五场景回归 MATCH。
- 取舍：真实有头验证、wenku8 直抓、真实 OPDS 站点依赖网络，契约只覆盖可离线复现部分；`/api/cover` 的
  验证中心 cookie 兜底本次未接入（CoverAsync 仍不读 verify_cookies.json），PIL 生成封面仍未移植。

### S8a 实现注记（2026-11-29）

- 路由（10 条）：`/api/network`（30s 缓存，adapters/candidates/primary/qr_b64）、`/api/doctor`、`/api/net_probe`、
  `/api/tls`（GET/POST 热启停）、`/tls/ca.crt`、`/api/hotspot`（GET 含 `?force=1`）、`/api/hotspot/open`、
  `/api/qr`、`/api/firewall_allow`；`_guard` 鉴权中间件同步落地（匿名白名单仍只有 ping/mobile ping/pair confirm）。
- 代码：`Runtime/BackendRuntime.cs`（主端口、TLS 热启停、30s 地址缓存、TLS 转发识别）、`Tls/TlsStore.cs`
  （本地 CA + 按网卡 SAN 重签，复用 CA 私钥与 meta.json，pin=CA DER sha256 前 16 字节 base64url）、
  `Tls/HttpsTerminator.cs`（托管 TLS 终止器，剥客户端转发头并补 `X-NC-TLS`/`X-Forwarded-For` 后转发回环）、
  `Network/Diagnostics.cs`（回环/TLS 手握手自连、防火墙注册表规则、sshd 状态、体检组装）、
  `Network/Hotspot.cs`；二维码由 `ApiRouter` 内 QRCoder 生成；`ApiRouter` 新增 `GuardAsync`（403 `lan_disabled` / 401 `unauthorized`，
  回环直连放行，TLS 反代请求按 `X-NC-TLS + X-Forwarded-For` 还原真实来源）与 HTTPS-only 301。
- **TLS 实现取舍**：Windows Schannel/SslStream 拒绝 PEM 载入的临时私钥
  （`does not support ephemeral keys`），持久化 PFX/CNG 在本机沙箱被拒（Access denied），
  故终止器改用 **BouncyCastle.Cryptography 2.6.2** 托管 TLS（TLS1.2，ECDHE_RSA_AES256_GCM_SHA384），
  不落系统密钥库；诊断里的 TLS 自连也用 BC 客户端校验有效期/链/SAN。已验证并发 8 连接、同连接 keep-alive
  5 连发、5MB 入站与 2KB 出站；**TLS1.3 未启用**（BC DefaultTlsServer 组合会 internal_error），手机 WebView 兼容。
- 契约：新增 `network` 场景（14 请求）：地址表 → 体检 → `tls` 初始 → 缺 CA 404 → 开启 HTTPS → 证书下载 →
  地址表/体检切 https → 关闭 → ping `pin`/`scheme` 对比；动态端口、fingerprint/pin、二维码、证书字节、
  网卡顺序与探测错误文案统一归一化。全量二十六场景回归 MATCH。
- 已知差距：`/api/hotspot`、`/api/firewall_allow` 依赖真实系统工具（netsh/PowerShell），不进契约；
  `POST /api/settings` 的 TLS 副作用已接管；隧道设置的运行期拉起由 S8c 的 `/api/tunnel` 与启动自启负责；
  TLS1.3 未支持。

### S8b 实现注记（2026-11-29）

- 路由（2 条）：`/api/sshd` 的 GET/POST，均仅本机回环。GET 返回
  `enabled/running/port/user/password/target_port/error/available`，**即使 sshd 关闭也会生成并回写密码**；
  POST 按 `enabled/port/user/reset_password` 启停、改端口/用户、重置密码；端口越界 400
  `端口需在 1~65535 之间`，启动失败 500，非整数端口文本落 500 兜底（对齐 Python `int()` 抛错）。
- 配对：`POST /api/mobile/pair/start` 在内建 sshd 运行中时追加 `ssh=user@host:port` 与 `ssh_password`，
  二维码带 `&ssh=`/`&sshp=`；未运行时沿用系统 sshd（不传密码）。
- 代码：`Ssh/SshdService.cs`（FxSsh 1.4.0）——主机密钥落 `<数据目录>/sshd/host_rsa`（RSA2048，非 Windows 设 0600）、
  只开密码认证、只放行 direct-tcpip 且目标限 `127.0.0.1/localhost/::1`、实际一律转发到本程序主端口；
  密码 14 位（字母表与 Python 一致）存 settings `sshd_password`。`BackendPaths` 增加 SshdDir/SshdHostKeyPath，
  `BackendRuntime` 启动时 `ApplySshdRuntime()`、释放时停服务；`BackendRuntime.Apply` 在密码变化时重起监听，
  使 `reset_password` 立即生效。
- 与 Python 的已知差异（安全结果等价）：FxSsh 先确认 direct-tcpip 通道再回调，非回环目标只能「确认后立即关闭」，
  Python 在 open 阶段直接拒绝；FxSsh 会接受 session 通道，但未订阅 exec/shell，命令一律失败（Python 直接拒绝 session）。
  Python `sshd.stop()` 只清状态、不断监听 socket，C# 会真正关闭；契约因此不比对停用后的连接行为。
- 契约：新增 `sshd` 场景 17 请求（GET 初始 → 端口 400/500 校验 → 启用 → 配对 SSH 字段 →
  paramiko 错密码/错用户/正确登录 → direct-tcpip 到 `127.0.0.1:1` 仍拿到 `/api/ping` 200 →
  非回环阻断 → shell 阻断 → 重置密码 → 停用）；动态端口/密码/配对码归一化，密码额外校验 14 位与字母表。
  全量二十七场景回归 MATCH。
- 已知差距：内建 sshd 不提供 shell/sftp（与 Python 一致）；真实手机 SSH 隧道仍需真机回归。

### S8c 实现注记（2026-11-29）

- 路由（3 条）：`/api/tunnel` GET（状态/日志/配置）、POST（`start|start_auto|stop`）、`/api/tunnel_presets`
  GET（仅本机，403 `仅限电脑本机`，返回厂商 `providers` + 扫描到的 `clients`）。
- 代码：`Network/TunnelManager.cs`（对齐 `novel/tunnel.py`）——拉起第三方客户端（无窗口、stdin DEVNULL、
  stdout/stderr 合并进 300 行环形日志、状态返回末 120 行）、默认 URL 正则/厂商域名排除/`forwarding|traffic`
  覆盖、`_wanted + 世代` 防旧读线程误杀新进程、退出后 3 秒退避重启并清空地址、`shlex.split(posix=False)`
  等价拆参、ssh 预设绝对路径解析、`detect_clients` 六目录一层扫描。
- 接线：`BackendRuntime.Tunnel` + `StartTunnelAutostart()`（启动时按 `tunnel_autostart && tunnel_cmd` 拉起，
  对应 Python `start_remote_services`）；`ApiServer` 在 sshd 之后调用，释放时停止；`MobileCandidates`
  把运行中隧道 URL **置顶**（配对二维码的候选顺序 base → 公网 → 局域网）。`POST /api/settings` 对 `tunnel_*`
  仅持久化，行为与 Python 一致。
- 契约：新增 `tunnel` 场景（18 请求）：GET 初始/预设 → 坏 JSON/空体/未知 action → 缺路径/找不到客户端 →
  假客户端（本解释器 + 脚本）启动抓地址 → 日志顺序/厂商横幅过滤/斜杠剥离 → 已运行再启动 → 配对候选置顶 →
  停止 → 用已保存配置回退启动 → 非法正则回退默认 → 停止；pid/uptime/端口/路径归一化。全量二十八场景回归 MATCH。
- 已知差距：`start_auto` 会真的连公网 ssh 服务（pinggy/serveo/localhost.run），外部依赖不稳定不进契约；
  `detect_clients` 结果取决于本机安装情况（契约同机排序后比对）；真实 natapp/cpolar/frp 客户端的输出差异
  与断线重启仍需真机回归。

### S8d 实现注记（2026-11-29）

- 路由（5 条）：`/api/webrtc/offer` GET、`/api/webrtc/status` GET、`/api/webrtc/answer` POST、
  `/api/webrtc/stop` POST、`/api/webrtc/cam` POST；均在本机回环或 Bearer 鉴权后可用。
- 代码：`Network/WrtcManager.cs`（SIPSorcery 10.0.17）对齐 `novel/webrtc.py`——STUN 三地址 + settings
  `webrtc_turn_*`、offer 无 trickle（ICE gathering 轮询 100×100ms）、连接码 `novelist-wrtc://v1/` +
  zlib/urlsafe-base64、`#` 段 ICE hints（compact JSON→base64）、DataChannel `novelist` ordered、
  每会话独立连接、HTTP 桥接线程池（下载/pack/img 120s，其余 30s）、绕过系统代理并透传 Bearer、
  JSON 与二进制回包、未连接 180s/已连接 120s 清理、200 条事件环形返回末 60。
- `Network/SignalBus.cs`：MQTT over WebSocket（ClientWebSocket + `mqtt` 子协议），三个公共 broker，
  主题 `novelist-wrtc/v1/` + sha256(offer_b64)[:24]，QoS0 订阅/发布、30s PINGREQ、1→30s 退避重连、
  同一应答码 30s 去重；`Network/CamScanner.cs`（OpenCvSharp4 4.13）DSHOW 回退默认设备、QRCodeDetector、
  识别 `novelist-wrtc://` 后回调一次并自动停止、6–8fps 降频，错误文案与 Python 一致。
- 依赖：新增 SIPSorcery 10.0.17（BouncyCastle 随之升到 2.7.0，避免 NU1605）、OpenCvSharp4 +
  runtime.win；`BackendRuntime` 增加 Wrtc/Signal/Cam 实例，`ApiServer` 启动时 `Wrtc.SetPort`，
  释放顺序 Signal → Cam → Wrtc。
- 契约：新增 `webrtc` 场景（20 请求）：初始状态 → cam 参数错误（无会话 start/未知 action/坏 JSON）→
  首个 offer（前缀/SDP 可解/hints 精确含 TURN/topic 由 offer 派生/QR 非空/事件）→ answer 参数错误
  （空体/坏 JSON/缺字段/未知会话/坏 base64）→ 第二个 offer（清理未连接会话事件）→ stop 单会话 →
  status → stop 全部/缺会话 → cam 停；session/时间戳/age/activity/frames/broker online/QR 与 topic
  归一化。全量二十九场景回归 MATCH。
- 已知差距：SDP/ICE/DTLS 字节、公共 broker 在线状态、真实 MQTT 往返与摄像头帧率依赖外部环境，
  不进契约；SIPSorcery 与 aiortc 的 ICE 行为差异、真实手机扫码/自动回传需真机回归。

### S9 发布链路切换（2026-11-29）

- Host 改为 `<ProjectReference>` 引用 `NovelCrawler.Backend`，启动时在进程内用同一 Kestrel 托管 API 与静态站点；删除 `BackendProcess.cs` / `StaticServer.cs` 与 `--backend` / `--python` / `--no-backend` 参数。静态路由由 `Backend/ApiRouter.Web.cs` 实现：`/`→`/app/`、`/app`（注入 shim）、`/m`（index 回退）、`/static`、`/icon`、`/downloads`（PDF Range 206/416、附件文件名 RFC5987）、`/direct?dl=1`、`/offline-mobile` 410。
- `BackendInfo` 增加 `WebRoot` / `IconRoot` / `HostShim` / `TransformAppHtml`，由 Host 注入版本与打包态；`HostPaths` 安装态识别 `web/app/index.html`，`pack.ps1` 复制整个 `static` 到 `payload/web` 并复制 `icon`。
- 安装器保持旧 GUID/目录/文件名；`smoke.ps1` 新增「未安装 Python 后端目录」断言，四阶段（覆盖旧 Electron/过期记录//D=/仓库目录安全阀）全部通过。
- 发布：`release.yml` 改为 `setup-node` + `setup-dotnet 10.0.x` + `pack.ps1`，`scripts/make-update-info.mjs` 用 `app-builder-lib` 的 `buildBlockMap` 生成 `.exe.blockmap` 与 `latest.yml`（sha512/size/releaseDate），`gh release` 上传三件套；`android` job 不动。`csharp-host.yml` 保留为 artifact 试运行并同步去掉 Python 步骤。
- 本地验证：安装态启动窗口正常；`/api/ping`、`/`、`/app/`、`/m/`、`/icon` 通过；PDF Range 206/416 正确；`latest.yml` sha512 与 openssl 一致，blockmap 为 gzip v2。CI 未实际运行（分支未推送）。

### 已知取舍

- `_api_shelf_list` 的 `local_chapters` 依赖下载目录扫描；S1 先把空目录语义做对，S4 接管 `/api/files` 时复用同一套扫描器。
- 内置书源与默认 settings 由 `m2/gen_defaults.py` 从 Python 导出为 JSON 资源，避免手抄 20+ 个书源；Python 侧改动后重新生成并跑契约对比。
- 迁移期 C# 与 Python 可能同时写同一 JSON 文件。S1 只用于开发/对比（隔离数据目录）；正式切换前必须完成全部写入路由迁移，禁止长期双写。

## 5. 验证与交付

```powershell
# 1) 生成路由清单与默认资源
python spike/csharp-webview2/m2/gen_route_inventory.py
python spike/csharp-webview2/m2/gen_defaults.py

# 2) Python 契约基线（隔离数据目录）
python spike/csharp-webview2/m2/contract_probe.py --target python --out m2/out/python.json

# 3) C# API 对比（probe 自行拉起 ApiDev，每个场景独立 fixture）
#    本机 .NET 10 在 %USERPROFILE%\.dotnet 时必须先设 DOTNET_ROOT，否则 apphost 找不到运行时
DOTNET_ROOT="$USERPROFILE/.dotnet" python spike/csharp-webview2/m2/contract_probe.py --target csharp \
  --csharp-exe spike/csharp-webview2/NovelCrawler.ApiDev/bin/Debug/net10.0/NovelCrawler.ApiDev.exe \
  --out spike/csharp-webview2/m2/out/csharp.json

# 4) diff（脚本归一化路径/时间）
python spike/csharp-webview2/m2/compare_contracts.py \
  --python spike/csharp-webview2/m2/out/python.json \
  --csharp spike/csharp-webview2/m2/out/csharp.json
```

发布走 `.github/workflows/release.yml`（tag 触发，.NET 10 + NSIS）；`.github/workflows/csharp-host.yml` 只构建 artifact，不建 release。契约对比脚本仍保留作回归基线，尚未加入 CI。

## 6. 风险

| 风险 | 处理 |
| --- | --- |
| 双进程写同一数据文件丢更新 | 迁移期只用隔离目录；切换前完成写路由迁移，禁止双写上线 |
| 编码/反爬差异（GBK、meta charset、JS 页面） | S2 用本地夹具覆盖：GBK、章节页、乱序目录、超时、重定向 |
| 搜索并发/任务状态语义 | 按 Python 的任务表结构录制契约，逐字段对齐 |
| PDF/Playwright 依赖 | S6/S7 已评估落地：PDF 用纯托管解析（经典 xref + 明文对象），Playwright 用 .NET 包 + 随包驱动；均未阻塞 S1–S5 |
| TLS/SSH/WebRTC 兼容性 | 最后迁移，必须真机回归；证书固定与配对鉴权不得降级 |
| 版本/文档漂移 | `routes.json`、`defaults.json` 由脚本生成；每次 Python 路由变更后重跑并提交 |