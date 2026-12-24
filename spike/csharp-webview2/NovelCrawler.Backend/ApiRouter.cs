using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Comic;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Mobile;
using NovelCrawler.Backend.Network;
using NovelCrawler.Backend.Opds;
using NovelCrawler.Backend.Reading;
using NovelCrawler.Backend.Recommend;
using NovelCrawler.Backend.Runtime;
using NovelCrawler.Backend.Search;
using NovelCrawler.Backend.Sources;
using NovelCrawler.Backend.Ssh;
using NovelCrawler.Backend.Verify;
using QRCoder;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string CoverProxyUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36";

    private static readonly HttpClient CoverClient = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
                                 DecompressionMethods.Brotli,
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private const double TocTtlSeconds = 600;

    private static readonly Regex MobileBuildRe =
        new(@"/assets/[A-Za-z0-9._-]+-([A-Za-z0-9_-]{6,})\.js", RegexOptions.Compiled);

    private static readonly string[] Capabilities =
        { "library", "novel", "comic", "downloads", "offline", "progress" };

    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;
    private readonly ShelfStore _shelf;
    private readonly ReadingProgressStore _progress;
    private readonly NotesStore _notes;
    private readonly RecommendService _recommend;
    private readonly SearchService _search;
    private readonly SearchTasks _searchTasks;
    private readonly BookFiles _files;
    private readonly CoverStore _covers;
    private readonly BookDetailService _bookDetail;
    private readonly Downloader _downloader;
    private readonly DownloadTasks _downloadTasks;
    private readonly Converter _converter;
    private readonly TaskLogStore _taskLog;
    private readonly BackendInfo _info;
    private readonly MobileAuth _auth;
    private readonly MobileProgressStore _mobileProgress;
    private readonly MobileSync _mobileSync;
    private readonly MobileBundle _mobileBundle;
    private readonly ComicSources _comicSources;
    private readonly ComicSubs _comicSubs;
    private readonly ComicShelf _comicShelf;
    private readonly ComicService _comic;
    private readonly ComicTasks _comicTasks;
    private readonly ComicSearchTasks _comicSearchTasks;
    private readonly VerifyStore _verify;
    private readonly OpdsSourcesStore _opdsSources;
    private readonly PlaywrightDriver _playwrightDriver;
    private readonly BrowserService _browser;
    private readonly OpdsTasks _opdsTasks;
    private readonly SourceHealth _health;
    private readonly SourceRegistry _registry;
    private readonly BackendRuntime _runtime;
    private readonly SyncSessions _syncSessions = new();
    private readonly Dictionary<string, (double Time, JsonObject Info)> _tocCache = new(StringComparer.Ordinal);
    private readonly object _tocGate = new();
    private readonly bool _loopbackOnly;

    public ApiRouter(BackendPaths paths, BackendRuntime runtime, bool loopbackOnly = true,
        BackendInfo? info = null)
    {
        _paths = paths;
        _runtime = runtime;
        _loopbackOnly = loopbackOnly;
        _info = info ?? new BackendInfo();
        _config = new ConfigStore(paths);
        _verify = new VerifyStore(paths.VerifyPath, paths.VerifyPendingPath);
        _shelf = new ShelfStore(paths);
        _progress = new ReadingProgressStore(paths);
        _notes = new NotesStore(paths);
        _recommend = new RecommendService(_config, paths);
        var fetcher = new HttpFetcher { Verify = _verify };
        _search = new SearchService(_config, fetcher);
        _searchTasks = new SearchTasks(_search);
        _files = new BookFiles(paths, _config);
        _covers = new CoverStore(paths, _files, _verify);
        _bookDetail = new BookDetailService(_config, fetcher);
        _downloader = new Downloader(_config, _files, _covers, fetcher);
        _taskLog = new TaskLogStore(paths);
        var dlStateStore = new DownloadStateStore(paths);
        _downloadTasks = new DownloadTasks(_downloader, _shelf, _taskLog, dlStateStore);
        _converter = new Converter(_files, _covers);
        _auth = new MobileAuth(paths);
        _mobileProgress = new MobileProgressStore(paths);
        _mobileSync = new MobileSync(paths, _files);
        _mobileBundle = new MobileBundle(_covers);
        _comicSources = new ComicSources(paths, _config);
        _comicSubs = new ComicSubs(paths, _comicSources);
        _comicShelf = new ComicShelf(paths);
        _comic = new ComicService(paths, _config, _comicSources, _verify);
        _comicTasks = new ComicTasks(_downloadTasks, _comicSubs, _comic, _comicShelf,
            paths, _config, _taskLog, dlStateStore);
        // 恢复上次退出遗留的下载任务为「已暂停」，可在任务面板/书架点继续按断点接着下
        _downloadTasks.RestorePersisted();
        _comicTasks.RestorePersisted();
        _comicSearchTasks = new ComicSearchTasks(_comic);
        _opdsSources = new OpdsSourcesStore(paths);
        OpdsClient.Sources = _opdsSources;
        OpdsClient.Verify = _verify;
        _playwrightDriver = new PlaywrightDriver(paths, _info.AppVersion);
        _browser = new BrowserService(paths, _playwrightDriver);
        _opdsTasks = new OpdsTasks(_downloadTasks, _shelf, _covers, _taskLog, paths, _verify);
        _health = new SourceHealth(_config);
        _registry = new SourceRegistry(paths, _config);
    }

    public async Task<bool> HandleAsync(HttpContext context)
    {
        if (_loopbackOnly && !IsLoopback(context.Connection.RemoteIpAddress))
        {
            return false;
        }

        if (TryHttpsRedirect(context)) return true;

        if (!await GuardAsync(context)) return true;

        var method = context.Request.Method.ToUpperInvariant();
        var path = context.Request.Path.Value ?? "";
        try
        {
            var handled = path switch
            {
                "/api/ping" when method == "GET" => await Ping(context),
                "/api/settings" when method == "GET" => await Settings(context),
                "/api/settings" when method == "POST" => await SaveSettingsAsync(context),
                "/api/sources" when method == "GET" => await Sources(context),
                "/api/sources" when method == "POST" => await AddSourceAsync(context),
                "/api/sources" when method == "PUT" => await UpdateSourceAsync(context),
                "/api/sources" when method == "DELETE" => await DeleteSource(context),
                "/api/source_toggle" when method == "POST" => await ToggleSourceAsync(context),
                "/api/source_rule" when method == "GET" => await SourceRule(context),
                "/api/source_import" when method == "POST" => await SourceImportAsync(context),
                "/api/test_source" when method == "GET" => await TestSourceAsync(context),
                "/api/source_candidates" when method == "GET" => await SourceCandidatesAsync(context),
                "/api/source_candidates_import" when method == "POST" => await SourceCandidatesImportAsync(context),
                "/api/source_cleanup" when method == "POST" => await SourceCleanupAsync(context),
                "/api/source_sync" when method == "POST" => await SourceSyncAsync(context),
                "/api/source_fix_search" when method == "POST" => await SourceFixSearchAsync(context),
                "/api/subscriptions" when method == "GET" => await SubscriptionsListAsync(context),
                "/api/subscriptions" when method == "POST" => await SubscriptionsAddAsync(context),
                "/api/subscriptions" when method == "DELETE" => await SubscriptionsDeleteAsync(context),
                "/api/subscriptions/refresh" when method == "POST" => await SubscriptionsRefreshAsync(context),
                "/api/search" when method == "GET" => await SearchAsync(context),
                "/api/search_async" when method == "GET" => await SearchStartAsync(context),
                "/api/search_progress" when method == "GET" => await SearchProgressAsync(context),
                "/api/search_pause" when method == "GET" => await SearchPauseAsync(context),
                "/api/search_result" when method == "GET" => await SearchResultAsync(context),
                "/api/shelf" when method == "GET" => await ShelfList(context),
                "/api/shelf" when method == "POST" => await AddShelfAsync(context),
                "/api/shelf" when method == "DELETE" => await DeleteShelf(context),
                "/api/shelf/update" when method == "POST" => await UpdateShelfAsync(context),
                "/api/shelf/refresh" when method == "POST" => await ShelfRefreshAsync(context),
                "/api/shelf_import" when method == "POST" => await ImportShelfAsync(context),
                "/api/shelf_backup" when method == "GET" => await ShelfBackup(context),
                "/api/reading_progress" when method == "GET" => await GetProgress(context),
                "/api/reading_progress" when method == "POST" => await SaveProgressAsync(context),
                "/api/notes" when method == "GET" => await GetNotes(context),
                "/api/notes" when method == "POST" => await PostNotesAsync(context),
                "/api/bookmarks_all" when method == "GET" => await BookmarksAllAsync(context),
                "/api/discover" when method == "GET" => await DiscoverAsync(context),
                "/api/recommend_web" when method == "GET" => await RecommendWebAsync(context),
                "/api/recommend_light" when method == "GET" => await RecommendLightAsync(context),
                "/api/book" when method == "GET" => await BookAsync(context),
                "/api/online_read" when method == "GET" => await OnlineReadAsync(context),
                "/api/download" when method == "POST" => await DownloadAsync(context),
                "/api/status" when method == "GET" => await StatusAsync(context),
                "/api/tasks_active" when method == "GET" => await TasksActiveAsync(context),
                "/api/tasks_all" when method == "GET" => await TasksAllAsync(context),
                "/api/task_control" when method == "POST" => await TaskControlAsync(context),
                "/api/task_history" when method == "GET" => await TaskHistoryAsync(context),
                "/api/task_history" when method == "DELETE" => await TaskHistoryClearAsync(context),
                "/api/convert" when method == "POST" => await ConvertAsync(context),
                "/api/files" when method == "GET" => await FilesAsync(context),
                "/api/file" when method == "DELETE" => await FileDeleteAsync(context),
                "/api/upload" when method == "POST" => await UploadAsync(context),
                "/api/read_meta" when method == "GET" => await ReadMetaAsync(context),
                "/api/read" when method == "GET" => await ReadTxtAsync(context),
                "/api/epub_meta" when method == "GET" => await EpubMetaAsync(context),
                "/api/epub_read" when method == "GET" => await EpubReadAsync(context),
                "/api/epub_asset" when method == "GET" => await EpubAssetAsync(context),
                "/api/epub_online" when method == "GET" => await EpubOnlineAsync(context),
                "/api/epub_online_read" when method == "GET" => await EpubOnlineReadAsync(context),
                "/api/epub_online_asset" when method == "GET" => await EpubOnlineAssetAsync(context),
                "/api/snapshot_start" when method == "POST" => await SnapshotStartAsync(context),
                "/api/snapshot_status" when method == "GET" => await SnapshotStatusAsync(context),
                "/api/snapshot_download" when method == "GET" => await SnapshotDownloadAsync(context),
                "/api/cover" when method == "GET" => await CoverAsync(context),
                "/api/book_cover" when method == "GET" => await BookCoverAsync(context),
                "/api/mobile/ping" when method == "GET" => await MobilePingAsync(context),
                "/api/mobile/catalog" when method == "GET" => await MobileCatalogAsync(context),
                "/api/mobile/bundle" when method == "GET" => await MobileBundleAsync(context),
                "/api/mobile/progress" when method == "GET" => await MobileProgressGetAsync(context),
                "/api/mobile/progress" when method == "POST" => await MobileProgressSaveAsync(context),
                "/api/mobile/sync/pending" when method == "GET" => await MobileSyncPendingAsync(context),
                "/api/mobile/sync/local" when method == "GET" => await MobileSyncLocalAsync(context),
                "/api/mobile/sync/upload" when method == "POST" => await MobileSyncUploadAsync(context),
                "/api/sync_status" when method == "GET" => await SyncStatusAsync(context),
                "/api/mobile/pair/start" when method == "POST" => await MobilePairStartAsync(context),
                "/api/mobile/pair/confirm" when method == "POST" => await MobilePairConfirmAsync(context),
                "/api/mobile/devices" when method == "GET" => await MobileDevicesAsync(context),
                "/api/mobile/devices/revoke" when method == "POST" => await MobileRevokeAsync(context),
                "/api/mobile/sync/request" when method == "POST" => await MobileSyncRequestAsync(context),
                "/api/mobile/sync/ack" when method == "POST" => await MobileSyncAckAsync(context),
                "/api/mobile/sync/import" when method == "POST" => await MobileSyncImportAsync(context),
                "/api/mobile/sync/discard" when method == "POST" => await MobileSyncDiscardAsync(context),
                "/api/comic_sources" when method == "GET" => await ComicSourcesAsync(context),
                "/api/comic_source_toggle" when method == "POST" => await ComicToggleAsync(context),
                "/api/comic_source_import" when method == "POST" => await ComicImportAsync(context),
                "/api/comic_subscriptions" when method == "GET" => await ComicSubsListAsync(context),
                "/api/comic_subscriptions" when method == "POST" => await ComicSubsAddAsync(context),
                "/api/comic_subscriptions/pending" when method == "GET" => await ComicSubsPendingAsync(context),
                "/api/comic_subscriptions/pending" when method == "POST" => await ComicSubsPendingAsync(context),
                "/api/comic_base_apply" when method == "POST" => await ComicBaseApplyAsync(context),
                "/api/comic_shelf" when method == "GET" => await ComicShelfGetAsync(context),
                "/api/comic_shelf" when method == "POST" => await ComicShelfAddAsync(context),
                "/api/comic_shelf/del" when method == "POST" => await ComicShelfDelAsync(context),
                "/api/comic_shelf_import" when method == "POST" => await ComicShelfImportAsync(context),
                "/api/comic_shelf_backup" when method == "GET" => await ComicShelfBackupAsync(context),
                "/api/comic_files" when method == "GET" => await ComicFilesAsync(context),
                "/api/comic_pdf_meta" when method == "GET" => await ComicPdfMetaAsync(context),
                "/api/comic_page_meta" when method == "GET" => await ComicPageMetaAsync(context),
                "/api/comic_page_image" when method == "GET" => await ComicPageImageAsync(context),
                "/api/comic_cover" when method == "GET" => await ComicCoverAsync(context),
                "/api/comic_pack" when method == "GET" => await ComicPackAsync(context),
                "/api/comic_download" when method == "POST" => await ComicDownloadAsync(context),
                "/api/comic_resume" when method == "POST" => await ComicResumeAsync(context),
                "/api/comic_clear_cooldown" when method == "POST" => await ComicClearCooldownAsync(context),
                "/api/comic_compress" when method == "POST" => await ComicCompressAsync(context),
                "/api/comic_split" when method == "POST" => await ComicSplitAsync(context),
                "/api/comic_search" when method == "GET" => await ComicSearchAsync(context),
                "/api/comic_search_async" when method == "GET" => await ComicSearchStartAsync(context),
                "/api/comic_search_progress" when method == "GET" => await ComicSearchProgressAsync(context),
                "/api/comic_search_result" when method == "GET" => await ComicSearchResultAsync(context),
                "/api/comic_toc" when method == "GET" => await ComicTocAsync(context),
                "/api/comic_pages" when method == "GET" => await ComicPagesAsync(context),
                "/api/comic_img" when method == "GET" => await ComicImgAsync(context),
                "/api/comic_source_test" when method == "POST" => await ComicSourceTestAsync(context),
                "/api/comic_subscriptions/refresh" when method == "POST" => await ComicSubsRefreshAsync(context),
                "/api/comic_shelf/refresh" when method == "POST" => await ComicShelfRefreshAsync(context),
                "/api/comic_subscriptions" when method == "DELETE" => await ComicSubsDeleteAsync(context),
                "/api/comic_source" when method == "DELETE" => await ComicSourceDeleteAsync(context),
                "/api/opds" when method == "GET" => await OpdsAsync(context),
                "/api/opds_cover" when method == "GET" => await OpdsCoverAsync(context),
                "/api/opds_sources" when method == "GET" => await OpdsSourcesAsync(context),
                "/api/opds_sources" when method == "POST" => await OpdsSourcesSaveAsync(context),
                "/api/opds_sources_test" when method == "POST" => await OpdsSourcesTestAsync(context),
                "/api/opds_download" when method == "POST" => await OpdsDownloadAsync(context),
                "/api/opds_challenge" when method == "POST" => await OpdsChallengeAsync(context),
                "/api/verify_status" when method == "GET" => await VerifyStatusAsync(context),
                "/api/verify_check" when method == "POST" => await VerifyCheckAsync(context),
                "/api/verify_check" when method == "GET" => await VerifyCheckAsync(context),
                "/api/verify_pending" when method == "GET" => await VerifyPendingAsync(context),
                "/api/verify_pending" when method == "DELETE" => await VerifyPendingDeleteAsync(context),
                "/api/verify_capability" when method == "GET" => await VerifyCapabilityAsync(context),
                "/api/verify_driver" when method == "GET" => await VerifyDriverAsync(context),
                "/api/verify_driver" when method == "POST" => await VerifyDriverInstallAsync(context),
                "/api/verify" when method == "POST" => await VerifyAsync(context),
                "/api/verify" when method == "DELETE" => await VerifyDeleteAsync(context),
                "/api/verify_open" when method == "POST" => await VerifyOpenAsync(context),
                "/api/verify_cookie" when method == "POST" => await VerifyCookieAsync(context),
                "/api/source_health" when method == "POST" => await SourceHealthStartAsync(context),
                "/api/source_health" when method == "GET" => await SourceHealthStartAsync(context),
                "/api/source_health_status" when method == "GET" => await SourceHealthStatusAsync(context),
                "/api/network" when method == "GET" => await NetworkAsync(context),
                "/api/doctor" when method == "GET" => await DoctorAsync(context),
                "/api/net_probe" when method == "GET" => await NetProbeAsync(context),
                "/api/tls" when method == "GET" => await TlsInfoAsync(context),
                "/api/tls" when method == "POST" => await TlsToggleAsync(context),
                "/api/sshd" when method == "GET" => await SshdInfoAsync(context),
                "/api/sshd" when method == "POST" => await SshdToggleAsync(context),
                "/tls/ca.crt" when method == "GET" => await TlsCaAsync(context),
                "/api/hotspot" when method == "GET" => await HotspotAsync(context),
                "/api/hotspot/open" when method == "POST" => await HotspotOpenAsync(context),
                "/api/tunnel" when method == "GET" => await TunnelInfoAsync(context),
                "/api/tunnel" when method == "POST" => await TunnelControlAsync(context),
                "/api/tunnel_presets" when method == "GET" => await TunnelPresetsAsync(context),
                "/api/webrtc/offer" when method == "GET" => await WebRtcOfferAsync(context),
                "/api/webrtc/status" when method == "GET" => await WebRtcStatusAsync(context),
                "/api/webrtc/answer" when method == "POST" => await WebRtcAnswerAsync(context),
                "/api/webrtc/stop" when method == "POST" => await WebRtcStopAsync(context),
                "/api/webrtc/cam" when method == "POST" => await WebRtcCamAsync(context),
                "/api/qr" when method == "GET" => await QrAsync(context),
                "/api/firewall_allow" when method == "POST" => await FirewallAllowAsync(context),
                "/api/open_dir" when method == "POST" => await OpenDirAsync(context),
                _ => await HandleWebAsync(context),
            };
            return handled;
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"api error: {ex}");
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "服务端处理请求时出错,详情见电脑端日志",
                ["code"] = "internal_error",
            });
            return true;
        }
    }

    private async Task<bool> Ping(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = 1,
            ["t"] = JsonUtil.NowSeconds(),
        });
        return true;
    }

    private async Task<bool> Settings(HttpContext context)
    {
        var sources = _config.AllSources();
        foreach (var node in sources)
        {
            if (node is not JsonObject source) continue;
            if (!source.ContainsKey("custom")) source["custom"] = false;
            source["search_ok"] = ConfigStore.IsSearchable(source);
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["sources"] = sources,
            ["settings"] = _config.LoadSettings(),
            ["data_dir"] = _paths.DataDir,
            ["default_out"] = _paths.DefaultOut,
        });
        return true;
    }

    private async Task<bool> SaveSettingsAsync(HttpContext context)
    {
        var data = await ReadBodyAsync(context);
        var current = _config.LoadSettings();

        JsonNode delay;
        var rawDelay = data.ContainsKey("delay") ? data["delay"] : current["delay"];
        if (rawDelay is JsonValue delayValue && delayValue.TryGetValue<string>(out var delayText) &&
            delayText == "auto")
        {
            delay = "auto";
        }
        else
        {
            var parsed = ToDouble(rawDelay);
            delay = parsed is { } value && double.IsFinite(value) && value >= 0 ? value : "auto";
        }

        int searchTimeout;
        var rawTimeout = data.ContainsKey("search_timeout") ? data["search_timeout"] : current["search_timeout"];
        var timeoutValue = ToDouble(rawTimeout);
        if (timeoutValue is { } timeout && double.IsFinite(timeout) && timeout >= 0)
        {
            searchTimeout = (int)timeout;
        }
        else
        {
            searchTimeout = JsonUtil.Int(current["search_timeout"], 60);
        }

        var oldLan = JsonUtil.Truthy(current["lan_access"]);
        var newLan = data.ContainsKey("lan_access") ? JsonUtil.Truthy(data["lan_access"]) : oldLan;
        var oldHttps = JsonUtil.Truthy(current["https_enabled"]);
        var newHttps = data.ContainsKey("https_enabled") ? JsonUtil.Truthy(data["https_enabled"]) : oldHttps;
        var newOnly = data.ContainsKey("https_only") ? JsonUtil.Truthy(data["https_only"]) : JsonUtil.Truthy(current["https_only"]);
        if (!newHttps) newOnly = false;

        JsonNode cleanRules;
        if (!data.ContainsKey("clean_rules") || data["clean_rules"] is null)
        {
            cleanRules = current["clean_rules"]?.DeepClone() ?? new JsonArray();
        }
        else
        {
            cleanRules = data["clean_rules"]!.DeepClone();
        }

        JsonNode TaskNum(string key, int fallback, int low, int high)
        {
            if (!data.ContainsKey(key)) return current[key]?.DeepClone() ?? fallback;
            var value = ToDouble(data[key]);
            if (value is null || !double.IsFinite(value.Value)) return current[key]?.DeepClone() ?? fallback;
            return Math.Clamp((int)value.Value, low, high);
        }

        JsonNode TaskEnum(string key, string fallback, params string[] allowed)
        {
            var value = data.ContainsKey(key) ? JsonUtil.Str(data[key]) : JsonUtil.Str(current[key] ?? fallback);
            if (!allowed.Contains(value)) value = JsonUtil.Str(current[key] ?? fallback);
            return value;
        }

        JsonNode TaskBool(string key, bool fallback)
        {
            if (data.ContainsKey(key) && data[key] is JsonValue value && value.TryGetValue<bool>(out var parsed))
            {
                return parsed;
            }
            if (!data.ContainsKey(key) && current[key] is JsonValue cur && cur.TryGetValue<bool>(out var curBool))
            {
                return curBool;
            }
            return current[key] is JsonValue curValue && curValue.TryGetValue<bool>(out var curParsed)
                ? curParsed
                : fallback;
        }

        JsonArray NormalizeCdns(JsonNode? raw, JsonNode? currentValue)
        {
            if (raw is null)
            {
                return currentValue is JsonArray existing ? (JsonArray)existing.DeepClone() : new JsonArray();
            }
            var output = new JsonArray();
            if (raw is not JsonArray list) return output;
            foreach (var item in list)
            {
                var domain = NormalizeCdn(JsonUtil.Str(item));
                if (domain.Length == 0) continue;
                if (output.Any(node => JsonUtil.Str(node) == domain)) continue;
                if (output.Count >= 8) break;
                output.Add(domain);
            }
            return output;
        }

        var pdfQuality = data.ContainsKey("pdf_quality") ? JsonUtil.Str(data["pdf_quality"]) : JsonUtil.Str(current["pdf_quality"] ?? "hq");
        if (pdfQuality is not ("original" or "hq" or "eco"))
        {
            pdfQuality = JsonUtil.Str(current["pdf_quality"] ?? "hq");
        }

        var incoming = new JsonObject
        {
            ["proxy"] = (data.ContainsKey("proxy") ? data["proxy"] : current["proxy"] ?? "")?.DeepClone(),
            ["delay"] = delay,
            ["search_timeout"] = searchTimeout,
            ["out_dir"] = (data.ContainsKey("out_dir") ? data["out_dir"] : current["out_dir"] ?? "downloads")?.DeepClone(),
            ["verify_ssl"] = data.ContainsKey("verify_ssl") ? JsonUtil.Truthy(data["verify_ssl"]) : JsonUtil.Truthy(current["verify_ssl"]),
            ["lan_access"] = newLan,
            ["https_enabled"] = newHttps,
            ["https_only"] = newOnly,
            ["clean_rules"] = cleanRules,
            ["manga_cdn_custom"] = NormalizeCdns(
                data.ContainsKey("manga_cdn_custom") ? data["manga_cdn_custom"] : null,
                current["manga_cdn_custom"]),
            ["pdf_quality"] = pdfQuality,
            ["tunnel_cmd"] = (data.ContainsKey("tunnel_cmd") ? data["tunnel_cmd"] : current["tunnel_cmd"] ?? "")?.DeepClone(),
            ["tunnel_args"] = (data.ContainsKey("tunnel_args") ? data["tunnel_args"] : current["tunnel_args"] ?? "")?.DeepClone(),
            ["tunnel_url_regex"] = (data.ContainsKey("tunnel_url_regex") ? data["tunnel_url_regex"] : current["tunnel_url_regex"] ?? "")?.DeepClone(),
            ["tunnel_autostart"] = data.ContainsKey("tunnel_autostart") ? JsonUtil.Truthy(data["tunnel_autostart"]) : JsonUtil.Truthy(current["tunnel_autostart"]),
            ["webrtc_turn_url"] = (data.ContainsKey("webrtc_turn_url") ? data["webrtc_turn_url"] : current["webrtc_turn_url"] ?? "")?.DeepClone(),
            ["webrtc_turn_user"] = (data.ContainsKey("webrtc_turn_user") ? data["webrtc_turn_user"] : current["webrtc_turn_user"] ?? "")?.DeepClone(),
            ["webrtc_turn_pass"] = (data.ContainsKey("webrtc_turn_pass") ? data["webrtc_turn_pass"] : current["webrtc_turn_pass"] ?? "")?.DeepClone(),
            ["task_fab_pos"] = TaskEnum("task_fab_pos", "br", "br", "bl", "tr", "custom"),
            ["task_fab_mode"] = TaskEnum("task_fab_mode", "always", "always", "task", "never"),
            ["task_fab_pos_x"] = TaskNum("task_fab_pos_x", 6, 0, 100),
            ["task_fab_pos_y"] = TaskNum("task_fab_pos_y", 6, 0, 100),
            ["task_fab_auto_collapse"] = TaskBool("task_fab_auto_collapse", true),
            ["task_fab_finish_hold"] = TaskNum("task_fab_finish_hold", 0, 0, 60),
            ["task_notify_success"] = TaskBool("task_notify_success", true),
            ["task_notify_fail"] = TaskBool("task_notify_fail", true),
            ["task_panel_max"] = TaskNum("task_panel_max", 50, 10, 200),
            ["task_dl_concurrency"] = TaskNum("task_dl_concurrency", 3, 1, 8),
            ["task_fab_poll_ms"] = TaskNum("task_fab_poll_ms", 3000, 1000, 10000),
        };
        _config.SaveSettings(incoming);
        if (!string.Equals(JsonUtil.Str(current["proxy"]).Trim(),
                JsonUtil.Str(incoming["proxy"]).Trim(), StringComparison.Ordinal))
        {
            // 换代理即换出口 IP：解除拷贝漫画的 IP 封禁冷却
            _comic.ClearCopyCooldown();
        }
        if (newHttps)
        {
            try
            {
                _runtime.Tls.Ensure(NetInfo.LocalIps());
            }
            catch (Exception)
            {
                // 与 Python 一致：证书重签失败不阻断保存
            }
        }
        await _runtime.ApplyTlsRuntimeAsync();
        _runtime.InvalidateLanCache();
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["restart_required"] = oldLan != newLan,
            ["https_listening"] = _runtime.HttpsListening,
        });
        return true;
    }

    private async Task<bool> Sources(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject { ["sources"] = _config.AllSources() });
        return true;
    }

    private async Task<bool> AddSourceAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        try
        {
            var source = _config.AddCustomSource(data);
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["source"] = source });
            return true;
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
            return true;
        }
        catch (IOException ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"保存失败: {ex.Message}" });
            return true;
        }
    }

    private async Task<bool> UpdateSourceAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var name = JsonUtil.Trimmed(data["name"]);
        var fields = new JsonObject();
        foreach (var (key, value) in data)
        {
            if (key != "name") fields[key] = value?.DeepClone();
        }
        var updated = _config.UpdateCustomSource(name, fields);
        if (updated is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该书源" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["source"] = updated });
        return true;
    }

    private async Task<bool> DeleteSource(HttpContext context)
    {
        var name = context.Request.Query["name"].ToString().Trim();
        var ok = _config.DeleteCustomSource(name);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该书源",
        });
        return true;
    }

    private async Task<bool> ToggleSourceAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var name = JsonUtil.Trimmed(data["name"]);
        var enabled = JsonUtil.Truthy(data["enabled"]);
        var source = _config.AllSources()
            .OfType<JsonObject>()
            .FirstOrDefault(item => JsonUtil.Str(item["name"]) == name);
        if (source is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该书源" });
            return true;
        }
        if (JsonUtil.Truthy(source["custom"])) _config.UpdateCustomSource(name, new JsonObject { ["enabled"] = enabled });
        else _config.SetSourceState(name, enabled);
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true });
        return true;
    }

    private async Task<bool> SourceRule(HttpContext context)
    {
        var name = context.Request.Query["name"].ToString().Trim();
        var source = _config.AllSources()
            .OfType<JsonObject>()
            .FirstOrDefault(item => JsonUtil.Str(item["name"]) == name);
        if (source is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该书源" });
            return true;
        }
        var rule = ConfigStore.ExportSourceRule(source);
        var text = rule.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["name"] = name,
            ["text"] = text,
        });
        return true;
    }

    private async Task<bool> ShelfList(HttpContext context)
    {
        var shelf = _shelf.Load();
        var files = _shelf.LocalFiles();
        var running = _downloadTasks.RunningUrls();
        foreach (var node in shelf)
        {
            if (node is not JsonObject entry) continue;
            var (chapters, file, epub) = _shelf.LocalFile(entry, files);
            entry["local_chapters"] = chapters;
            entry["local_file"] = file;
            entry["local_epub"] = epub;
            // 断点/未完成下载信息：历史文件有缺章或任务中途被打断时，书架仍可发现并继续下载
            var dlState = JsonUtil.Str(entry["dl_state"]);
            var dlTotal = JsonUtil.Int(entry["dl_total"], 0);
            var checkedCh = JsonUtil.Int(entry["checked_chapters"], 0);
            var total = Math.Max(dlTotal, checkedCh);
            var active = running.Contains(JsonUtil.Str(entry["url"]));
            var local = dlState is "partial" or "paused" or "downloading"
                ? JsonUtil.Int(entry["dl_written"], chapters) : chapters;
            var incomplete = dlState is "partial" or "downloading" or "paused" or "cancelled" or "error" ||
                             (dlState != "done" && dlTotal > 0 && chapters > 0 && chapters < dlTotal) ||
                             (dlState.Length == 0 && checkedCh > 0 && chapters > 0 && chapters < checkedCh);
            if (dlState == "done" && dlTotal > 0 && chapters >= dlTotal) incomplete = false;
            entry["download_state"] = dlState;
            entry["download_active"] = active;
            entry["download_total"] = total;
            entry["download_local"] = local;
            entry["download_missing"] = incomplete ? Math.Max(0, total - local) : 0;
            entry["download_incomplete"] = incomplete;
            entry["download_failed_count"] = JsonUtil.Int(entry["dl_failed_count"], 0);
            entry["download_error"] = JsonUtil.Str(entry["dl_error"]);
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["shelf"] = shelf,
            ["out_dir"] = _shelf.ResolveOutDir(),
        });
        return true;
    }

    private async Task<bool> DeleteShelf(HttpContext context)
    {
        var url = context.Request.Query["url"].ToString().Trim();
        var ok = _shelf.Remove(url);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该收藏",
        });
        return true;
    }

    private async Task<bool> AddShelfAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var title = JsonUtil.Trimmed(data["title"]);
        var url = JsonUtil.Trimmed(data["url"]);
        if (title.Length == 0 || url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书名或链接" });
            return true;
        }
        var entry = _shelf.Add(title, url, JsonUtil.Str(data["source"]), JsonUtil.Str(data["cover"]));
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["entry"] = entry });
        return true;
    }

    private async Task<bool> UpdateShelfAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var url = JsonUtil.Trimmed(data["url"]);
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        var fields = new JsonObject();
        foreach (var key in new[] { "tags", "category", "rating" })
        {
            if (data.ContainsKey(key)) fields[key] = data[key]?.DeepClone();
        }
        var entry = _shelf.Update(url, fields);
        if (entry is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "书架中未找到该书" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["entry"] = entry });
        return true;
    }

    private async Task<bool> ImportShelfAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var raw = data["shelf"];
        if (raw is not null && !JsonUtil.Truthy(raw) && raw is not JsonArray)
        {
            raw = null;
        }
        if (raw is not null && raw is not JsonArray)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "数据格式错误" });
            return true;
        }
        try
        {
            var (added, total) = _shelf.Merge(raw as JsonArray ?? new JsonArray());
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["added"] = added, ["total"] = total });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"导入失败: {ex.Message}" });
            return true;
        }
    }

    private async Task<bool> ShelfBackup(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["shelf"] = _shelf.Backup(),
            ["exported"] = true,
        });
        return true;
    }

    private async Task<bool> GetProgress(HttpContext context)
    {
        if (MobileDeviceId(context).Length == 0)
        {
            await WriteJsonAsync(context, 401, Unauthorized());
            return true;
        }
        var books = context.Request.Query["book"]
            .Where(book => !string.IsNullOrEmpty(book))
            .Select(book => book!)
            .ToList();
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["records"] = _progress.GetMany(books.Count > 0 ? books : null),
        });
        return true;
    }

    private async Task<bool> SaveProgressAsync(HttpContext context)
    {
        if (MobileDeviceId(context).Length == 0)
        {
            await WriteJsonAsync(context, 401, Unauthorized());
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var book = JsonUtil.Trimmed(body["book"]);
        if (book.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 book" });
            return true;
        }
        var record = _progress.Save(book, body, JsonUtil.Truthy(body["legacy"]));
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["record"] = record });
        return true;
    }

    private async Task<bool> GetNotes(HttpContext context)
    {
        var key = context.Request.Query["key"].ToString().Trim();
        if (key.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 key" });
            return true;
        }
        await WriteJsonAsync(context, 200, _notes.GetBook(key));
        return true;
    }

    private async Task<bool> PostNotesAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var key = JsonUtil.Trimmed(data["key"]);
        var action = JsonUtil.Str(data["action"]);
        if (key.Length == 0 || action.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 key/action" });
            return true;
        }
        try
        {
            switch (action)
            {
                case "bookmark_toggle":
                    await WriteJsonAsync(context, 200, _notes.ToggleBookmark(
                        key,
                        JsonUtil.Int(data["ch"]),
                        JsonUtil.Double(data["scroll"]),
                        JsonUtil.Str(data["name"]),
                        JsonUtil.Str(data["chapter"]),
                        JsonUtil.Str(data["book"]),
                        JsonUtil.Str(data["mode"])));
                    return true;
                case "bookmark_rename":
                    await WriteJsonAsync(context, 200, _notes.RenameBookmark(
                        key, JsonUtil.Int(data["ch"]), JsonUtil.Str(data["name"])));
                    return true;
                case "bookmark_del":
                    await WriteJsonAsync(context, 200, _notes.DeleteBookmark(key, JsonUtil.Int(data["ch"])));
                    return true;
                case "note_add":
                    await WriteJsonAsync(context, 200, new JsonObject
                    {
                        ["notes"] = _notes.AddNote(key, JsonUtil.Int(data["ch"]), JsonUtil.Str(data["text"]), JsonUtil.Str(data["quote"])),
                    });
                    return true;
                case "note_del":
                    await WriteJsonAsync(context, 200, new JsonObject
                    {
                        ["notes"] = _notes.DeleteNote(key, JsonUtil.Str(data["id"])),
                    });
                    return true;
                default:
                    await WriteJsonAsync(context, 400, new JsonObject { ["error"] = $"未知 action: {action}" });
                    return true;
            }
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
            return true;
        }
    }

    private async Task<bool> BookmarksAllAsync(HttpContext context)
    {
        var raw = context.Request.Query["limit"].ToString().Trim();
        var limit = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 60;
        await WriteJsonAsync(context, 200, new JsonObject { ["marks"] = _notes.AllBookmarks(limit) });
        return true;
    }

    private async Task<bool> DiscoverAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, _recommend.DiscoverSnapshot(QueryFlag(context, "refresh")));
        return true;
    }

    private async Task<bool> RecommendWebAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, _recommend.WebSnapshot(QueryFlag(context, "refresh")));
        return true;
    }

    private async Task<bool> RecommendLightAsync(HttpContext context)
    {
        var key = context.Request.Query["list"].ToString().Trim();
        await WriteJsonAsync(context, 200,
            _recommend.LightSnapshot(key.Length > 0 ? key : "recent", QueryFlag(context, "refresh")));
        return true;
    }

    private async Task<bool> BookAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        JsonObject? cached = null;
        lock (_tocGate)
        {
            if (_tocCache.TryGetValue(url, out var hit) && NowSeconds() - hit.Time < TocTtlSeconds)
            {
                cached = (JsonObject)hit.Info.DeepClone();
            }
        }
        if (cached is not null)
        {
            await WriteJsonAsync(context, 200, cached);
            return true;
        }
        try
        {
            var book = _bookDetail.BookFromUrl(url);
            if (book is null)
            {
                await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "无法识别该 URL 的书源" });
                return true;
            }
            List<Chapter> chapters;
            try
            {
                chapters = _downloader.FetchToc(book);
            }
            catch (Exception)
            {
                chapters = new List<Chapter>();
            }
            var toc = new JsonArray();
            foreach (var chapter in chapters)
            {
                toc.Add(new JsonObject { ["title"] = chapter.Title, ["url"] = chapter.Url });
            }
            var info = new JsonObject
            {
                ["title"] = book.Title,
                ["source"] = book.Source,
                ["url"] = book.Url,
                ["chapters"] = chapters.Count,
                ["first"] = chapters.Count > 0 ? chapters[0].Title : "",
                ["last"] = chapters.Count > 0 ? chapters[^1].Title : "",
                ["cover"] = book.Cover,
                ["desc"] = book.Desc,
                ["toc"] = toc,
            };
            lock (_tocGate)
            {
                _tocCache[url] = (NowSeconds(), (JsonObject)info.DeepClone());
                if (_tocCache.Count > 200)
                {
                    var oldest = _tocCache.MinBy(pair => pair.Value.Time).Key;
                    _tocCache.Remove(oldest);
                }
            }
            await WriteJsonAsync(context, 200, info);
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
            return true;
        }
    }

    private async Task<bool> OnlineReadAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        var rawCh = FirstQuery(context, "ch");
        var chIdx = rawCh.Length > 0 && int.TryParse(rawCh, out var parsedCh) ? parsedCh : 1;
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        try
        {
            var book = _bookDetail.BookFromUrl(url);
            if (book is null)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "无法识别该 URL 的书源" });
                return true;
            }
            var source = _downloader.FindSource(book);
            if (source is null)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "找不到书源" });
                return true;
            }
            var chapters = _downloader.FetchToc(book);
            if (chIdx < 1 || chIdx > chapters.Count)
            {
                await WriteJsonAsync(context, 400, new JsonObject { ["error"] = $"章节范围 1-{chapters.Count}" });
                return true;
            }
            var chapter = chapters[chIdx - 1];
            var charset = source.ContainsKey("charset") ? JsonUtil.Str(source["charset"]) : "utf-8";
            var text = _downloader.FetchChapter(chapter, source, charset);
            if (string.IsNullOrEmpty(text))
            {
                await WriteJsonAsync(context, 502, new JsonObject { ["error"] = "在线章节抓取失败" });
                return true;
            }
            text = HtmlBookParser.CleanText(text, _config.LoadSettings()["clean_rules"] as JsonArray);
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["title"] = chapter.Title,
                ["idx"] = chIdx,
                ["total"] = chapters.Count,
                ["text"] = text,
                ["mode"] = "online",
            });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
            return true;
        }
    }

    private async Task<bool> DownloadAsync(HttpContext context)
    {
        JsonObject payload;
        try
        {
            payload = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var url = JsonUtil.Trimmed(payload["url"]);
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        DownloadBook? book;
        try
        {
            book = _bookDetail.BookFromUrl(url);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
            return true;
        }
        if (book is null)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "无法识别该 URL 的书源" });
            return true;
        }
        var tid = _downloadTasks.Start(book, payload);
        await WriteJsonAsync(context, 200, new JsonObject { ["task_id"] = tid });
        return true;
    }

    private async Task<bool> StatusAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var body = _downloadTasks.Status(tid) ?? _comicTasks.Status(tid) ?? _opdsTasks.Status(tid);
        if (body is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "task not found" });
            return true;
        }
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> TasksActiveAsync(HttpContext context)
    {
        var (count, kinds) = _downloadTasks.CountActive();
        var (comicCount, comicKinds) = _comicTasks.CountActive();
        foreach (var (kind, value) in comicKinds)
        {
            kinds[kind] = JsonUtil.Int(kinds[kind]) + JsonUtil.Int(value);
        }
        var (opdsCount, opdsKinds) = _opdsTasks.CountActive();
        foreach (var (kind, value) in opdsKinds)
        {
            kinds[kind] = JsonUtil.Int(kinds[kind]) + JsonUtil.Int(value);
        }
        var runningSearch = _searchTasks.RunningCount();
        if (runningSearch > 0) kinds["search"] = runningSearch;
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["count"] = count + comicCount + opdsCount + runningSearch,
            ["kinds"] = kinds,
        });
        return true;
    }

    private async Task<bool> TasksAllAsync(HttpContext context)
    {
        var rawLimit = JsonUtil.Int(_config.LoadSettings()["task_panel_max"], 0);
        var limit = rawLimit != 0 ? rawLimit : 50;
        limit = Math.Clamp(limit, 10, 200);
        _downloadTasks.Prune();
        _comicTasks.Prune();
        _searchTasks.Prune();
        _opdsTasks.Prune();
        var items = _downloadTasks.PanelItems();
        items.AddRange(_comicTasks.PanelItems());
        items.AddRange(_searchTasks.PanelItems());
        items.AddRange(_opdsTasks.PanelItems());
        items.Sort((left, right) =>
            JsonUtil.Double(right["added"]).CompareTo(JsonUtil.Double(left["added"])));
        var tasks = new JsonArray();
        foreach (var item in items.Take(limit)) tasks.Add(item);
        await WriteJsonAsync(context, 200, new JsonObject { ["tasks"] = tasks });
        return true;
    }

    private async Task<bool> TaskControlAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var tid = JsonUtil.Trimmed(data["id"]);
        var action = JsonUtil.Trimmed(data["action"]).ToLowerInvariant();
        if (tid.Length == 0 || action is not ("stop" or "pause" or "resume" or "switch_local"))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "参数缺失(id/action)" });
            return true;
        }
        var searchResult = _searchTasks.Control(tid, action);
        if (searchResult is { } handled)
        {
            await WriteJsonAsync(context, handled.Status, handled.Body);
            return true;
        }
        if (_comicTasks.Find(tid) is not null)
        {
            var (comicStatus, comicBody) = _comicTasks.Control(tid, action);
            await WriteJsonAsync(context, comicStatus, comicBody);
            return true;
        }
        if (_opdsTasks.Find(tid) is not null)
        {
            var (opdsStatus, opdsBody) = _opdsTasks.Control(tid, action);
            await WriteJsonAsync(context, opdsStatus, opdsBody);
            return true;
        }
        var (status, body) = _downloadTasks.Control(tid, action);
        await WriteJsonAsync(context, status, body);
        return true;
    }

    private async Task<bool> TaskHistoryAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject { ["history"] = _taskLog.List() });
        return true;
    }

    private async Task<bool> TaskHistoryClearAsync(HttpContext context)
    {
        _taskLog.Clear();
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true });
        return true;
    }

    private async Task<bool> ConvertAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var fname = JsonUtil.Trimmed(data["file"]);
        var (status, body) = _converter.Convert(fname);
        await WriteJsonAsync(context, status, body);
        return true;
    }

    private async Task<bool> FilesAsync(HttpContext context)
    {
        var files = new JsonArray();
        var roots = new List<string> { Path.GetFullPath(_files.GetOutDir()) };
        var legacy = Path.GetFullPath(Path.Combine(_paths.DataDir, "downloads"));
        if (!string.Equals(legacy, roots[0], StringComparison.Ordinal) && Directory.Exists(legacy))
        {
            roots.Add(legacy);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            string[] names;
            try
            {
                names = Directory.GetFiles(root)
                    .Select(item => Path.GetFileName(item))
                    .OrderBy(item => item, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (IOException)
            {
                continue;
            }
            foreach (var name in names)
            {
                if (seen.Contains(name)) continue;
                if (!name.EndsWith(".txt", StringComparison.Ordinal) &&
                    !name.EndsWith(".epub", StringComparison.Ordinal))
                {
                    continue;
                }
                var full = Path.Combine(root, name);
                long size;
                try
                {
                    size = new FileInfo(full).Length;
                }
                catch (IOException)
                {
                    continue;
                }
                if (size <= 0) continue;
                seen.Add(name);
                var cover = "";
                try
                {
                    if (_covers.HasCover(full)) cover = "/api/book_cover?file=" + PyPath.Quote(name);
                }
                catch (Exception)
                {
                    cover = "";
                }
                files.Add(new JsonObject
                {
                    ["name"] = name,
                    ["size"] = size,
                    ["cover_url"] = cover,
                });
            }
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["files"] = files });
        return true;
    }

    private async Task<bool> ReadMetaAsync(HttpContext context)
    {
        var fname = FirstQuery(context, "file").Trim();
        var path = _files.ResolveBookFile(fname);
        if (path is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        try
        {
            var (title, chapters) = TxtBookReader.ReadMeta(path);
            var items = new JsonArray();
            foreach (var chapter in chapters)
            {
                items.Add(new JsonObject { ["idx"] = chapter.Idx, ["title"] = chapter.Title });
            }
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["title"] = title,
                ["chapters"] = items,
                ["total"] = chapters.Count,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
        }
        return true;
    }

    private async Task<bool> ReadTxtAsync(HttpContext context)
    {
        var fname = FirstQuery(context, "file").Trim();
        var idx = QueryInt(context, "ch");
        var path = _files.ResolveBookFile(fname);
        if (path is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        try
        {
            var chapter = TxtBookReader.ReadChapter(path, idx);
            if (chapter is null)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "章节不存在" });
                return true;
            }
            var text = HtmlBookParser.CleanText(chapter.Text, _config.LoadSettings()["clean_rules"] as JsonArray);
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["idx"] = chapter.Idx,
                ["title"] = chapter.Title,
                ["text"] = text,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
        }
        return true;
    }

    private async Task<bool> EpubMetaAsync(HttpContext context)
    {
        var fname = FirstQuery(context, "file").Trim();
        if (fname.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 file" });
            return true;
        }
        if (fname.Contains("..") || fname.Contains('/') || fname.Contains('\\'))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法文件名" });
            return true;
        }
        var path = _files.ResolveBookFile(fname);
        if (path is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        try
        {
            var chapters = EpubReader.Parse(path);
            var items = new JsonArray();
            foreach (var chapter in chapters)
            {
                items.Add(new JsonObject
                {
                    ["idx"] = chapter.Idx,
                    ["title"] = chapter.Title,
                    ["path"] = chapter.Path,
                    ["volume"] = chapter.Volume,
                });
            }
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["title"] = fname,
                ["total"] = chapters.Count,
                ["chapters"] = items,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"EPUB 解析失败: {ex.Message}" });
        }
        return true;
    }

    private async Task<bool> EpubReadAsync(HttpContext context)
    {
        var fname = FirstQuery(context, "file").Trim();
        var idx = QueryInt(context, "ch");
        if (fname.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 file" });
            return true;
        }
        if (fname.Contains("..") || fname.Contains('/') || fname.Contains('\\'))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法文件名" });
            return true;
        }
        var path = _files.ResolveBookFile(fname);
        if (path is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        try
        {
            var (title, text, html) = EpubReader.ReadChapter(path, idx);
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["title"] = title,
                ["text"] = text,
                ["html"] = html,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"章节读取失败: {ex.Message}" });
        }
        return true;
    }

    private async Task<bool> EpubAssetAsync(HttpContext context)
    {
        var fname = FirstQuery(context, "file").Trim();
        var asset = FirstQuery(context, "path").Trim();
        if (fname.Length == 0 || asset.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 file/path" });
            return true;
        }
        if (fname.Contains("..") || fname.Contains('/') || fname.Contains('\\'))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法文件名" });
            return true;
        }
        var path = _files.ResolveBookFile(fname);
        if (path is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        byte[] data;
        try
        {
            data = EpubReader.ReadAsset(path, asset);
        }
        catch (EpubAssetMissingException)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "资源不存在" });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"资源读取失败: {ex.Message}" });
            return true;
        }
        var ext = Path.GetExtension(asset).ToLowerInvariant();
        var ctype = ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".bmp" => "image/bmp",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".css" => "text/css",
            _ => "application/octet-stream",
        };
        await WriteBytesAsync(context, 200, ctype, data, "max-age=3600");
        return true;
    }

    private async Task<bool> CoverAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        if (!url.StartsWith("http", StringComparison.Ordinal))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法封面地址" });
            return true;
        }
        var denied = RemoteUrlError(url, "封面地址");
        if (denied is not null)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = denied });
            return true;
        }
        int status;
        string ctype;
        byte[] data;
        try
        {
            (status, ctype, data) = await FetchImageAsync(url, context.RequestAborted);
            // 验证中心 cookie 兜底（401/403 时重试）依赖 novel.verify，尚未迁移
        }
        catch (Exception)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["error"] = "封面加载失败" });
            return true;
        }
        if (status != 200 || data.Length == 0)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["error"] = $"封面加载失败 HTTP {status}" });
            return true;
        }
        await WriteBytesAsync(context, 200, ctype, data, "max-age=86400");
        return true;
    }

    private async Task<bool> BookCoverAsync(HttpContext context)
    {
        var fname = FirstQuery(context, "file").Trim();
        var src = _files.ResolveBookFile(fname);
        if (src is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        string coverPath;
        try
        {
            coverPath = _covers.EnsureCover(src);
        }
        catch (Exception)
        {
            coverPath = "";
        }
        if (coverPath.Length == 0 || !File.Exists(coverPath))
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "没有可用封面" });
            return true;
        }
        byte[] data;
        try
        {
            data = await File.ReadAllBytesAsync(coverPath, context.RequestAborted);
        }
        catch (IOException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "封面读取失败" });
            return true;
        }
        await WriteBytesAsync(context, 200, CoverStore.ContentType(coverPath), data, "max-age=86400");
        return true;
    }

    // ---------------- 手机配对 / 书目 / 离线包 / 进度 / 回传 ----------------

    private static JsonObject Unauthorized() => new()
    {
        ["error"] = "需要配对令牌",
        ["code"] = "unauthorized",
    };

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];

    private static string ClientIp(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        var ip = address is null
            ? ""
            : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        // 仅本机反代(隧道)才信任转发头;局域网客户端伪造 XFF 不能绕过配对失败限流
        if (ip is not ("127.0.0.1" or "::1")) return ip;
        foreach (var key in new[] { "CF-Connecting-IP", "X-Real-IP" })
        {
            var value = context.Request.Headers[key].ToString().Trim();
            if (value.Length > 0) return Truncate(value, 64);
        }
        var xff = context.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim();
        if (xff.Length > 0) return Truncate(xff, 64);
        return ip;
    }

    /// <summary>本机直连才免 token；隧道转发（带 Forwarded 头）一律视为远程。</summary>
    private static bool IsTrustedLocal(HttpContext context)
    {
        if (!IsLoopback(context.Connection.RemoteIpAddress)) return false;
        foreach (var key in new[]
                 {
                     "CF-Connecting-IP", "X-Forwarded-For", "X-Real-IP", "Forwarded", "X-Forwarded-Host",
                     "X-Forwarded-Proto",
                 })
        {
            if (!string.IsNullOrEmpty(context.Request.Headers[key].ToString())) return false;
        }
        var host = context.Request.Host.Host;
        if (host.Length > 0)
        {
            var name = host.ToLowerInvariant();
            if (name is not ("127.0.0.1" or "localhost" or "::1")) return false;
        }
        return true;
    }

    /// <summary>
    /// 与 Python _guard 一致：局域网开关关掉时非本机请求一律 403；
    /// /api/ 与 /downloads/ 之外放行静态资源；其余要求 Bearer 配对令牌。
    /// </summary>
    private async Task<bool> GuardAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        if (path is "/api/ping" or "/api/mobile/ping" or "/api/mobile/pair/confirm") return true;
        if (!LanAllowed(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["error"] = "电脑未开启「局域网访问」,请在电脑端打开后重试",
                ["code"] = "lan_disabled",
            });
            return false;
        }
        if (IsTrustedLocal(context)) return true;
        if (!path.StartsWith("/api/", StringComparison.Ordinal) &&
            !path.StartsWith("/downloads/", StringComparison.Ordinal))
        {
            return true;
        }
        var token = RequestToken(context);
        var device = token.Length == 0
            ? null
            : _auth.VerifyToken(token, ClientIp(context), context.Request.Headers.UserAgent.ToString());
        if (device is not null) return true;
        await WriteJsonAsync(context, 401, Unauthorized());
        return false;
    }

    private static string RequestToken(HttpContext context)
    {
        var auth = context.Request.Headers.Authorization.ToString().Trim();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return auth[7..].Trim();
        var token = context.Request.Headers["X-NC-Token"].ToString().Trim();
        if (token.Length > 0) return token;
        // <img>/<a> 无法带请求头，资源型 GET 允许 ?token=
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            return FirstQuery(context, "token").Trim();
        }
        return "";
    }

    /// <summary>当前请求所属手机设备 id；电脑本机直连（调试/桌面自用）记为 local。</summary>
    private string MobileDeviceId(HttpContext context)
    {
        // 与 Python _guard 一致：本机直连在验 token 之前就短路，设备恒为 local
        if (IsTrustedLocal(context)) return "local";
        var token = RequestToken(context);
        if (token.Length == 0) return "";
        var device = _auth.VerifyToken(token, ClientIp(context),
            context.Request.Headers.UserAgent.ToString());
        return device is null ? "" : JsonUtil.Str(device["id"]);
    }

    private static string ServerName()
    {
        var name = Environment.MachineName;
        return string.IsNullOrEmpty(name) ? "NovelCrawler" : name;
    }

    private string MobileBuildId()
    {
        if (_info.WebRoot.Length == 0) return "";
        try
        {
            var path = Path.Combine(_info.WebRoot, "mobile-app", "index.html");
            using var reader = new StreamReader(path, Encoding.UTF8);
            var buffer = new char[20000];
            var count = reader.ReadBlock(buffer, 0, buffer.Length);
            var match = MobileBuildRe.Match(new string(buffer, 0, count));
            return match.Success ? match.Groups[1].Value : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    private (string Scheme, int Port) MobileBaseScheme(HttpContext context)
    {
        var https = JsonUtil.Truthy(_config.LoadSettings()["https_enabled"]);
        var port = _runtime.BasePort;
        return https ? ("https", port + 1) : ("http", port);
    }

    private bool LanAllowed(HttpContext context)
    {
        // HTTPS 反代进来的请求 peer 恒为回环；带了 XFF 才代表真实客户端在局域网
        var loopback = IsLoopback(context.Connection.RemoteIpAddress);
        if (loopback && (!BackendRuntime.IsTlsForwarded(context) ||
                         context.Request.Headers["X-Forwarded-For"].ToString().Length == 0))
        {
            return true;
        }
        try
        {
            return JsonUtil.Truthy(_config.LoadSettings()["lan_access"]);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private List<string> MobileCandidates(HttpContext context)
    {
        var (scheme, port) = MobileBaseScheme(context);
        var outList = new List<string>();
        try
        {
            // 穿透运行时公网地址排最前：手机往往不在同一局域网，局域网候选只能兜底
            var tunnelUrl = JsonUtil.Str(_runtime.Tunnel.Status()["url"]).Trim().TrimEnd('/');
            if (tunnelUrl.StartsWith("http", StringComparison.Ordinal)) outList.Add(tunnelUrl);
        }
        catch (Exception)
        {
        }
        foreach (var node in NetInfo.Candidates(port, scheme))
        {
            if (node is not JsonObject item) continue;
            var url = JsonUtil.Str(item["url"]);
            if (url.Length > 0 && !outList.Contains(url)) outList.Add(url);
        }
        return outList;
    }

    private static JsonArray CapabilitiesArray()
    {
        var result = new JsonArray();
        foreach (var item in Capabilities) result.Add(item);
        return result;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var result = new JsonArray();
        foreach (var item in values) result.Add(item);
        return result;
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task SendAttachmentAsync(HttpContext context, string path, string ctype,
        string filename)
    {
        var total = new FileInfo(path).Length;
        context.Response.StatusCode = 200;
        context.Response.ContentType = ctype;
        context.Response.Headers["Content-Disposition"] =
            "attachment; filename*=UTF-8''" + PyPath.Quote(filename);
        context.Response.ContentLength = total;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, useAsync: true);
        await stream.CopyToAsync(context.Response.Body, 65536, context.RequestAborted);
    }

    private async Task<bool> MobilePingAsync(HttpContext context)
    {
        // 这里必须自己取一次 scheme：下面 payload 里的 https 字段要用它
        string scheme;
        try
        {
            (scheme, _) = MobileBaseScheme(context);
        }
        catch (Exception)
        {
            scheme = "http";
        }
        var token = RequestToken(context);
        JsonObject? device = null;
        if (token.Length > 0)
        {
            device = _auth.VerifyToken(token, ClientIp(context),
                context.Request.Headers.UserAgent.ToString());
            if (device is null)
            {
                await WriteJsonAsync(context, 401, new JsonObject
                {
                    ["error"] = "配对令牌已失效",
                    ["code"] = "unauthorized",
                });
                return true;
            }
        }
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["name"] = ServerName(),
            ["version"] = _info.AppVersion,
            ["api"] = MobileAuth.ApiVersion,
            ["auth"] = "pair",
            ["capabilities"] = CapabilitiesArray(),
            ["mobile_build"] = MobileBuildId(),
            ["candidates"] = ToJsonArray(MobileCandidates(context)),
            ["https"] = scheme == "https",
            ["pin"] = _runtime.TlsPin(),
            ["lan_access"] = LanAllowed(context),
            ["t"] = JsonUtil.NowSeconds(),
        };
        if (device is not null)
        {
            payload["paired"] = true;
            payload["device_id"] = JsonUtil.Str(device["id"]);
        }
        await WriteJsonAsync(context, 200, payload);
        return true;
    }

    private async Task<bool> MobilePairStartAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机生成配对码",
            });
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            body = new JsonObject();
        }
        var baseRaw = JsonUtil.Trimmed(body["base_url"]).TrimEnd('/');
        var chosenHost = "";
        if (baseRaw.Length > 0)
        {
            if (!Uri.TryCreate(baseRaw, UriKind.Absolute, out var parsed) ||
                string.IsNullOrEmpty(parsed.Host))
            {
                await WriteJsonAsync(context, 400, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = "base_url 不合法",
                });
                return true;
            }
            chosenHost = parsed.Host;
        }
        // 协议与端口一律按当前 TLS 状态归一
        var (scheme, port) = MobileBaseScheme(context);
        var candidates = MobileCandidates(context);
        if (chosenHost.Length == 0)
        {
            chosenHost = NetInfo.BestIp();
            if (chosenHost.Length == 0 || chosenHost == "127.0.0.1")
            {
                var host = context.Request.Host.Host;
                chosenHost = host.Length > 0 ? host : "127.0.0.1";
            }
        }
        var baseUrl = $"{scheme}://{chosenHost}:{port}";
        var ordered = new List<string> { baseUrl };
        ordered.AddRange(candidates.Where(url => url.TrimEnd('/') != baseUrl));
        var lan = JsonUtil.Truthy(_config.LoadSettings()["lan_access"]);
        var lanAuto = false;
        if (!lan)
        {
            try
            {
                _config.SaveSettings(new JsonObject { ["lan_access"] = true });
                lan = true;
                lanAuto = true;
            }
            catch (Exception)
            {
                // 与 Python 一致：写配置失败不影响生成配对码
            }
        }
        var (sshTarget, sshPassword) = PairSshTarget(chosenHost);
        var result = _auth.StartPair(ServerName(), baseUrl, ordered.Take(5).ToList(), pin: _runtime.TlsPin(),
            ssh: sshTarget, sshPassword: sshPassword);
        result["base_url"] = baseUrl;
        result["candidates"] = ToJsonArray(ordered.Take(5));
        result["lan_access"] = lan;
        result["lan_auto_enabled"] = lanAuto;
        result["scheme"] = scheme;
        // 手机连不上最常见的原因是防火墙拦截；配对面板据此提示并提供一键放行。
        result["firewall"] = Diagnostics.FirewallRule();
        await WriteJsonAsync(context, 200, result);
        return true;
    }

    /// <summary>配对二维码里的 SSH 通道：内建 sshd 优先，其次系统 sshd（与 Python 一致）。</summary>
    private (string Target, string Password) PairSshTarget(string chosenHost)
    {
        try
        {
            var st = _runtime.Sshd.Status();
            if (JsonUtil.Truthy(st["running"]))
            {
                var user = JsonUtil.Str(st["user"]);
                if (user.Length == 0) user = SshdService.DefaultUser;
                var port = JsonUtil.Int(st["port"], 0);
                return ($"{user}@{chosenHost}:{port}", SshdService.EnsurePassword(_config));
            }
            var system = Diagnostics.SshdStatus();
            if (JsonUtil.Truthy(system["running"]) && JsonUtil.Truthy(system["listening"]) &&
                JsonUtil.Truthy(system["password_auth"]))
            {
                var user = Environment.GetEnvironmentVariable("USERNAME") ??
                           Environment.GetEnvironmentVariable("USER") ?? "";
                if (user.Length > 0)
                {
                    return ($"{user}@{chosenHost}:{JsonUtil.Int(system["port"], 22)}", "");
                }
            }
        }
        catch (Exception)
        {
        }
        return ("", "");
    }

    private async Task<bool> MobilePairConfirmAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "请求体非法",
            });
            return true;
        }
        var (result, status) = _auth.ConfirmPair(
            JsonUtil.Str(body["code"]),
            JsonUtil.Str(body["device_id"]),
            JsonUtil.Str(body["device_name"]),
            ClientIp(context),
            context.Request.Headers.UserAgent.ToString());
        if (JsonUtil.Truthy(result["ok"]))
        {
            result["server"] = new JsonObject
            {
                ["name"] = ServerName(),
                ["version"] = _info.AppVersion,
                ["api"] = MobileAuth.ApiVersion,
                ["capabilities"] = CapabilitiesArray(),
                ["candidates"] = ToJsonArray(MobileCandidates(context)),
                ["https"] = MobileBaseScheme(context).Scheme == "https",
                ["pin"] = _runtime.TlsPin(),
            };
        }
        await WriteJsonAsync(context, status, result);
        return true;
    }

    // ---------------- 远程连接：网络 / 诊断 / TLS ----------------

    private bool TryHttpsRedirect(HttpContext context)
    {
        if (BackendRuntime.IsTlsForwarded(context)) return false;
        if (!_runtime.HttpsEnabled || !_runtime.HttpsOnly) return false;
        if (IsLoopback(context.Connection.RemoteIpAddress)) return false;
        var host = context.Request.Host.Host;
        if (host.Length == 0) return false;
        var location = $"https://{host}:{_runtime.BasePort + 1}{context.Request.Path}{context.Request.QueryString}";
        context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
        context.Response.Headers.Location = location;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = 0;
        return true;
    }

    private static bool QueryFlag(HttpContext context, string name)
    {
        var value = FirstQuery(context, name).Trim();
        return value is "1" or "true" or "yes";
    }

    private static string QrPngBase64(string text, int pixelsPerModule = 4,
        QRCodeGenerator.ECCLevel ecc = QRCodeGenerator.ECCLevel.M)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, ecc);
        var png = new PngByteQRCode(data).GetGraphic(pixelsPerModule,
            new byte[] { 0x1d, 0x1d, 0x1f }, new byte[] { 0xff, 0xff, 0xff });
        return Convert.ToBase64String(png);
    }

    private async Task<bool> NetworkAsync(HttpContext context)
    {
        var force = QueryFlag(context, "force");
        var now = JsonUtil.NowSeconds();
        if (!force && _runtime.TryGetLanCache(now, out var cached))
        {
            await WriteJsonAsync(context, 200, cached);
            return true;
        }

        var lan = JsonUtil.Truthy(_config.LoadSettings()["lan_access"]);
        var (scheme, mobilePort) = MobileBaseScheme(context);
        var portText = mobilePort.ToString();
        var hotspot = Hotspot.Detect(force);
        var adapters = hotspot["adapters"] as JsonArray ?? new JsonArray();
        var ips = adapters.OfType<JsonObject>()
            .Select(item => JsonUtil.Str(item["ip"]))
            .Where(ip => ip.Length > 0)
            .ToList();
        if (ips.Count == 0)
        {
            ips = (hotspot["ips"] as JsonArray)?.Select(JsonUtil.Str).Where(ip => ip.Length > 0).ToList()
                  ?? new List<string>();
        }
        if (ips.Count == 0)
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.ReceiveTimeout = 500;
                socket.Connect(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 80));
                ips.Add(((IPEndPoint)socket.LocalEndPoint!).Address.ToString());
            }
            catch (SocketException)
            {
            }
        }

        var candidates = new JsonArray();
        foreach (var node in adapters)
        {
            if (node is not JsonObject item) continue;
            var ip = JsonUtil.Str(item["ip"]);
            candidates.Add(new JsonObject
            {
                ["url"] = $"{scheme}://{ip}:{portText}",
                ["ip"] = ip,
                ["kind"] = JsonUtil.Str(item["kind"]),
                ["label"] = JsonUtil.Str(item["label"]),
                ["name"] = JsonUtil.Str(item["name"]),
                ["recommended"] = JsonUtil.Truthy(item["recommended"]),
            });
        }

        var primaryIp = "";
        var qrBase64 = "";
        try
        {
            primaryIp = Hotspot.BestLanIp();
            if (primaryIp.Length == 0) primaryIp = ips.Count > 0 ? ips[0] : "127.0.0.1";
            qrBase64 = QrPngBase64($"{scheme}://{primaryIp}:{portText}/m");
        }
        catch (Exception)
        {
        }

        var shownIps = new JsonArray();
        foreach (var ip in ips.Take(8)) shownIps.Add(ip);
        var data = new JsonObject
        {
            ["lan_access"] = lan,
            ["ips"] = shownIps,
            ["port"] = portText,
            ["primary_ip"] = primaryIp.Length > 0 ? primaryIp : (ips.Count > 0 ? ips[0] : ""),
            ["app_url"] = primaryIp.Length > 0 && portText.Length > 0
                ? $"{scheme}://{primaryIp}:{portText}/m"
                : "",
            ["adapters"] = adapters.DeepClone(),
            ["candidates"] = candidates,
            ["scheme"] = scheme,
            ["https_enabled"] = scheme == "https",
            ["https_port"] = _runtime.BasePort + 1,
            ["qr_b64"] = qrBase64,
        };
        _runtime.SetLanCache(data, now);
        await WriteJsonAsync(context, 200, data);
        return true;
    }

    private async Task<bool> DoctorAsync(HttpContext context)
    {
        var lan = JsonUtil.Truthy(_config.LoadSettings()["lan_access"]);
        var (scheme, mobilePort) = MobileBaseScheme(context);
        var only = _runtime.HttpsOnly;
        JsonObject data;
        try
        {
            data = Diagnostics.Diagnose(_runtime.Tls, mobilePort, lan, _runtime.HttpBindHost, scheme, only);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"体检失败: {ex.Message}",
            });
            return true;
        }
        data["http_port"] = _runtime.BasePort;
        await WriteJsonAsync(context, 200, data);
        return true;
    }

    private async Task<bool> NetProbeAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机",
            });
            return true;
        }
        var listenHost = _runtime.HttpBindHost;
        var listenPort = _runtime.BasePort;
        var probes = new JsonObject();
        var snapshot = NetInfo.Adapters(force: true);
        foreach (var item in snapshot)
        {
            if (item.Ip.Length == 0) continue;
            probes[item.Ip] = ProbeSelf(item.Ip, listenPort, item.Kind);
        }
        var hotspot = Hotspot.Detect(force: true);
        var adapters = new JsonArray();
        foreach (var item in NetInfo.Adapters(force: true))
        {
            adapters.Add(new JsonObject
            {
                ["ip"] = item.Ip,
                ["kind"] = item.Kind,
                ["label"] = item.Label,
            });
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["version"] = _info.AppVersion,
            ["listen"] = new JsonObject
            {
                ["host"] = listenHost,
                ["port"] = listenPort,
                ["wildcard"] = listenHost is "0.0.0.0" or "::" or "",
            },
            ["lan_access"] = LanAllowed(context),
            ["adapters"] = adapters,
            ["self_connect"] = probes,
            ["firewall"] = Diagnostics.FirewallRule(),
            ["hotspot"] = new JsonObject
            {
                ["on"] = hotspot["hotspot_on"]?.DeepClone(),
                ["ips"] = hotspot["hotspot_ips"]?.DeepClone(),
                ["gw"] = hotspot["hotspot_gw"]?.DeepClone(),
                ["ssid"] = hotspot["wifi_ssid"]?.DeepClone(),
            },
            ["candidates"] = ToJsonArray(MobileCandidates(context)),
        });
        return true;
    }

    private static string ProbeSelf(string host, int port, string kind)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            client.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
            return "ok";
        }
        catch (OperationCanceledException)
        {
            return kind == NetInfo.KindHotspot
                ? "unknown(热点自连不通,不代表手机连不上)"
                : "TimeoutError";
        }
        catch (SocketException ex)
        {
            if (kind == NetInfo.KindHotspot) return "unknown(热点自连不通,不代表手机连不上)";
            return ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => "ConnectionRefusedError",
                SocketError.TimedOut => "TimeoutError",
                _ => "OSError",
            };
        }
    }

    private async Task<bool> TlsInfoAsync(HttpContext context)
    {
        var enabled = _runtime.HttpsEnabled;
        var only = _runtime.HttpsOnly;
        var (scheme, mobilePort) = MobileBaseScheme(context);
        JsonObject status;
        try
        {
            status = _runtime.Tls.Status();
        }
        catch (Exception ex)
        {
            status = new JsonObject
            {
                ["available"] = false,
                ["error"] = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message,
            };
        }
        var result = new JsonObject
        {
            ["ok"] = true,
            ["enabled"] = enabled,
            ["only"] = only,
            ["listening"] = _runtime.HttpsListening,
            ["scheme"] = scheme,
            ["port"] = mobilePort,
            ["http_port"] = _runtime.BasePort,
            ["https_port"] = _runtime.BasePort + 1,
            ["ca_url"] = "/tls/ca.crt",
        };
        foreach (var (key, value) in status) result[key] = value?.DeepClone();
        await WriteJsonAsync(context, 200, result);
        return true;
    }

    private async Task<bool> TlsToggleAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机修改",
            });
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            body = new JsonObject();
        }
        var settings = _config.LoadSettings();
        var enabled = body.ContainsKey("enabled")
            ? JsonUtil.Truthy(body["enabled"])
            : JsonUtil.Truthy(settings["https_enabled"]);
        var only = body.ContainsKey("only")
            ? JsonUtil.Truthy(body["only"])
            : JsonUtil.Truthy(settings["https_only"]);
        if (!enabled) only = false;
        var fingerprint = "";
        var caFingerprint = "";
        if (enabled)
        {
            try
            {
                var info = _runtime.Tls.Ensure(NetInfo.LocalIps());
                if (!JsonUtil.Truthy(info["ok"]))
                {
                    await WriteJsonAsync(context, 500, new JsonObject
                    {
                        ["ok"] = false,
                        ["error"] = JsonUtil.Str(info["error"]).Length > 0
                            ? JsonUtil.Str(info["error"])
                            : "生成证书失败",
                    });
                    return true;
                }
                fingerprint = JsonUtil.Str(info["fingerprint"]);
                caFingerprint = JsonUtil.Str(info["ca_fingerprint"]);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, 500, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = $"生成证书失败: {ex.Message}",
                });
                return true;
            }
        }
        try
        {
            _config.SaveSettings(new JsonObject
            {
                ["https_enabled"] = enabled,
                ["https_only"] = only,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = ex.Message,
            });
            return true;
        }
        var listening = await _runtime.ApplyTlsRuntimeAsync();
        _runtime.InvalidateLanCache();
        var error = enabled && !listening
            ? $"端口 {_runtime.BasePort + 1} 被占用,HTTPS 未能启动"
            : "";
        var (scheme, mobilePort) = MobileBaseScheme(context);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = error.Length == 0,
            ["error"] = error.Length > 0 ? error : null,
            ["enabled"] = enabled,
            ["only"] = only,
            ["listening"] = listening,
            ["fingerprint"] = fingerprint,
            ["ca_fingerprint"] = caFingerprint,
            ["scheme"] = scheme,
            ["port"] = mobilePort,
            ["restart_required"] = false,
        });
        return true;
    }

    private async Task<bool> TlsCaAsync(HttpContext context)
    {
        var pem = _runtime.Tls.ReadCaPem();
        if (pem.Length == 0)
        {
            await WriteJsonAsync(context, 404, new JsonObject
            {
                ["error"] = "证书尚未生成,请先开启 HTTPS",
            });
            return true;
        }
        var body = Encoding.ASCII.GetBytes(pem);
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/x-x509-ca-cert";
        context.Response.Headers.ContentDisposition = "attachment; filename=\"novelist-ca.crt\"";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
        return true;
    }

    private async Task<bool> SshdInfoAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机查看",
            });
            return true;
        }
        JsonObject cfg;
        try
        {
            cfg = _config.LoadSettings();
        }
        catch (Exception)
        {
            cfg = new JsonObject();
        }
        var st = _runtime.Sshd.Status();
        var port = JsonUtil.Int(cfg["sshd_port"], 0);
        if (port <= 0) port = SshdService.DefaultPort;
        var user = JsonUtil.Str(cfg["sshd_user"]).Trim();
        if (user.Length == 0) user = SshdService.DefaultUser;
        var targetPort = JsonUtil.Int(st["target_port"], 0);
        if (targetPort <= 0) targetPort = _runtime.BasePort;
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["enabled"] = JsonUtil.Truthy(cfg["sshd_enabled"]),
            ["running"] = JsonUtil.Truthy(st["running"]),
            ["port"] = port,
            ["user"] = user,
            ["password"] = SshdService.EnsurePassword(_config),
            ["target_port"] = targetPort,
            ["error"] = JsonUtil.Str(st["error"]),
            ["available"] = true,
        });
        return true;
    }

    private async Task<bool> SshdToggleAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机修改",
            });
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            body = new JsonObject();
        }
        var cfg = _config.LoadSettings();
        var enabled = body.ContainsKey("enabled")
            ? JsonUtil.Truthy(body["enabled"])
            : JsonUtil.Truthy(cfg["sshd_enabled"]);
        var rawPort = body.ContainsKey("port") && JsonUtil.Truthy(body["port"]) ? body["port"] : null;
        rawPort ??= JsonUtil.Truthy(cfg["sshd_port"]) ? cfg["sshd_port"] : null;
        int port;
        if (rawPort is JsonValue portValue && portValue.TryGetValue<bool>(out var portFlag))
        {
            // 与 Python int(True/False) 一致
            port = portFlag ? 1 : 0;
        }
        else if (rawPort is JsonValue textValue && textValue.TryGetValue<string>(out var portText))
        {
            // Python int("abc") 会抛错落到 500 兜底，这里同样不接受非整数文本
            if (!int.TryParse(portText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port))
            {
                throw new FormatException($"端口不是整数: {portText}");
            }
        }
        else
        {
            port = JsonUtil.Int(rawPort, SshdService.DefaultPort);
        }
        var rawUser = body.ContainsKey("user") && JsonUtil.Truthy(body["user"]) ? body["user"] : null;
        rawUser ??= JsonUtil.Truthy(cfg["sshd_user"]) ? cfg["sshd_user"] : null;
        var user = JsonUtil.Str(rawUser).Trim();
        if (user.Length == 0) user = SshdService.DefaultUser;
        if (port < 1 || port > 65535)
        {
            await WriteJsonAsync(context, 400, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "端口需在 1~65535 之间",
            });
            return true;
        }
        var payload = new JsonObject
        {
            ["sshd_enabled"] = enabled,
            ["sshd_port"] = port,
            ["sshd_user"] = user,
        };
        if (JsonUtil.Truthy(body["reset_password"])) payload["sshd_password"] = "";
        try
        {
            _config.SaveSettings(payload);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = ex.Message,
            });
            return true;
        }
        var result = _runtime.ApplySshdRuntime();
        if (!JsonUtil.Truthy(result["running"]) && enabled)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = JsonUtil.Str(result["error"]) is { Length: > 0 } error
                    ? error
                    : "内建 SSH 未能启动",
                ["enabled"] = enabled,
                ["running"] = false,
            });
            return true;
        }
        _runtime.InvalidateLanCache();
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["enabled"] = enabled,
            ["running"] = JsonUtil.Truthy(result["running"]),
            ["port"] = port,
            ["user"] = user,
            ["password"] = SshdService.EnsurePassword(_config),
            ["error"] = JsonUtil.Str(result["error"]),
        });
        return true;
    }

    private async Task<bool> HotspotAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, Hotspot.Detect(QueryFlag(context, "force")));
        return true;
    }

    private async Task<bool> HotspotOpenAsync(HttpContext context)
    {
        if (!OperatingSystem.IsWindows())
        {
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅支持 Windows",
            });
            return true;
        }
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:network-mobilehotspot")
            {
                UseShellExecute = true,
            });
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = ex.Message,
            });
        }
        return true;
    }

    private async Task<bool> TunnelInfoAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, _runtime.Tunnel.Status());
        return true;
    }

    private async Task<bool> TunnelPresetsAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机",
            });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["providers"] = TunnelManager.Providers.DeepClone(),
            ["clients"] = TunnelManager.DetectClients(),
        });
        return true;
    }

    private async Task<bool> TunnelControlAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = context.Request.ContentLength is null or <= 0
                ? new JsonObject()
                : await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var action = JsonUtil.Str(body.ContainsKey("action") ? body["action"] : null);
        if (action == "start_auto")
        {
            var errors = new List<string>();
            foreach (var preset in TunnelManager.GetSshPresets(_runtime.BasePort))
            {
                _runtime.Tunnel.Stop();
                var result = _runtime.Tunnel.Start(preset.Cmd, TunnelManager.ParseArgs(preset.Args), "");
                if (!JsonUtil.Truthy(result["ok"]))
                {
                    errors.Add($"{preset.Name}: {JsonUtil.Str(result["error"])}");
                    continue;
                }
                // 最多等 12 秒抓公网地址（客户端横幅打到 stdout 后由读线程捕获）
                for (var i = 0; i < 24; i++)
                {
                    var st = _runtime.Tunnel.Status();
                    var url = JsonUtil.Str(st["url"]);
                    if (url.Length > 0)
                    {
                        try
                        {
                            _config.SaveSettings(new JsonObject
                            {
                                ["tunnel_cmd"] = preset.Cmd,
                                ["tunnel_args"] = preset.Args,
                                ["tunnel_url_regex"] = "",
                                ["tunnel_autostart"] = false,
                            });
                        }
                        catch (Exception)
                        {
                        }
                        await WriteJsonAsync(context, 200, new JsonObject
                        {
                            ["ok"] = true,
                            ["url"] = url,
                            ["preset"] = preset.Name,
                            ["running"] = true,
                        });
                        return true;
                    }
                    if (!JsonUtil.Truthy(st["running"])) break;
                    await Task.Delay(500);
                }
                errors.Add($"{preset.Name}: 未获得公网地址");
                _runtime.Tunnel.Stop();
            }
            await WriteJsonAsync(context, 502, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "免费免注册隧道服务当前都连不上(校园网常拦出站 22 端口," +
                            "部分服务已改为需注册)。可用替代:点「📥 下载连接文件」发给手机," +
                            "或配置 natapp/cpolar 后在「公网穿透」页签启动。详情: " +
                            string.Join(" | ", errors),
            });
            return true;
        }
        if (action == "start")
        {
            var cmd = JsonUtil.Trimmed(body.ContainsKey("cmd") ? body["cmd"] : null);
            var argsNode = body.ContainsKey("args") ? body["args"] : null;
            var argsText = argsNode is null ? "" : JsonUtil.Str(argsNode);
            var regexNode = body.ContainsKey("url_regex") ? body["url_regex"] : null;
            var regexText = regexNode is null ? "" : JsonUtil.Str(regexNode);
            if (cmd.Length == 0)
            {
                var cur = _config.LoadSettings();
                cmd = JsonUtil.Str(cur["tunnel_cmd"]);
                argsText = JsonUtil.Str(cur["tunnel_args"]);
                regexText = JsonUtil.Str(cur["tunnel_url_regex"]);
            }
            var result = _runtime.Tunnel.Start(cmd, TunnelManager.ParseArgs(argsText), regexText);
            if (JsonUtil.Truthy(result["ok"]))
            {
                try
                {
                    _config.SaveSettings(new JsonObject
                    {
                        ["tunnel_cmd"] = cmd,
                        ["tunnel_args"] = argsText,
                        ["tunnel_url_regex"] = regexText,
                        ["tunnel_autostart"] = true,
                    });
                }
                catch (Exception)
                {
                }
            }
            await WriteJsonAsync(context, 200, result);
            return true;
        }
        if (action == "stop")
        {
            var result = _runtime.Tunnel.Stop();
            try
            {
                _config.SaveSettings(new JsonObject { ["tunnel_autostart"] = false });
            }
            catch (Exception)
            {
            }
            await WriteJsonAsync(context, 200, result);
            return true;
        }
        await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "未知 action" });
        return true;
    }

    private async Task<bool> WebRtcOfferAsync(HttpContext context)
    {
        _runtime.Wrtc.SetPort(_runtime.BasePort);
        var result = _runtime.Wrtc.CreateOffer();
        if (JsonUtil.Truthy(result["ok"]))
        {
            var offer = JsonUtil.Str(result["offer"]);
            var offerB64 = offer[(offer.LastIndexOf('/') + 1)..];
            try
            {
                var hints = WrtcManager.PhoneIceHints(_config);
                result["offer"] = offer + "#" + WrtcManager.EncodePhoneHints(hints);
            }
            catch (Exception)
            {
                // 不带 ICE 提示时手机使用内置 STUN
            }
            result["qr_b64"] = "";
            try
            {
                result["qr_b64"] = QrPngBase64(JsonUtil.Str(result["offer"]), 3,
                    QRCodeGenerator.ECCLevel.L);
            }
            catch (Exception)
            {
                // 二维码失败仍可复制连接码
            }
            try
            {
                var topic = SignalBus.DeriveTopic(offerB64);
                var session = JsonUtil.Str(result["session"]);
                _runtime.Signal.Listen(topic, payload =>
                {
                    var answerB64 = SignalBus.ParseSignalPayload(payload);
                    if (answerB64.Length == 0) return;
                    WrtcManager.Note("收到云端自动回传的应答码,正在提交…");
                    var submitted = _runtime.Wrtc.SubmitAnswer(session, answerB64);
                    if (JsonUtil.Truthy(submitted["ok"]))
                    {
                        WrtcManager.Note("应答码已自动提交,等待直连建立…");
                    }
                    else
                    {
                        WrtcManager.Note("自动提交失败: " + JsonUtil.Str(submitted["error"]) +
                                         "(可改用摄像头扫码或手动粘贴)");
                    }
                });
                result["signal_topic"] = topic;
                result["signal_auto"] = true;
            }
            catch (Exception ex)
            {
                result["signal_auto"] = false;
                WrtcManager.Note($"云端信令启动失败({ex.Message}),请用摄像头扫码或手动粘贴应答码");
            }
        }
        await WriteJsonAsync(context, 200, result);
        return true;
    }

    private async Task<bool> WebRtcStatusAsync(HttpContext context)
    {
        var output = new JsonObject();
        foreach (var pair in _runtime.Wrtc.Status())
        {
            output[pair.Key] = pair.Value?.DeepClone();
        }
        output["cam"] = _runtime.Cam.Status();
        output["signal"] = _runtime.Signal.Status();
        await WriteJsonAsync(context, 200, output);
        return true;
    }

    private async Task<bool> WebRtcAnswerAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = context.Request.ContentLength is null or <= 0
                ? new JsonObject()
                : await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var session = JsonUtil.Str(body.ContainsKey("session") ? body["session"] : null);
        var answer = JsonUtil.Str(body.ContainsKey("answer_b64") ? body["answer_b64"] : null);
        if (session.Length == 0 || answer.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 session 或 answer_b64" });
            return true;
        }
        await WriteJsonAsync(context, 200, _runtime.Wrtc.SubmitAnswer(session, answer));
        return true;
    }

    private async Task<bool> WebRtcStopAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = context.Request.ContentLength is null or <= 0
                ? new JsonObject()
                : await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var session = JsonUtil.Str(body.ContainsKey("session") ? body["session"] : null);
        JsonObject result;
        if (session == "__all__")
        {
            result = _runtime.Wrtc.DropAll();
            _runtime.Signal.Stop();
        }
        else if (session.Length > 0)
        {
            result = _runtime.Wrtc.Drop(session);
        }
        else
        {
            result = _runtime.Wrtc.DropAll();
            _runtime.Signal.Stop();
        }
        if (!HasWaitingSession(_runtime.Wrtc.Status())) _runtime.Signal.Stop();
        await WriteJsonAsync(context, 200, result);
        return true;
    }

    private static bool HasWaitingSession(JsonObject status)
    {
        if (status["sessions"] is not JsonArray sessions) return false;
        foreach (var node in sessions)
        {
            if (node is JsonObject session && !JsonUtil.Bool(session["connected"])) return true;
        }
        return false;
    }

    private async Task<bool> WebRtcCamAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = context.Request.ContentLength is null or <= 0
                ? new JsonObject()
                : await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var action = JsonUtil.Str(body.ContainsKey("action") ? body["action"] : null);

        void OnQr(string text)
        {
            const string marker = "novelist-wrtc://v1/";
            var answerB64 = text.Contains("://")
                ? (text.Contains(marker) ? text[(text.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..] : text)
                : text;
            var sessions = new List<JsonObject>();
            if (_runtime.Wrtc.Status()["sessions"] is JsonArray items)
            {
                foreach (var node in items)
                {
                    if (node is JsonObject session && !JsonUtil.Bool(session["connected"]))
                    {
                        sessions.Add(session);
                    }
                }
            }
            if (sessions.Count == 0)
            {
                WrtcManager.Note("扫码成功,但当前没有等待连接的会话 —— 请先点「生成连接码」");
                return;
            }
            var target = JsonUtil.Str(sessions[^1]["session"]);
            var submitted = _runtime.Wrtc.SubmitAnswer(target, answerB64);
            if (JsonUtil.Truthy(submitted["ok"]))
            {
                WrtcManager.Note($"应答码已提交给会话 {target},等待直连建立…");
            }
            else
            {
                WrtcManager.Note("应答码提交失败: " + JsonUtil.Str(submitted["error"]) +
                                 "。请重新点「生成连接码」后再扫。");
            }
        }

        if (action == "start")
        {
            if (!HasWaitingSession(_runtime.Wrtc.Status()))
            {
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = "还没有等待连接的会话,请先点「生成连接码」",
                });
                return true;
            }
            await WriteJsonAsync(context, 200, _runtime.Cam.Start(OnQr));
            return true;
        }
        if (action == "stop")
        {
            await WriteJsonAsync(context, 200, _runtime.Cam.Stop());
            return true;
        }
        await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "未知 action" });
        return true;
    }

    private async Task<bool> QrAsync(HttpContext context)
    {
        var text = FirstQuery(context, "text").Trim();
        if (text.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 text" });
            return true;
        }
        try
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["qr_b64"] = QrPngBase64(text) });
        }
        catch (Exception)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["error"] = "二维码生成失败(缺 qrcode 库?)",
            });
        }
        return true;
    }

    private async Task<bool> FirewallAllowAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机",
            });
            return true;
        }
        await WriteJsonAsync(context, 200, Diagnostics.AllowFirewall(_runtime.BasePort));
        return true;
    }

    private async Task<bool> OpenDirAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            data = new JsonObject();
        }

        var name = JsonUtil.Str(data["name"]).Trim();
        var outDir = Path.GetFullPath(_files.GetOutDir());
        Directory.CreateDirectory(outDir);
        var rel = name.Replace('\\', '/').Trim('/');
        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == "..") ||
            (segments.Length > 0 && segments[0].Contains(':')))
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = false, ["error"] = "非法路径" });
            return true;
        }

        var local = rel.Replace('/', Path.DirectorySeparatorChar);
        var target = rel.Length > 0 ? Path.Combine(outDir, local) : outDir;
        if (rel.Length > 0)
        {
            var comicTarget = Path.Combine(_paths.ComicOutDir, local);
            if (Directory.Exists(comicTarget) || File.Exists(comicTarget))
            {
                target = comicTarget;
                outDir = File.Exists(comicTarget) ? Path.GetDirectoryName(comicTarget) ?? outDir : comicTarget;
            }
            else if (!File.Exists(target))
            {
                var legacyTarget = Path.Combine(_paths.DefaultOut, local);
                if (File.Exists(legacyTarget))
                {
                    target = legacyTarget;
                    outDir = Path.GetDirectoryName(legacyTarget) ?? outDir;
                }
            }
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(File.Exists(target)
                    ? new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true }
                    : new ProcessStartInfo(outDir) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(File.Exists(target)
                    ? new ProcessStartInfo("open", $"-R \"{target}\"")
                    : new ProcessStartInfo("open", $"\"{outDir}\""));
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{outDir}\""));
            }
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = false, ["error"] = ex.Message });
            return true;
        }

        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true });
        return true;
    }

    private async Task<bool> MobileDevicesAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机查看设备",
            });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["devices"] = _auth.ListDevices(),
            ["api"] = MobileAuth.ApiVersion,
        });
        return true;
    }

    private async Task<bool> MobileRevokeAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机撤销设备",
            });
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            body = new JsonObject();
        }
        if (JsonUtil.Truthy(body["all"]))
        {
            var ids = _auth.ListDevices()
                .OfType<JsonObject>()
                .Select(device => JsonUtil.Str(device["id"]))
                .ToList();
            var count = _auth.RevokeAll();
            foreach (var id in ids)
            {
                if (id.Length > 0) _mobileProgress.DropDevice(id);
            }
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["revoked"] = count });
            return true;
        }
        var deviceId = JsonUtil.Trimmed(body["device_id"]);
        if (deviceId.Length == 0) deviceId = JsonUtil.Trimmed(body["id"]);
        var ok = _auth.Revoke(deviceId);
        // 令牌都撤销了，进度也没必要留（换机重配时会读旧值，反而误导）
        if (ok && deviceId.Length > 0) _mobileProgress.DropDevice(deviceId);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该设备",
        });
        return true;
    }

    private async Task<bool> MobileCatalogAsync(HttpContext context)
    {
        var novels = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var roots = new List<string> { Path.GetFullPath(_files.GetOutDir()) };
        var legacy = Path.GetFullPath(Path.Combine(_paths.DataDir, "downloads"));
        if (!string.Equals(legacy, roots[0], StringComparison.Ordinal)) roots.Add(legacy);
        foreach (var root in roots)
        {
            string[] names;
            try
            {
                names = Directory.GetFiles(root)
                    .Select(Path.GetFileName)
                    .Where(name => name is not null)
                    .Select(name => name!)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var fn in names)
            {
                if (seen.Contains(fn)) continue;
                var low = fn.ToLowerInvariant();
                string kind;
                if (low.EndsWith(".txt")) kind = "txt";
                else if (low.EndsWith(".epub")) kind = "epub";
                else continue;
                var fp = Path.Combine(root, fn);
                long size;
                DateTime mtimeUtc;
                try
                {
                    var stat = new FileInfo(fp);
                    if (!stat.Exists) continue;
                    size = stat.Length;
                    mtimeUtc = stat.LastWriteTimeUtc;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                seen.Add(fn);
                var chapters = kind == "txt"
                    ? TxtBookReader.ParseTxt(fp).Count
                    : MobileBundle.EpubChapterCount(fp);
                // 封面版本：手机用它判断"封面是否过期"
                var cover = "";
                try
                {
                    cover = _covers.EnsureCover(fp);
                }
                catch (Exception)
                {
                    cover = "";
                }
                var coverMtime = 0L;
                if (cover.Length > 0)
                {
                    try
                    {
                        coverMtime = new DateTimeOffset(new FileInfo(cover).LastWriteTimeUtc)
                            .ToUnixTimeSeconds();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        coverMtime = 0;
                    }
                }
                novels.Add(new JsonObject
                {
                    ["id"] = "novel:" + fn,
                    ["file"] = fn,
                    ["kind"] = kind,
                    ["title"] = Path.GetFileNameWithoutExtension(fn),
                    ["size"] = size,
                    ["mtime"] = new DateTimeOffset(mtimeUtc).ToUnixTimeSeconds(),
                    ["chapters"] = chapters,
                    ["cover_mtime"] = coverMtime,
                    ["has_cover"] = cover.Length > 0,
                });
            }
        }
        var comics = new JsonArray();
        var comicRoot = Path.Combine(_paths.DefaultOut, "comic");
        string[] dirs;
        try
        {
            dirs = Directory.Exists(comicRoot)
                ? Directory.GetDirectories(comicRoot)
                    .Select(Path.GetFileName)
                    .Where(name => name is not null)
                    .Select(name => name!)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray()
                : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            dirs = Array.Empty<string>();
        }
        foreach (var name in dirs)
        {
            var dir = Path.Combine(comicRoot, name);
            string[] pdfs;
            try
            {
                pdfs = Directory.GetFiles(dir)
                    .Where(item => item.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    .Select(Path.GetFileName)
                    .Where(item => item is not null)
                    .Select(item => item!)
                    .OrderBy(item => item, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var pdf in pdfs)
            {
                var fp = Path.Combine(dir, pdf);
                long size;
                long mtime;
                try
                {
                    var stat = new FileInfo(fp);
                    size = stat.Length;
                    mtime = new DateTimeOffset(stat.LastWriteTimeUtc).ToUnixTimeSeconds();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                comics.Add(new JsonObject
                {
                    ["id"] = $"comic:{name}/{pdf}",
                    ["file"] = pdf,
                    ["title"] = name,
                    ["kind"] = "comic",
                    ["size"] = size,
                    ["mtime"] = mtime,
                    ["pages"] = PdfPageCounter.Count(fp),
                    // 漫画封面就是首页图，跟着 PDF mtime 走
                    ["cover_mtime"] = mtime,
                    ["has_cover"] = true,
                });
            }
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["novels"] = novels,
            ["comics"] = comics,
            ["generated"] = JsonUtil.NowSeconds(),
        });
        return true;
    }

    private async Task<bool> MobileBundleAsync(HttpContext context)
    {
        var kind = FirstQuery(context, "kind").Trim().ToLowerInvariant();
        if (kind.Length == 0) kind = "novel";
        // 漫画离线包（PDF 逐页出图）
        if (kind == "comic") return await ComicMobileBundleAsync(context);
        var sid = FirstQuery(context, "sid").Trim();
        if (sid.Length > 64) sid = sid[..64];
        var rules = _config.LoadSettings()["clean_rules"] as JsonArray ?? new JsonArray();
        var fname = FirstQuery(context, "file").Trim();
        if (fname.Length == 0 || fname.Contains("..") || fname.Contains('/') || fname.Contains('\\'))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法文件名" });
            return true;
        }
        var src = _files.ResolveBookFile(fname);
        if (src is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        FileInfo stat;
        try
        {
            stat = new FileInfo(src);
            if (!stat.Exists)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(src));
        var task = stem + "(离线包)";
        // 缓存键含源文件 mtime+大小与清洗规则：电脑上更新过书会自动重打
        var mtimeNs = (stat.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100;
        var keyInput =
            $"{kind}|v{MobileBundle.BundleVersion}|{Path.GetFullPath(src)}|{mtimeNs}|{stat.Length}|{rules.ToJsonString()}";
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(keyInput)))
            .ToLowerInvariant()[..24];
        var cacheDir = Path.Combine(_paths.DataDir, "mobile_bundles");
        try
        {
            Directory.CreateDirectory(cacheDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "无法创建离线包缓存目录" });
            return true;
        }
        var cache = Path.Combine(cacheDir, $"{kind}-{key}.zip");
        void Touch(long size = 0, long sent = -1, string status = "")
        {
            if (sid.Length > 0) _syncSessions.Touch(context, sid, task, size, sent, status);
        }

        string sendPath;
        string? deleteAfterSend = null;
        if (!File.Exists(cache))
        {
            Touch(status: "packing");
            var tmp = Path.Combine(cacheDir, "pack-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                // ZipFile.Open(Create) 是 CreateNew 语义：路径必须不存在
                _mobileBundle.NovelBundle(src, tmp, rules,
                    (done, total) => Touch(status: $"packing {done}/{total}"));
            }
            catch (Exception ex)
            {
                Touch(status: "failed");
                TryDelete(tmp);
                await WriteJsonAsync(context, 500, new JsonObject
                {
                    ["error"] = "打包失败: " + Truncate(ex.Message, 200),
                });
                return true;
            }
            try
            {
                File.Move(tmp, cache, overwrite: true);
                sendPath = cache;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 缓存正被别的请求占用：直接发临时文件（发送后再删）
                sendPath = tmp;
                deleteAfterSend = tmp;
            }
        }
        else
        {
            sendPath = cache;
        }
        PruneBundles(cacheDir);
        long totalBytes;
        try
        {
            totalBytes = new FileInfo(sendPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "打包失败: 离线包不可读" });
            return true;
        }
        Touch(totalBytes, -1, "downloading");
        try
        {
            await SendAttachmentAsync(context, sendPath, "application/zip", $"{stem}-离线包.zip");
            Touch(totalBytes, totalBytes, "done");
        }
        finally
        {
            if (deleteAfterSend is not null) TryDelete(sendPath);
        }
        return true;
    }

    private static void PruneBundles(string cacheDir)
    {
        try
        {
            var stale = Directory.GetFiles(cacheDir, "*.zip")
                .Select(path => (Path: path, Name: Path.GetFileName(path)))
                .Where(item => !item.Name.StartsWith("pack-", StringComparison.Ordinal))
                .Select(item => (item.Path, Mtime: new FileInfo(item.Path).LastWriteTimeUtc))
                .OrderByDescending(item => item.Mtime)
                .Skip(10)
                .ToList();
            foreach (var item in stale)
            {
                try
                {
                    File.Delete(item.Path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task<bool> MobileProgressGetAsync(HttpContext context)
    {
        var deviceId = MobileDeviceId(context);
        if (deviceId.Length == 0)
        {
            await WriteJsonAsync(context, 401, Unauthorized());
            return true;
        }
        var books = context.Request.Query["book"]
            .Where(book => !string.IsNullOrEmpty(book))
            .Select(book => book!)
            .ToList();
        var records = _mobileProgress.GetMany(deviceId, books.Count > 0 ? books : null);
        // 把共享进度也并进来：老手机不升级也能读到电脑同步过来的位置
        var shared = _progress.GetMany(books.Count > 0 ? books : null);
        foreach (var (book, node) in shared)
        {
            if (node is not JsonObject rec) continue;
            var old = records[book] as JsonObject;
            var oldTs = old is null ? 0 : JsonUtil.Int(old["ts"]);
            var updated = JsonUtil.Double(rec["updated"]);
            if (updated > oldTs * 1000.0)
            {
                var kind = JsonUtil.Str(rec["kind"]);
                if (kind.Length == 0) kind = "novel";
                records[book] = new JsonObject
                {
                    ["kind"] = kind,
                    ["title"] = JsonUtil.Str(rec["title"]),
                    ["chapter"] = JsonUtil.Str(rec["chapterTitle"]),
                    ["ch"] = JsonUtil.Int(rec["ch"]),
                    ["total"] = JsonUtil.Int(rec["total"]),
                    ["scroll"] = JsonUtil.Double(rec["scroll"]),
                    ["ts"] = (long)(updated / 1000.0),
                };
            }
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["records"] = records,
        });
        return true;
    }

    private async Task<bool> MobileProgressSaveAsync(HttpContext context)
    {
        var deviceId = MobileDeviceId(context);
        if (deviceId.Length == 0)
        {
            await WriteJsonAsync(context, 401, Unauthorized());
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var book = Truncate(JsonUtil.Trimmed(body["book"]), 200);
        if (book.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 book" });
            return true;
        }
        var entry = _mobileProgress.SaveEntry(deviceId, book, body);
        // 同一条进度也写进共享表：电脑端和新版手机都从这里接读
        _progress.Save(book, body, legacy: true);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["record"] = entry,
        });
        return true;
    }

    private async Task<bool> SyncStatusAsync(HttpContext context)
    {
        var sid = FirstQuery(context, "sid").Trim();
        var hello = FirstQuery(context, "hello").Length > 0;
        var body = _syncSessions.Status(sid, hello, context);
        if (sid.Length == 0)
        {
            // 兼容旧字段(书源仓库同步状态)，旧前端 pollSync 仍读 stage/processed/ok
            foreach (var (key, value) in _registry.State.Snapshot())
            {
                if (key == "sessions") continue;
                body[key] = value?.DeepClone();
            }
        }
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> MobileSyncPendingAsync(HttpContext context)
    {
        var body = new JsonObject { ["ok"] = true };
        foreach (var (key, value) in _mobileSync.CurrentState()) body[key] = value?.DeepClone();
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> MobileSyncLocalAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机查看",
            });
            return true;
        }
        var body = new JsonObject
        {
            ["ok"] = true,
            ["files"] = _mobileSync.ListFiles(),
        };
        foreach (var (key, value) in _mobileSync.CurrentState()) body[key] = value?.DeepClone();
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> MobileSyncRequestAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机发起同步",
            });
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            body = new JsonObject();
        }
        var state = _mobileSync.RequestSync(JsonUtil.Str(body["sid"]));
        var payload = new JsonObject { ["ok"] = true };
        foreach (var (key, value) in state) payload[key] = value?.DeepClone();
        await WriteJsonAsync(context, 200, payload);
        return true;
    }

    private async Task<bool> MobileSyncUploadAsync(HttpContext context)
    {
        if (MobileDeviceId(context).Length == 0)
        {
            await WriteJsonAsync(context, 401, Unauthorized());
            return true;
        }
        // Kestrel 默认请求体上限 30MB，大书还没读到 body 就会被 413 挡掉；与 /api/upload 一样放宽到业务上限
        var sizeFeature = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = Mobile.MobileSync.MaxUpload + 1024 * 1024;
        }
        var length = context.Request.ContentLength ?? 0;
        var name = FirstQuery(context, "name");
        try
        {
            var (saved, size) = await _mobileSync.ReceiveAsync(context.Request.Body, length, name,
                context.RequestAborted);
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["name"] = saved,
                ["size"] = size,
            });
        }
        catch (MobileSyncRejectedException ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["ok"] = false, ["error"] = ex.Message });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"接收失败: {ex.Message}",
            });
        }
        return true;
    }

    private async Task<bool> MobileSyncAckAsync(HttpContext context)
    {
        if (MobileDeviceId(context).Length == 0)
        {
            await WriteJsonAsync(context, 401, Unauthorized());
            return true;
        }
        var state = _mobileSync.Acknowledge();
        var payload = new JsonObject { ["ok"] = true };
        foreach (var (key, value) in state) payload[key] = value?.DeepClone();
        await WriteJsonAsync(context, 200, payload);
        return true;
    }

    private async Task<bool> MobileSyncImportAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机导入书库",
            });
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var name = JsonUtil.Str(body["name"]);
        try
        {
            var (saved, existed) = _mobileSync.ImportToLibrary(name);
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["name"] = saved,
                ["existed"] = existed,
            });
        }
        catch (FileNotFoundException)
        {
            await WriteJsonAsync(context, 404, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "文件已不在暂存区",
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"导入失败: {ex.Message}",
            });
        }
        return true;
    }

    private async Task<bool> MobileSyncDiscardAsync(HttpContext context)
    {
        if (!IsTrustedLocal(context))
        {
            await WriteJsonAsync(context, 403, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅限电脑本机操作",
            });
            return true;
        }
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var ok = _mobileSync.Discard(JsonUtil.Str(body["name"]));
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该文件",
        });
        return true;
    }

    private static HttpRequestMessage BuildCoverRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", CoverProxyUserAgent);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            request.Headers.TryAddWithoutValidation("Referer", uri.GetLeftPart(UriPartial.Authority) + "/");
        }
        return request;
    }

    private static async Task<(int Status, string Ctype, byte[] Data)> FetchImageAsync(
        string url, CancellationToken token)
    {
        using var first = await CoverClient.SendAsync(BuildCoverRequest(url),
            HttpCompletionOption.ResponseHeadersRead, token);
        var response = first;
        HttpResponseMessage? retry = null;
        try
        {
            if ((int)response.StatusCode == 404)
            {
                // mangadex 缩略图后缀(.256.jpg/.512.jpg)已失效，回退全尺寸原图再试
                var fixedUrl = Regex.Replace(url, @"\.\d{3}\.(?:jpg|jpeg|png)$", "",
                    RegexOptions.IgnoreCase);
                if (!Regex.IsMatch(fixedUrl, @"\.(?:jpg|jpeg|png)$", RegexOptions.IgnoreCase))
                {
                    var ext = Regex.Match(url, @"\.(?:jpg|jpeg|png)$", RegexOptions.IgnoreCase);
                    if (ext.Success) fixedUrl += ext.Value;
                }
                if (!string.Equals(fixedUrl, url, StringComparison.Ordinal))
                {
                    retry = await CoverClient.SendAsync(BuildCoverRequest(fixedUrl),
                        HttpCompletionOption.ResponseHeadersRead, token);
                    if ((int)retry.StatusCode == 200) response = retry;
                }
            }
            var status = (int)response.StatusCode;
            var data = await response.Content.ReadAsByteArrayAsync(token);
            var ctype = response.Content.Headers.ContentType?.ToString() ?? "image/jpeg";
            return (status, ctype.Split(';')[0], data);
        }
        finally
        {
            retry?.Dispose();
        }
    }

    private static string? RemoteUrlError(string url, string label)
    {
        var colon = url.IndexOf(':');
        var scheme = colon >= 0 ? url[..colon].Trim().ToLowerInvariant() : "";
        if (scheme is not ("http" or "https")) return $"{label}只支持 http/https";
        var sep = url.IndexOf("://", StringComparison.Ordinal);
        if (sep < 0) return $"{label}缺少主机名";
        var rest = url[(sep + 3)..];
        if (rest.Length == 0 || rest.StartsWith('/')) return $"{label}缺少主机名";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return $"{label}格式非法";
        var host = uri.Host;
        if (host.Length == 0) return $"{label}缺少主机名";
        if (!IsPublicHost(host))
        {
            return $"{label}指向本机或内网,已拒绝(代理接口仅允许公网地址)";
        }
        return null;
    }

    private static bool IsPublicHost(string hostname)
    {
        try
        {
            var addresses = Dns.GetHostAddresses(hostname);
            if (addresses.Length == 0) return false;
            foreach (var address in addresses)
            {
                if (!IsPublicAddress(address)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0) return false;
            if (b[0] == 10) return false;
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return false;
            if (b[0] == 127) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return false;
            if (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2) return false;
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 198 && b[1] is 18 or 19) return false;
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false;
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;
            if (b[0] >= 224) return false;
            return true;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback)) return false;
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false;
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return false;
            if (b[0] == 0xFF) return false;
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false;
            return true;
        }
        return false;
    }

    private static int QueryInt(HttpContext context, string name, int fallback = 1)
    {
        var raw = FirstQuery(context, name).Trim();
        if (raw.Length == 0) return fallback;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
    }

    private static async Task WriteBytesAsync(HttpContext context, int status, string ctype,
        byte[] data, string? cacheControl)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = ctype;
        context.Response.ContentLength = data.Length;
        if (cacheControl is not null) context.Response.Headers.CacheControl = cacheControl;
        await context.Response.Body.WriteAsync(data, context.RequestAborted);
    }

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private async Task<bool> SearchAsync(HttpContext context)
    {
        var keyword = FirstQuery(context, "q").Trim();
        var srcs = SplitSources(FirstQuery(context, "src"));
        if (keyword.Length == 0)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "缺少关键词 q" });
            return true;
        }
        _searchTasks.Prune();
        _search.Configure(_config.LoadSettings());
        try
        {
            var result = await _search.SearchAllAsync(
                keyword,
                srcs.Count > 0 ? srcs : null,
                onProgress: null,
                skipNames: null,
                cancelCheck: null,
                totalTimeout: null);
            var items = new JsonArray();
            foreach (var book in result.Books)
            {
                items.Add(new JsonObject
                {
                    ["title"] = book.Title,
                    ["author"] = book.Author,
                    ["url"] = book.Url,
                    ["source"] = book.Source,
                });
            }
            var sources = new JsonArray();
            foreach (var meta in result.Sources) sources.Add(meta.DeepClone());
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["keyword"] = keyword,
                ["results"] = items,
                ["sources"] = sources,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
        }
        return true;
    }

    private async Task<bool> SearchStartAsync(HttpContext context)
    {
        var keyword = FirstQuery(context, "q").Trim();
        var srcs = SplitSources(FirstQuery(context, "src"));
        if (keyword.Length == 0)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "缺少关键词 q" });
            return true;
        }
        var settings = _config.LoadSettings();
        _search.Configure(settings);
        var tid = _searchTasks.Start(keyword, srcs, settings);
        await WriteJsonAsync(context, 200, new JsonObject { ["task_id"] = tid });
        return true;
    }

    private async Task<bool> SearchProgressAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var body = _searchTasks.Progress(tid);
        if (body is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "任务不存在" });
            return true;
        }
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> SearchPauseAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var raw = FirstQuery(context, "pause").Trim().ToLowerInvariant();
        var pause = raw is "1" or "true" or "yes";
        var applied = _searchTasks.Pause(tid, pause);
        if (applied is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "任务不存在" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["paused"] = applied.Value });
        return true;
    }

    private async Task<bool> SearchResultAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var (found, pending, body) = _searchTasks.TakeResult(tid);
        if (!found)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "任务不存在" });
            return true;
        }
        if (pending)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["pending"] = true });
            return true;
        }
        await WriteJsonAsync(context, 200, body!);
        return true;
    }

    private static string FirstQuery(HttpContext context, string name)
    {
        return context.Request.Query[name].FirstOrDefault() ?? "";
    }

    private static List<string> SplitSources(string raw)
    {
        return raw.Split(',').Where(item => item.Length > 0).ToList();
    }

    /// <summary>_body(allow_empty=True)：空请求体视为 {}，坏 JSON / 非对象仍抛 BodyException。</summary>
    private static async Task<JsonObject> ReadBodyAllowEmptyAsync(HttpContext context)
    {
        if (context.Request.ContentLength is null or <= 0) return new JsonObject();
        using var reader = new StreamReader(context.Request.Body);
        var text = await reader.ReadToEndAsync();
        if (text.Trim().Length == 0) return new JsonObject();
        try
        {
            var node = JsonNode.Parse(text);
            return node as JsonObject ?? throw new BodyException();
        }
        catch (JsonException)
        {
            throw new BodyException();
        }
    }

    private static async Task<JsonObject> ReadBodyAsync(HttpContext context)
    {
        if (context.Request.ContentLength is null or <= 0) throw new BodyException();
        using var reader = new StreamReader(context.Request.Body);
        var text = await reader.ReadToEndAsync();
        try
        {
            var node = JsonNode.Parse(text);
            return node as JsonObject ?? throw new BodyException();
        }
        catch (JsonException)
        {
            throw new BodyException();
        }
    }

    private static async Task WriteJsonAsync(HttpContext context, int status, JsonNode payload)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(payload.ToJsonString(JsonOptions), context.RequestAborted);
    }

    private static bool IsLoopback(IPAddress? address)
    {
        if (address is null) return false;
        if (IPAddress.IsLoopback(address)) return true;
        return address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4());
    }

    private static double? ToDouble(JsonNode? node)
    {
        if (node is null) return null;
        try
        {
            return node.GetValue<double>();
        }
        catch
        {
            var text = JsonUtil.Str(node);
            return double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
        }
    }

    private static string NormalizeCdn(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0) return "";
        value = System.Text.RegularExpressions.Regex.Replace(value, "^https?://", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        value = value.Split('/', 2)[0].Split('?', 2)[0].Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(value, @"^[A-Za-z0-9.\-]+(?::\d+)?$") ? value : "";
    }

    private sealed class BodyException : Exception
    {
    }
}
