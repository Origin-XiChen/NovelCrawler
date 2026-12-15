using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Search;
using NovelCrawler.Backend.Verify;

namespace NovelCrawler.Backend.Comic;

public sealed class CopyBlockedException : Exception
{
    public CopyBlockedException(string message) : base(message)
    {
    }
}

/// <summary>
/// 漫画源适配器与统一分发，逐条对齐 novel/comic.py：
/// MangaDex / 拷贝漫画(HMAC) / dmzj·manhuadb·ccmh 手写回退 / Cimoc 规则引擎优先。
/// </summary>
public sealed class ComicService
{
    private const string MdApi = "https://api.mangadex.org";
    private const string MdCoverCdn = "https://uploads.mangadex.org/covers";
    private const string MdImgReferer = "https://mangadex.org/";
    private const string CopyDefaultApi = "https://api.copy2000.online";
    private const string CopyApiAlternate = "https://api.copy-manga.com";
    private const string CopyApiDiscoveryUrl = "https://api.copy-manga.com/api/v3/system/network2?platform=3";
    private const string CopySecret = "M2FmMDg1OTAzMTEwMzJlZmUwNjYwNTUwYTA1NjNhNTM=";
    private const string CopyQuality = "1500";
    private const string CopyImgReferer = "https://www.copymanga.fun/";
    private const string CopyGroup = "copymanga";
    // 官方风控按访问频率/客户端特征判定(约 15 次/分)，请求间隔必须放慢，且同组并发固定为 1
    private const double CopyApiInterval = 4.0;
    private const double CopySearchCacheTtl = 300;
    private const double CopyPagesCacheTtl = 900;
    private const string DmzjBase = "https://m.dmzj.com";
    private const string DmzjImgReferer = "http://images.dmzj.com/";
    private const string MdbBase = "https://www.manhuadb.com";
    private const string MdbImgReferer = "https://www.manhuadb.com";
    private const string CcmhBase = "http://m.ccmh6.com";
    private const string CcmhImgReferer = "http://m.ccmh6.com/";
    private const string CcmhUserAgent =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 12_0 like Mac OS X) AppleWebKit/604.1.38 (KHTML, like Gecko) " +
        "Version/12.0 Mobile/15A372 Safari/604.1";

    private static readonly string[] BlockedKeywords =
        { "APP", "破解", "1小時", "1小时", "小時", "小时", "正版" };

    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;
    private readonly ComicSources _sources;
    private readonly ComicHttp _http;
    private readonly CopyBlockGuard _copyGuard;
    private readonly ConcurrentDictionary<string, CimocSource> _cimocCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (double At, List<ComicSearchHit> Items)> _copySearchCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (double At, List<string> Urls)> _copyPagesCache = new(StringComparer.Ordinal);
    private readonly object _copyStateGate = new();
    private readonly string _copyDevicePath;
    private readonly string _copyApiCachePath;
    private string? _copyDeviceInfo;
    private string? _copyDevice;
    private string? _copyPseudoId;
    private string _copyApi = CopyDefaultApi;
    private bool _copyApiDiscoveryDone;

    public ComicService(BackendPaths paths, ConfigStore config, ComicSources sources, VerifyStore? verify = null)
    {
        _paths = paths;
        _config = config;
        _sources = sources;
        _http = new ComicHttp(Proxy, verify);
        _copyGuard = new CopyBlockGuard(Path.Combine(paths.DataDir, "copymanga_guard.json"));
        _copyDevicePath = Path.Combine(paths.DataDir, "copymanga_device.json");
        _copyApiCachePath = Path.Combine(paths.DataDir, "copymanga_api.json");
        LoadCopyApiCache();
    }

    public ComicHttp Http => _http;

    public JsonObject CopyCooldownStatus() => _copyGuard.Status();

    public void ClearCopyCooldown() => _copyGuard.Clear();

    private ComicResponse? CopyVerifyRetry(
        string url,
        Dictionary<string, string>? parameters)
    {
        var verify = _http.Verify;
        if (verify is null) return null;
        var saved = verify.GetCookies(url);
        if (saved is null)
        {
            verify.AddPending(url, "拷贝漫画");
            return null;
        }
        var headers = CopyHeaders();
        headers["User-Agent"] = saved.Value.Ua;
        var cookie = verify.CookieHeaderFor(url);
        if (cookie.Length > 0) headers["Cookie"] = cookie;
        try
        {
            var retried = _http.SendRaw(url, "GET", headers,
                query: parameters is { Count: > 0 } ? parameters : null,
                timeout: 25, group: CopyGroup, interval: CopyApiInterval, concurrency: 1);
            if (retried.Status is 401 or 403)
            {
                verify.Remove(url);
                verify.AddPending(url, "拷贝漫画");
                return null;
            }
            if (retried.Status < 400) verify.MarkUsedOk(url);
            return retried;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    public void InvalidateCimocCache() => _cimocCache.Clear();

    private string? Proxy()
    {
        var proxy = JsonUtil.Str(_config.LoadSettings()["proxy"]).Trim();
        return proxy.Length > 0 ? proxy : null;
    }

    private string PdfQuality()
    {
        var quality = JsonUtil.Str(_config.LoadSettings()["pdf_quality"]).Trim();
        return quality.Length > 0 ? quality : "hq";
    }

    public CimocSource Cimoc(string key)
    {
        if (_cimocCache.TryGetValue(key, out var cached)) return cached;
        JsonObject? rule = CimocRules.All.TryGetValue(key, out var builtin)
            ? (JsonObject)builtin.DeepClone()
            : _sources.FindCustomRule(key);
        if (rule is null) throw new ComicSourceException($"未知 Cimoc 源: {key}");
        var overrides = _sources.LoadBaseOverrides();
        var overrideBase = overrides[key] is JsonObject entry ? JsonUtil.Str(entry["base"]) : "";
        if (overrideBase.Length > 0 && overrideBase != JsonUtil.Str(rule["base"]))
        {
            rule["base"] = overrideBase;
        }
        var source = new CimocSource(rule, _http);
        _cimocCache[key] = source;
        return source;
    }

    public sealed record SourceInfo(string Key, string Name, bool Enabled, bool NeedsProxy);

    public SourceInfo ResolveSource(string name)
    {
        var key = string.IsNullOrEmpty(name) ? "mangadex" : name;
        var meta = ComicSources.Builtin.FirstOrDefault(item => item.Key == key);
        if (meta is not null) return new SourceInfo(meta.Key, meta.Name, meta.Enabled, false);
        var rule = _sources.FindCustomRule(key);
        if (rule is null) throw new ArgumentException($"未知漫画源: {name}");
        var ruleName = JsonUtil.Str(rule["name"]);
        if (ruleName.Length == 0) ruleName = key;
        var enabled = !rule.ContainsKey("enabled") || JsonUtil.Truthy(rule["enabled"]);
        return new SourceInfo(key, ruleName, enabled, false);
    }

    public void CheckSource(string name)
    {
        var info = ResolveSource(name);
        var states = _config.LoadSettings()["comic_sources"] as JsonObject;
        var enabled = states is not null && states.TryGetPropertyValue(info.Key, out var state)
            ? JsonUtil.Truthy(state)
            : info.Enabled;
        if (enabled) return;
        throw new ComicSourceException(
            $"漫画源《{info.Name}》已停用(可在漫画源设置中重新启用)。" +
            (info.NeedsProxy ? "请先在设置中配置 HTTP 代理。" : ""));
    }

    // ---------------- 统一分发 ----------------
    public List<ComicSearchHit> Search(string keyword, int limit = 20, string source = "mangadex")
    {
        CheckSource(source);
        if (source == "copymanga") return CopyMangaSearch(keyword, limit);
        if (source == "bunmanhua") return BunManga.Search(_http, keyword, limit);
        if (source == "haoduoman") return HaoDuoMan.Search(_http, keyword, limit);
        if (source == "tencent") return TencentComics.Search(_http, keyword, limit);
        if (source == "dongmanmanhua") return DongManManHua.Search(_http, keyword, limit);
        if (ComicSources.CimocRuleKeys.Contains(source))
        {
            try
            {
                return Cimoc(source).Search(keyword, limit);
            }
            catch (Exception)
            {
                if (source == "dmzj") return DmzjSearch(keyword, limit);
                if (source == "manhuadb") return ManhuadbSearch(keyword, limit);
                if (source == "ccmh") return CcmhSearch(keyword, limit);
                throw;
            }
        }
        if (_sources.FindCustomRule(source) is not null) return Cimoc(source).Search(keyword, limit);

        List<string> queries;
        try
        {
            queries = Fuzzy.BuildSearchQueries(keyword);
        }
        catch (Exception)
        {
            queries = new List<string> { keyword };
        }
        if (queries.Count == 0) queries = new List<string> { keyword };
        foreach (var query in queries)
        {
            var result = MdSearch(query, limit);
            if (result.Count > 0) return result;
        }
        return new List<ComicSearchHit>();
    }

    public List<ComicChapterHit> Chapters(
        string mangaId,
        string source = "mangadex",
        IReadOnlyList<string>? langs = null)
    {
        CheckSource(source);
        if (source == "copymanga") return CopyMangaChapters(mangaId);
        if (source == "bunmanhua") return BunManga.Chapters(_http, mangaId);
        if (source == "haoduoman") return HaoDuoMan.Chapters(_http, mangaId);
        if (source == "tencent") return TencentComics.Chapters(_http, mangaId);
        if (source == "dongmanmanhua") return DongManManHua.Chapters(_http, mangaId);
        if (ComicSources.CimocRuleKeys.Contains(source))
        {
            try
            {
                return Cimoc(source).Chapters(mangaId);
            }
            catch (Exception)
            {
                if (source == "dmzj") return DmzjChapters(mangaId);
                if (source == "manhuadb") return ManhuadbChapters(mangaId);
                if (source == "ccmh") return CcmhChapters(mangaId);
                throw;
            }
        }
        if (_sources.FindCustomRule(source) is not null) return Cimoc(source).Chapters(mangaId);
        return MdChapters(mangaId, langs ?? new[] { "zh", "zh-hk", "zh-cn", "en" });
    }

    public List<string> Pages(string chapterId, string source = "mangadex", string comicId = "")
    {
        CheckSource(source);
        if (source == "copymanga") return CopyMangaPages(string.IsNullOrEmpty(comicId) ? chapterId : comicId, chapterId);
        if (source == "bunmanhua") return BunManga.Pages(_http, comicId, chapterId);
        if (source == "haoduoman") return HaoDuoMan.Pages(_http, comicId, chapterId);
        if (source == "tencent") return TencentComics.Pages(_http, comicId, chapterId);
        if (source == "dongmanmanhua") return DongManManHua.Pages(_http, comicId, chapterId);
        if (ComicSources.CimocRuleKeys.Contains(source))
        {
            try
            {
                return Cimoc(source).Pages(comicId, chapterId);
            }
            catch (Exception)
            {
                if (source == "dmzj") return DmzjPages(chapterId);
                if (source == "manhuadb") return ManhuadbPages(comicId, chapterId);
                if (source == "ccmh") return CcmhPages(comicId, chapterId);
                throw;
            }
        }
        if (_sources.FindCustomRule(source) is not null) return Cimoc(source).Pages(comicId, chapterId);
        return MdPages(chapterId);
    }

    public JsonObject CheckUpdates(string comicId, string source = "mangadex", string title = "")
    {
        List<ComicChapterHit> chapters;
        try
        {
            chapters = Chapters(comicId, source);
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = FormatError(ex) };
        }
        var total = chapters.Count;
        var have = 0;
        if (title.Length > 0)
        {
            var bookDir = Path.Combine(_paths.ComicOutDir, Downloader.SafeFileName(title));
            try
            {
                if (Directory.Exists(bookDir))
                {
                    var partial = ComicProgress.ReadPartial(bookDir);
                    var meta = ComicProgress.ReadMeta(bookDir);
                    if (meta?["chapters"] is JsonArray metaChapters && metaChapters.Count > 0)
                    {
                        have = metaChapters.Count;
                    }
                    else if (partial is not null)
                    {
                        have = partial.Done;
                    }
                    else
                    {
                        have = Directory.EnumerateFileSystemEntries(bookDir)
                            .Count(file => file.ToLowerInvariant().EndsWith(".pdf", StringComparison.Ordinal));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["total"] = total,
            ["have"] = have,
            ["new"] = Math.Max(0, total - have),
        };
    }

    public JsonObject TestSource(string name, string keyword = "slime")
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = Search(keyword, 5, name);
            return new JsonObject
            {
                ["ok"] = true,
                ["ms"] = ElapsedMilliseconds(started),
                ["count"] = result.Count,
            };
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["ms"] = ElapsedMilliseconds(started),
                ["error"] = FormatError(ex),
            };
        }
    }

    public bool HasCustomCdns() => CustomCdns().Count > 0;

    /// <summary>MangaDex 官方节点图片列表（忽略自定义 CDN），下载失败兜底用。</summary>
    public List<string> MdPagesOfficial(string chapterId) => MdPagesWithBase(chapterId, useCustomCdn: false).Pages;

    public string ImgReferer(string source = "mangadex")
    {
        if (ComicSources.CimocRuleKeys.Contains(source))
        {
            try
            {
                var rule = Cimoc(source).Rule;
                return rule.ContainsKey("referer") ? JsonUtil.Str(rule["referer"]) : MdImgReferer;
            }
            catch (Exception)
            {
            }
        }
        return source switch
        {
            "mangadex" => MdImgReferer,
            "copymanga" => CopyImgReferer,
            "bunmanhua" => "https://m.baozimh.one/",
            "haoduoman" => "https://www.haoduoman.com/",
            "tencent" => "https://m.ac.qq.com/",
            "dongmanmanhua" => "https://www.dongmanmanhua.cn/",
            "dmzj" => DmzjImgReferer,
            "manhuadb" => MdbImgReferer,
            "ccmh" => CcmhImgReferer,
            _ => MdImgReferer,
        };
    }

    public static string? ImgGroup(string source) => source == "copymanga" ? "copymanga-img" : null;

    public static string FormatError(Exception ex) => $"{PyErrorName(ex)}: {ex.Message}";

    /// <summary>Python 侧 {type(exc).__name__} 的近似映射（契约比对会再抹平类型前缀）。</summary>
    public static string PyErrorName(Exception ex) => ex switch
    {
        ComicSourceException => "RuntimeError",
        ComicHttpException http when http.Status is (>= 400 and < 500) and not 429 => "HTTPError",
        ComicHttpException => "RuntimeError",
        CopyBlockedException => "CopyBlocked",
        ArgumentException => "ValueError",
        JsonException => "JSONDecodeError",
        HttpRequestException => "ConnectionError",
        TaskCanceledException => "ReadTimeout",
        OperationCanceledException => "DownloadCancelled",
        IOException => "OSError",
        _ => ex.GetType().Name,
    };

    // ---------------- MangaDex ----------------
    private List<ComicSearchHit> MdSearch(string keyword, int limit)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["title"] = keyword,
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
            ["includes[]"] = "cover_art",
        };
        var response = _http.Get($"{MdApi}/manga", query: query);
        var root = ParseJson(response.Text) as JsonObject;
        var output = new List<ComicSearchHit>();
        if (root?["data"] is not JsonArray data) return output;
        foreach (var node in data)
        {
            if (node is not JsonObject manga) continue;
            var attributes = manga["attributes"] as JsonObject ?? new JsonObject();
            var title = PickTitle(attributes["title"]);
            if (title.Length == 0) continue;
            var cover = "";
            if (manga["relationships"] is JsonArray relationships)
            {
                foreach (var relNode in relationships)
                {
                    if (relNode is not JsonObject relation ||
                        JsonUtil.Str(relation["type"]) != "cover_art")
                    {
                        continue;
                    }
                    var fileName = JsonUtil.Str((relation["attributes"] as JsonObject)?["fileName"]);
                    if (fileName.Length > 0)
                    {
                        cover = $"{MdCoverCdn}/{JsonUtil.Str(manga["id"])}/{fileName}";
                    }
                    break;
                }
            }
            var description = attributes["description"] as JsonObject;
            var desc = Truncate(Regex.Replace(JsonUtil.Str(description?["en"]), "<[^>]+>", ""), 200);
            if (desc.Length == 0 && description is not null)
            {
                desc = Truncate(JsonUtil.Str(description["zh"]), 200);
            }
            output.Add(new ComicSearchHit(
                JsonUtil.Str(manga["id"]),
                title,
                cover,
                JsonUtil.Str(attributes["originalLanguage"]),
                desc));
        }
        return output;
    }

    private List<ComicChapterHit> MdChapters(string mangaId, IReadOnlyList<string> langs)
    {
        var output = new List<ComicChapterHit>();
        var offset = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var query = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["limit"] = "500",
                ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                ["order[volume]"] = "asc",
                ["order[chapter]"] = "asc",
                ["includeExternalUrl"] = "0",
            };
            for (var i = 0; i < langs.Count; i++)
            {
                query[$"translatedLanguage[{i}]"] = langs[i];
            }
            var response = _http.Get($"{MdApi}/manga/{mangaId}/feed", query: query);
            var data = ParseJson(response.Text) as JsonObject;
            var list = data?["data"] as JsonArray ?? new JsonArray();
            foreach (var node in list)
            {
                if (node is not JsonObject chapter) continue;
                var attributes = chapter["attributes"] as JsonObject ?? new JsonObject();
                if (JsonUtil.Truthy(attributes["externalUrl"])) continue;
                if (IsZeroNumber(attributes["pages"])) continue;
                var id = JsonUtil.Str(chapter["id"]);
                if (!seen.Add(id)) continue;
                output.Add(new ComicChapterHit(
                    id,
                    JsonUtil.Str(attributes["title"]).Trim(),
                    JsonUtil.Str(attributes["volume"]).Trim(),
                    JsonUtil.Str(attributes["chapter"]).Trim(),
                    JsonUtil.Str(attributes["translatedLanguage"])));
            }
            var total = JsonUtil.Int(data?["total"], 0);
            offset += list.Count;
            if (offset >= total || list.Count == 0) break;
        }

        var priority = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["zh"] = 0,
            ["zh-hk"] = 1,
            ["zh-cn"] = 2,
            ["en"] = 3,
        };
        var best = new Dictionary<(string Volume, string Chapter), ComicChapterHit>();
        var order = new List<(string Volume, string Chapter)>();
        foreach (var chapter in output)
        {
            var key = chapter.Volume.Length > 0 || chapter.Chapter.Length > 0
                ? (chapter.Volume, chapter.Chapter)
                : ("", chapter.Id);
            var rank = priority.GetValueOrDefault(chapter.Lang, 99);
            if (!best.TryGetValue(key, out var existing))
            {
                order.Add(key);
                best[key] = chapter;
            }
            else if (rank < priority.GetValueOrDefault(existing.Lang, 99))
            {
                best[key] = chapter;
            }
        }
        return order
            .Select(key => best[key])
            .OrderBy(chapter => NumericOrSentinel(chapter.Volume))
            .ThenBy(chapter => NumericOrSentinel(chapter.Chapter))
            .ThenBy(chapter => chapter.Title, StringComparer.Ordinal)
            .ToList();
    }

    private List<string> MdPages(string chapterId) => MdPagesWithBase(chapterId).Pages;

    private (List<string> Pages, string Base) MdPagesWithBase(string chapterId, bool useCustomCdn = true)
    {
        var response = _http.Get($"{MdApi}/at-home/server/{chapterId}");
        var root = ParseJson(response.Text) as JsonObject;
        var baseUrl = JsonUtil.Str(root?["baseUrl"]);
        var chapter = root?["chapter"] as JsonObject ?? new JsonObject();
        var hash = JsonUtil.Str(chapter["hash"]);
        var files = chapter["data"] as JsonArray ?? new JsonArray();
        var cdns = useCustomCdn ? CustomCdns() : new List<string>();
        var useBase = cdns.Count > 0 ? "https://" + cdns[0] : baseUrl;
        var pages = files.Select(file => $"{useBase}/data/{hash}/{JsonUtil.Str(file)}").ToList();
        return (pages, baseUrl);
    }

    private List<string> CustomCdns()
    {
        var output = new List<string>();
        if (_config.LoadSettings()["manga_cdn_custom"] is not JsonArray items) return output;
        foreach (var item in items)
        {
            var normalized = NormalizeCdn(JsonUtil.Str(item));
            if (normalized.Length > 0 && !output.Contains(normalized)) output.Add(normalized);
        }
        return output;
    }

    private static string NormalizeCdn(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0) return "";
        text = Regex.Replace(text, "^https?://", "", RegexOptions.IgnoreCase);
        text = text.Split('/')[0].Split('?')[0].Trim();
        return Regex.IsMatch(text, @"^[A-Za-z0-9.\-]+(?::\d+)?$") ? text : "";
    }

    private static string PickTitle(JsonNode? node)
    {
        if (node is not JsonObject title) return "";
        foreach (var lang in new[] { "zh", "zh-hk", "zh-cn", "en", "ja-ro" })
        {
            var value = JsonUtil.Str(title[lang]).Trim();
            if (value.Length > 0) return value;
        }
        foreach (var (_, candidate) in title)
        {
            var value = JsonUtil.Str(candidate).Trim();
            if (value.Length > 0) return value;
        }
        return "";
    }

    // ---------------- 拷贝漫画（HMAC 签名） ----------------
    /// <summary>设备指纹持久化（与官方客户端一致，避免每次启动换设备被风控识别）。</summary>
    private void EnsureCopyDevice()
    {
        lock (_copyStateGate)
        {
            if (_copyDeviceInfo is not null && _copyDevice is not null && _copyPseudoId is not null) return;
            try
            {
                if (File.Exists(_copyDevicePath) &&
                    JsonNode.Parse(File.ReadAllText(_copyDevicePath)) is JsonObject saved)
                {
                    var info = JsonUtil.Str(saved["deviceinfo"]);
                    var device = JsonUtil.Str(saved["device"]);
                    var pseudo = JsonUtil.Str(saved["pseudoid"]);
                    if (info.Length > 0 && device.Length > 0 && pseudo.Length > 0)
                    {
                        _copyDeviceInfo = info;
                        _copyDevice = device;
                        _copyPseudoId = pseudo;
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
            var letters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            char Letter() => (char)('A' + Random.Shared.Next(26));
            char Digit() => (char)('0' + Random.Shared.Next(10));
            _copyDeviceInfo = $"{Random.Shared.Next(1000000, 10000000)}V-{Random.Shared.Next(1000, 10000)}";
            _copyDevice =
                $"{Letter()}{Letter()}{Digit()}{Letter()}.{Digit()}{Digit()}{Digit()}{Digit()}{Digit()}{Digit()}." +
                $"{Digit()}{Digit()}{Digit()}";
            _copyPseudoId = new string(Enumerable.Range(0, 16)
                .Select(_ => letters[Random.Shared.Next(letters.Length)]).ToArray());
            try
            {
                JsonFiles.Write(_copyDevicePath, new JsonObject
                {
                    ["deviceinfo"] = _copyDeviceInfo,
                    ["device"] = _copyDevice,
                    ["pseudoid"] = _copyPseudoId,
                }, indented: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static double CopyNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private void LoadCopyApiCache()
    {
        try
        {
            if (!File.Exists(_copyApiCachePath)) return;
            if (JsonNode.Parse(File.ReadAllText(_copyApiCachePath)) is not JsonObject data) return;
            var api = JsonUtil.Str(data["api"]).Trim().TrimEnd('/');
            var ts = JsonUtil.Double(data["ts"]);
            if (api.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                CopyNow() - ts < 43200)
            {
                _copyApi = api;
                _copyApiDiscoveryDone = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
    }

    private void SaveCopyApiCache(string api)
    {
        try
        {
            JsonFiles.Write(_copyApiCachePath, new JsonObject
            {
                ["api"] = api,
                ["ts"] = CopyNow(),
            }, indented: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>后台查询官方当前 API 域名(api.copy202601.com 等)，探活后缓存供后续使用；不阻塞当前请求。</summary>
    private void KickCopyApiDiscovery()
    {
        if (_copyApiDiscoveryDone) return;
        _copyApiDiscoveryDone = true;
        _ = Task.Run(() =>
        {
            try
            {
                DiscoverCopyApiCore();
            }
            catch (Exception)
            {
                SaveCopyApiCache(_copyApi);
            }
        });
    }

    private void DiscoverCopyApiCore()
    {
        try
        {
            var headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["User-Agent"] = "COPY/3.0.6",
                ["Accept"] = "application/json",
                ["source"] = "copyApp",
                ["version"] = "3.0.6",
                ["platform"] = "3",
            };
            var response = _http.SendRaw(CopyApiDiscoveryUrl, "GET", headers, null, null,
                timeout: 4, group: "copymanga-discovery", interval: 0.1, concurrency: 1);
            if (response.Status != 200)
            {
                SaveCopyApiCache(_copyApi);
                return;
            }
            var node = JsonNode.Parse(response.Text);
            var apiList = (node?["results"] as JsonObject)?["api"] as JsonArray;
            foreach (var item in apiList ?? new JsonArray())
            {
                var host = item is JsonArray pair && pair.Count > 0
                    ? JsonUtil.Str(pair[0]).Trim()
                    : JsonUtil.Str(item).Trim();
                if (host.Length == 0) continue;
                var baseUrl = host.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? host.TrimEnd('/')
                    : "https://" + host.TrimEnd('/');
                if (!baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(baseUrl, _copyApi, StringComparison.OrdinalIgnoreCase))
                {
                    SaveCopyApiCache(baseUrl);
                    return;
                }
                try
                {
                    var probe = _http.SendRaw(baseUrl + "/api/v3/system/network2?platform=3", "GET",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["User-Agent"] = "COPY/3.0.6",
                            ["Accept"] = "application/json",
                        }, null, null, timeout: 3, group: "copymanga-discovery", interval: 0.1, concurrency: 1);
                    if (probe.Status == 200)
                    {
                        _copyApi = baseUrl;
                        SaveCopyApiCache(baseUrl);
                        return;
                    }
                }
                catch (Exception ex) when (ex is ComicHttpException or HttpRequestException or TaskCanceledException or IOException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is ComicHttpException or HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
        }
        SaveCopyApiCache(_copyApi);
    }

    private List<string> CopyApiCandidates()
    {
        var list = new List<string>();
        void Add(string url)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !list.Contains(url, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(url);
            }
        }
        Add(_copyApi);
        Add(CopyDefaultApi);
        Add(CopyApiAlternate);
        return list;
    }

    private Dictionary<string, string> CopyHeaders()
    {
        EnsureCopyDevice();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var secret = Convert.FromBase64String(CopySecret);
        var signature = Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(timestamp)))
            .ToLowerInvariant();
        var now = DateTime.Now;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["User-Agent"] = "COPY/3.0.6",
            ["source"] = "copyApp",
            ["deviceinfo"] = _copyDeviceInfo!,
            ["dt"] = $"{now.Year}.{now.Month:00}.{now.Day:00}",
            ["platform"] = "3",
            ["referer"] = "com.copymanga.app-3.0.6",
            ["version"] = "3.0.6",
            ["device"] = _copyDevice!,
            ["pseudoid"] = _copyPseudoId!,
            ["Accept"] = "application/json",
            ["region"] = "0",
            ["authorization"] = "Token",
            ["umstring"] = "b4c89ca4104ea9a97750314d791520ac",
            ["x-auth-timestamp"] = timestamp,
            ["x-auth-signature"] = signature,
        };
    }

    private JsonNode? CopyGet(string path, Dictionary<string, string>? parameters = null, int retries = 4)
    {
        KickCopyApiDiscovery();
        var hosts = CopyApiCandidates();
        var host = hosts.Count > 0 ? hosts[0] : CopyDefaultApi;
        var url = host + path;
        Exception? last = null;
        for (var i = 0; i <= retries; i++)
        {
            url = host + path;
            try
            {
                _copyGuard.EnsureAvailable();
                var response = _http.SendRaw(url, "GET", CopyHeaders(),
                    query: parameters is { Count: > 0 } ? parameters : null,
                    timeout: 25, group: CopyGroup, interval: CopyApiInterval, concurrency: 1);
                if (response.Status is 401 or 403)
                {
                    var retried = CopyVerifyRetry(url, parameters);
                    if (retried is not null) response = retried;
                }
                if (response.Status == 210)
                {
                    var raw = response.Text;
                    var bodyMessage = "";
                    try
                    {
                        bodyMessage = JsonUtil.Str((ParseJson(raw) as JsonObject)?["message"]);
                    }
                    catch (JsonException)
                    {
                    }
                    var blob = Truncate(bodyMessage + raw, 500);
                    var wait = 60;
                    var waitMatch = Regex.Match(raw, @"(\d+)\s*seconds");
                    if (waitMatch.Success)
                    {
                        wait = int.Parse(waitMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                    }
                    if (BlockedKeywords.Any(blob.Contains))
                    {
                        var message = bodyMessage.Trim();
                        if (message.Length == 0) message = blob.Trim();
                        // 站点明确风控封禁(约 1 小时)：持久冷却并立即停止重试，避免继续触网加重封禁
                        _copyGuard.MarkBlocked(CopyBlockGuard.DefaultCooldownSeconds, message);
                        ComicHttp.Penalize(url, CopyGroup, 1, 30.0);
                        var guardStatus = _copyGuard.Status();
                        throw new CopyBlockedException(
                            _copyGuard.BuildBlockedMessage(JsonUtil.Int(guardStatus["remaining_minutes"]), message));
                    }
                    // 非封禁类 210(访问过频/限流)：同样进入短暂冷却，不再连续重试
                    var throttleSeconds = Math.Clamp(wait + 5, 45, 900);
                    var reason = bodyMessage.Trim();
                    if (reason.Length == 0) reason = "访问过频(210)";
                    _copyGuard.MarkBlocked(throttleSeconds, reason);
                    ComicHttp.Penalize(url, CopyGroup, 1, throttleSeconds);
                    var status = _copyGuard.Status();
                    throw new CopyBlockedException(
                        _copyGuard.BuildBlockedMessage(JsonUtil.Int(status["remaining_minutes"]), reason));
                }
                if (response.Status >= 500)
                {
                    last = new ComicSourceException($"拷贝漫画 HTTP {response.Status}");
                    host = hosts[(i + 1) % hosts.Count];
                    if (i < retries) Thread.Sleep(TimeSpan.FromSeconds(1.5 * (i + 1)));
                    continue;
                }
                if (response.Status >= 400)
                {
                    if (response.Status is 401 or 403)
                    {
                        ComicHttp.Penalize(url, CopyGroup, 1, 5.0);
                        last = new ComicHttpException($"HTTP {response.Status}: {url}", response.Status);
                        break;
                    }
                    last = new ComicHttpException($"HTTP {response.Status}: {url}", response.Status);
                    if (i < retries) Thread.Sleep(TimeSpan.FromSeconds(1.5 * (i + 1)));
                    continue;
                }
                if (!string.Equals(host, _copyApi, StringComparison.OrdinalIgnoreCase))
                {
                    _copyApi = host;
                    SaveCopyApiCache(host);
                }
                return ParseJson(response.Text);
            }
            catch (CopyBlockedException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                           or JsonException)
            {
                last = ex;
                host = hosts[(i + 1) % hosts.Count];
                if (i < retries) Thread.Sleep(TimeSpan.FromSeconds(1.5 * (i + 1)));
            }
        }
        throw last ?? new ComicSourceException("拷贝漫画请求失败");
    }

    private List<ComicSearchHit> CopyMangaSearch(string keyword, int limit)
    {
        var cacheKey = $"{keyword}\u0001{limit}";
        if (_copySearchCache.TryGetValue(cacheKey, out var cached) &&
            CopyNow() - cached.At < CopySearchCacheTtl)
        {
            return cached.Items.ToList();
        }
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
            ["offset"] = "0",
            ["q"] = keyword,
            ["q_type"] = "",
        };
        var data = CopyGet("/api/v3/search/comic", parameters) as JsonObject;
        var output = new List<ComicSearchHit>();
        if ((data?["results"] as JsonObject)?["list"] is not JsonArray list) return output;
        foreach (var node in list)
        {
            if (node is not JsonObject comic) continue;
            if (comic["comic"] is JsonObject inner) comic = inner;
            var authors = comic["author"] as JsonArray;
            var desc = authors is { Count: > 0 } && authors[0] is JsonObject author
                ? JsonUtil.Str(author["name"])
                : "";
            output.Add(new ComicSearchHit(
                JsonUtil.Str(comic["path_word"]),
                JsonUtil.Str(comic["name"]),
                JsonUtil.Str(comic["cover"]),
                "zh",
                desc));
        }
        if (output.Count > 0)
        {
            if (_copySearchCache.Count > 200) _copySearchCache.Clear();
            _copySearchCache[cacheKey] = (CopyNow(), output);
        }
        return output;
    }

    private List<ComicChapterHit> CopyMangaChapters(string comicId)
    {
        var data = CopyGet($"/api/v3/comic2/{comicId}",
            new Dictionary<string, string> { ["in_mainland"] = "true", ["platform"] = "3" }) as JsonObject;
        var output = new List<ComicChapterHit>();
        if ((data?["results"] as JsonObject)?["groups"] is not JsonObject groups) return output;
        foreach (var (_, groupNode) in groups)
        {
            var path = groupNode is JsonObject group ? JsonUtil.Str(group["path_word"]) : "";
            if (path.Length == 0) continue;
            var offset = 0;
            while (true)
            {
                var page = CopyGet($"/api/v3/comic/{comicId}/group/{path}/chapters",
                    new Dictionary<string, string>
                    {
                        ["limit"] = "100",
                        ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                    }) as JsonObject;
                var results = page?["results"] as JsonObject;
                var list = results?["list"] as JsonArray ?? new JsonArray();
                foreach (var node in list)
                {
                    if (node is not JsonObject chapter) continue;
                    var order = chapter["order"];
                    var orderText = order is not null && JsonUtil.Truthy(order) ? JsonUtil.Str(order) : "";
                    output.Add(new ComicChapterHit(
                        JsonUtil.Str(chapter["uuid"]),
                        JsonUtil.Str(chapter["name"]),
                        "",
                        orderText,
                        "zh"));
                }
                var total = JsonUtil.Int(results?["total"], 0);
                offset += list.Count;
                if (offset >= total || list.Count == 0) break;
            }
        }
        return output.OrderBy(chapter => NumericOrSentinel(chapter.Chapter)).ToList();
    }

    private List<string> CopyMangaPages(string comicId, string epId)
    {
        var cacheKey = $"{comicId}\u0001{epId}";
        if (_copyPagesCache.TryGetValue(cacheKey, out var cached) &&
            CopyNow() - cached.At < CopyPagesCacheTtl)
        {
            return cached.Urls.ToList();
        }
        var data = CopyGet($"/api/v3/comic/{comicId}/chapter2/{epId}",
            new Dictionary<string, string> { ["in_mainland"] = "true" }) as JsonObject;
        var chapter = (data?["results"] as JsonObject)?["chapter"] as JsonObject ?? new JsonObject();
        var contents = chapter["contents"] as JsonArray ?? new JsonArray();
        var words = chapter["words"] as JsonArray ?? new JsonArray();
        var urls = contents.Select(node => node is JsonObject item ? JsonUtil.Str(item["url"]) : "").ToList();
        var highQuality = urls
            .Select(url => Regex.Replace(url, "([./])c\\d+x\\.[a-zA-Z]+$", "$1c" + CopyQuality + "x.webp"))
            .ToList();
        var count = highQuality.Count;
        if (count == 0) return new List<string>();

        var validWords = new List<int>();
        foreach (var node in words)
        {
            if (node is JsonValue value && TryGetInt(value, out var word) && word >= 0 && word < count)
            {
                validWords.Add(word);
            }
        }
        var isPermutation = validWords.Count == count && validWords.Distinct().Count() == count;
        List<string> ordered;
        if (isPermutation)
        {
            var images = new string[count];
            for (var i = 0; i < count; i++)
            {
                if (i < words.Count && words[i] is JsonValue value && TryGetInt(value, out var word) &&
                    word >= 0 && word < count)
                {
                    images[word] = highQuality[i];
                }
            }
            ordered = images.Where(image => image.Length > 0).ToList();
        }
        else
        {
            ordered = highQuality.Where(image => image.Length > 0).ToList();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = ordered.Where(image => image.Length > 0 && seen.Add(image)).ToList();
        if (result.Count > 0)
        {
            if (_copyPagesCache.Count > 100) _copyPagesCache.Clear();
            _copyPagesCache[cacheKey] = (CopyNow(), result);
        }
        return result;
    }

    // ---------------- 动漫之家（手写回退） ----------------
    private List<ComicSearchHit> DmzjSearch(string keyword, int limit)
    {
        var url = $"{DmzjBase}/search/{Uri.EscapeDataString(keyword)}.html";
        var response = _http.Get(url, timeout: 20);
        if (response.Status != 200) throw new ComicSourceException($"动漫之家搜索失败 HTTP {response.Status}");
        var match = Regex.Match(response.Text, @"var\s+serchArry=(\[.*?\])", RegexOptions.Singleline);
        if (!match.Success) return new List<ComicSearchHit>();
        if (!TryParse(match.Groups[1].Value, out var parsed) || parsed is not JsonArray array)
        {
            return new List<ComicSearchHit>();
        }
        var output = new List<ComicSearchHit>();
        foreach (var node in array.Take(Math.Max(0, limit)))
        {
            if (node is not JsonObject item) continue;
            var cid = StrOrEmpty(item["comic_py"]);
            if (cid.Length == 0) continue;
            var cover = StrOrEmpty(item["cover"]);
            if (cover.Length > 0 && !cover.StartsWith("http", StringComparison.Ordinal))
            {
                cover = "https://images.dmzj.com/" + cover;
            }
            var title = StrOrEmpty(item["name"]);
            if (title.Length == 0) title = cid;
            output.Add(new ComicSearchHit(cid, title, cover, "zh", StrOrEmpty(item["authors"])));
        }
        return output;
    }

    private List<ComicChapterHit> DmzjChapters(string comicId)
    {
        var response = _http.Get($"{DmzjBase}/info/{comicId}.html", timeout: 20);
        if (response.Status != 200) throw new ComicSourceException($"动漫之家目录失败 HTTP {response.Status}");
        var match = Regex.Match(response.Text, @"initIntroData\((.*)\);", RegexOptions.Singleline);
        if (!match.Success) return new List<ComicChapterHit>();
        if (!TryParse(match.Groups[1].Value, out var parsed) || parsed is not JsonArray groups)
        {
            return new List<ComicChapterHit>();
        }
        var output = new List<ComicChapterHit>();
        foreach (var groupNode in groups)
        {
            if (groupNode is not JsonObject group) continue;
            var tag = StrOrEmpty(group["title"]);
            if (group["data"] is not JsonArray chapters) continue;
            foreach (var chapterNode in chapters)
            {
                if (chapterNode is not JsonObject chapter) continue;
                var chapterId = StrOrEmpty(chapter["id"]);
                var cid = StrOrEmpty(chapter["comic_id"]);
                if (cid.Length == 0) cid = comicId;
                var name = StrOrEmpty(chapter["chapter_name"]);
                output.Add(new ComicChapterHit(
                    $"{cid}/{chapterId}",
                    $"{tag} {name}".Trim(),
                    tag,
                    name,
                    "zh"));
            }
        }
        return output;
    }

    private List<string> DmzjPages(string epId)
    {
        var response = _http.Get($"{DmzjBase}/view/{epId}.html", timeout: 25);
        if (response.Status != 200) throw new ComicSourceException($"动漫之家图片列表失败 HTTP {response.Status}");
        var match = Regex.Match(response.Text, "\"page_url\":(\\[.*?\\]),", RegexOptions.Singleline);
        if (!match.Success) return new List<string>();
        if (!TryParse(match.Groups[1].Value, out var parsed) || parsed is not JsonArray array)
        {
            return new List<string>();
        }
        var output = new List<string>();
        foreach (var node in array)
        {
            var url = JsonPathLite.PyStr(node);
            if (url.StartsWith("http", StringComparison.Ordinal)) output.Add(url);
        }
        return output;
    }

    // ---------------- 漫画DB（手写回退） ----------------
    private sealed record HtmlLink(string Href, string Title, string Img, string Text);

    private List<ComicSearchHit> ManhuadbSearch(string keyword, int limit)
    {
        var url = $"{MdbBase}/search?q={Uri.EscapeDataString(keyword)}";
        var response = _http.Get(url, timeout: 20);
        if (response.Status != 200) throw new ComicSourceException($"漫画DB搜索失败 HTTP {response.Status}");
        var output = new List<ComicSearchHit>();
        foreach (var link in HtmlListLinks(response.Text, "class=\"[^\"]*d-block"))
        {
            var parts = SplitPath(link.Href);
            if (parts.Count < 2) continue;
            var cid = parts[1];
            var title = link.Title;
            if (title.Length == 0) title = link.Text;
            if (title.Length == 0) title = cid;
            output.Add(new ComicSearchHit(cid, title, link.Img, "zh", ""));
            if (output.Count >= limit) break;
        }
        return output;
    }

    private List<ComicChapterHit> ManhuadbChapters(string comicId)
    {
        var response = _http.Get($"{MdbBase}/manhua/{comicId}", timeout: 20);
        if (response.Status != 200) throw new ComicSourceException($"漫画DB目录失败 HTTP {response.Status}");
        var output = new List<ComicChapterHit>();
        foreach (var link in HtmlListLinks(response.Text, "#comic-book-list|class=\"[^\"]*list"))
        {
            var parts = SplitPath(link.Href);
            if (parts.Count < 3) continue;
            var path = parts[2].Replace(".html", "");
            var title = link.Title;
            if (title.Length == 0) title = link.Text;
            if (title.Length == 0) title = path;
            var chapter = link.Text.Length > 0 ? link.Text : path;
            output.Add(new ComicChapterHit(path, title, "", chapter, "zh"));
        }
        return output;
    }

    private List<string> ManhuadbPages(string comicId, string epId)
    {
        var response = _http.Get($"{MdbBase}/manhua/{comicId}/{epId}.html", timeout: 25);
        if (response.Status != 200) throw new ComicSourceException($"漫画DB图片列表失败 HTTP {response.Status}");
        var html = response.Text;
        var host = Regex.Match(html, "data-host=\"(.*?)\"");
        var imgData = Regex.Match(html, "var img_data = '(.*?)';", RegexOptions.Singleline);
        if (!host.Success || !imgData.Success) return new List<string>();
        JsonNode? array;
        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(imgData.Groups[1].Value));
            array = JsonNode.Parse(json);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return new List<string>();
        }
        var pre = Regex.Match(html, "data-img_pre=\"(.*?)\"");
        var preText = pre.Success ? pre.Groups[1].Value : "";
        var output = new List<string>();
        if (array is not JsonArray items) return output;
        foreach (var node in items)
        {
            if (node is not JsonObject item) continue;
            if (!item.TryGetPropertyValue("img", out var img) || !JsonUtil.Truthy(img)) continue;
            output.Add(host.Groups[1].Value + preText + JsonPathLite.PyStr(img));
        }
        return output;
    }

    // ---------------- CC漫画（手写回退） ----------------
    private ComicResponse CcmhGet(string url, int timeout)
    {
        return _http.Get(url, headers: new Dictionary<string, string> { ["User-Agent"] = CcmhUserAgent },
            timeout: timeout);
    }

    private List<ComicSearchHit> CcmhSearch(string keyword, int limit)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["User-Agent"] = CcmhUserAgent,
            ["Referer"] = $"{CcmhBase}/Search",
            ["Origin"] = CcmhBase,
            ["Content-Type"] = "application/x-www-form-urlencoded",
        };
        var response = _http.Get($"{CcmhBase}/Search", "POST", headers,
            new Dictionary<string, string> { ["Key"] = keyword }, timeout: 20);
        if (response.Status != 200) throw new ComicSourceException($"CC漫画搜索失败 HTTP {response.Status}");
        var output = new List<ComicSearchHit>();
        foreach (var link in HtmlListLinks(response.Text, "class=\"[^\"]*list"))
        {
            var parts = SplitPath(link.Href);
            if (parts.Count < 2) continue;
            var cid = parts[1];
            string title;
            if (link.Text.Length > 0)
            {
                title = link.Title.Length > 0
                    ? link.Title
                    : link.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            }
            else
            {
                title = cid;
            }
            output.Add(new ComicSearchHit(cid, title, link.Img, "zh", ""));
            if (output.Count >= limit) break;
        }
        return output;
    }

    private List<ComicChapterHit> CcmhChapters(string comicId)
    {
        var response = CcmhGet($"{CcmhBase}/manhua/{comicId}", 20);
        if (response.Status != 200) throw new ComicSourceException($"CC漫画目录失败 HTTP {response.Status}");
        var output = new List<ComicChapterHit>();
        foreach (var link in HtmlListLinks(response.Text, "class=\"[^\"]*list"))
        {
            var parts = SplitPath(link.Href);
            if (parts.Count < 3) continue;
            var path = parts[2].Replace(".html", "");
            var title = link.Title;
            if (title.Length == 0) title = link.Text;
            if (title.Length == 0) title = path;
            var chapter = link.Text.Length > 0 ? link.Text : path;
            output.Add(new ComicChapterHit(path, title, "", chapter, "zh"));
        }
        output.Reverse();
        return output;
    }

    private List<string> CcmhPages(string comicId, string epId)
    {
        var baseUrl = $"{CcmhBase}/manhua/{comicId}/{epId}.html";
        var first = CcmhGet(baseUrl, 25);
        if (first.Status != 200) throw new ComicSourceException($"CC漫画图片列表失败 HTTP {first.Status}");

        var pageCount = 1;
        foreach (Match match in Regex.Matches(first.Text, "<a href=\"\\?p=(\\d+)\">\\d+</a>"))
        {
            var number = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            pageCount = Math.Max(pageCount, number);
        }
        pageCount = Math.Min(pageCount, 120);

        var urls = new List<string>();
        var missing = new List<int>();
        var primary = new Regex(
            "<div class=\"img[^\"]*\"[^>]*>\\s*<img[^>]*\\b(?:src|data-src)\\s*=\\s*[\"']([^\"']+)[\"']",
            RegexOptions.IgnoreCase);
        var fallback = new Regex("<img[^>]*\\b(?:src|data-src)\\s*=\\s*[\"']([^\"']+)[\"']",
            RegexOptions.IgnoreCase);
        for (var page = 1; page <= pageCount; page++)
        {
            string? html;
            if (page == 1)
            {
                html = first.Text;
            }
            else
            {
                html = null;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        var response = CcmhGet($"{baseUrl}?p={page}", 25);
                        if (response.Status == 200)
                        {
                            html = response.Text;
                            break;
                        }
                    }
                    catch (Exception)
                    {
                    }
                    Thread.Sleep(TimeSpan.FromSeconds(1.5 * (attempt + 1)));
                }
                if (html is null)
                {
                    missing.Add(page);
                    continue;
                }
            }
            var match = primary.Match(html);
            if (!match.Success) match = fallback.Match(html);
            if (!match.Success) continue;
            var url = match.Groups[1].Value;
            if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
            urls.Add(url);
        }
        if (missing.Count > 0)
        {
            throw new ComicSourceException(
                $"CC漫画分页拉取失败 {missing.Count} 页: [{string.Join(", ", missing.Take(10))}]");
        }
        return urls;
    }

    // ---------------- 工具 ----------------
    private static List<HtmlLink> HtmlListLinks(string html, string selector)
    {
        var output = new List<HtmlLink>();
        foreach (Match match in Regex.Matches(html, "<a\\s+([^>]*)>(.*?)</a>",
                     RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var attributes = match.Groups[1].Value;
            var inner = match.Groups[2].Value;
            if (selector.Length > 0 && !Regex.IsMatch(attributes, selector)) continue;
            string Attribute(string name)
            {
                var found = Regex.Match(attributes, name + "\\s*=\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase);
                return found.Success ? found.Groups[1].Value : "";
            }
            var img = Regex.Match(inner, "<img[^>]*\\b(?:data-original|src|data-src)\\s*=\\s*[\"']([^\"']+)[\"']",
                RegexOptions.IgnoreCase);
            var text = Regex.Replace(inner, "<[^>]+>", " ").Trim();
            output.Add(new HtmlLink(Attribute("href"), Attribute("title"),
                img.Success ? img.Groups[1].Value : "", text));
        }
        return output;
    }

    private static List<string> SplitPath(string href) =>
        href.Split('/').Where(part => part.Length > 0).ToList();

    private static string StrOrEmpty(JsonNode? node) => JsonUtil.Truthy(node) ? JsonUtil.Str(node) : "";

    private static bool TryGetInt(JsonValue value, out int number)
    {
        if (value.TryGetValue<int>(out number)) return true;
        if (value.TryGetValue<long>(out var wide) && wide is >= int.MinValue and <= int.MaxValue)
        {
            number = (int)wide;
            return true;
        }
        number = 0;
        return false;
    }

    private static bool IsZeroNumber(JsonNode? node)
    {
        if (node is not JsonValue value) return false;
        if (value.TryGetValue<int>(out var number)) return number == 0;
        if (value.TryGetValue<long>(out var wide)) return wide == 0;
        if (value.TryGetValue<double>(out var real)) return real == 0;
        return false;
    }

    private static JsonNode? ParseJson(string text) => JsonNode.Parse(text);

    private static bool TryParse(string text, out JsonNode? node)
    {
        try
        {
            node = JsonNode.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            node = null;
            return false;
        }
    }

    private static double NumericOrSentinel(string value)
    {
        if (!Regex.IsMatch(value, @"^\d+(\.\d+)?$")) return 1e9;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 1e9;
    }

    private static string Truncate(string text, int limit) => text.Length > limit ? text[..limit] : text;

    private static long ElapsedMilliseconds(long started) =>
        (long)((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
}