using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Search;

namespace NovelCrawler.Backend.Sources;

/// <summary>书源仓库同步/修正任务的进度状态（对应 gui_server 的 _sync_state）。</summary>
public sealed class SourceSyncState
{
    private readonly object _gate = new();
    private bool _running;
    private string _stage = "";
    private int _processed;
    private int _ok;
    private int _candidates;
    private double _t0 = Now();
    private string _error = "";
    private string _message = "";
    private string _subName = "";

    public bool Running
    {
        get
        {
            lock (_gate) return _running;
        }
    }

    public int OkCount
    {
        get
        {
            lock (_gate) return _ok;
        }
    }

    public int CandidateCount
    {
        get
        {
            lock (_gate) return _candidates;
        }
    }

    public void Reset(string stage, string subName = "")
    {
        lock (_gate)
        {
            _running = true;
            _stage = stage;
            _processed = 0;
            _ok = 0;
            _candidates = 0;
            _error = "";
            _message = "";
            _subName = subName;
            _t0 = Now();
        }
    }

    public void Update(string? stage = null, int? processed = null, int? ok = null,
        int? candidates = null, string? error = null, string? message = null, bool? running = null)
    {
        lock (_gate)
        {
            if (stage is not null) _stage = stage;
            if (processed is not null) _processed = processed.Value;
            if (ok is not null) _ok = ok.Value;
            if (candidates is not null) _candidates = candidates.Value;
            if (error is not null) _error = error;
            if (message is not null) _message = message;
            if (running is not null) _running = running.Value;
        }
    }

    public JsonObject Snapshot()
    {
        lock (_gate)
        {
            return new JsonObject
            {
                ["running"] = _running,
                ["stage"] = _stage,
                ["processed"] = _processed,
                ["ok"] = _ok,
                ["candidates"] = _candidates,
                ["elapsed"] = (int)(Now() - _t0),
                ["error"] = _error,
                ["message"] = _message,
                ["sub_name"] = _subName,
            };
        }
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}

/// <summary>book_from_url 用的轻量条目（legado full.json 一行）。</summary>
public sealed class RepoSource
{
    public string Name { get; init; } = "";
    public string Base { get; init; } = "";
    public string SearchUrl { get; init; } = "";
    public bool Enabled { get; init; } = true;
}

public sealed class ProbeItem
{
    public string Name { get; init; } = "";
    public string Base { get; init; } = "";
    public string SearchUrl { get; init; } = "";
    public bool Ok { get; set; }
    public string BookPattern { get; set; } = "";
    public string Title { get; set; } = "";
    public int Ms { get; set; }
}

/// <summary>
/// 书源仓库同步器，对齐 novel/source_registry.py：
/// 订阅管理 → GitHub/jsdelivr 解析 → 拉取 → 探测 → 深验证 → 候选池 → 搜索接口二次修正。
/// </summary>
public sealed class SourceRegistry
{
    public const string RepoUrl = "https://cdn.jsdelivr.net/gh/tickmao/Novel@master/sources/legado/main/full.json";

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36";

    private static readonly string[] RepoFileCandidates =
    {
        "sources/legado/main/full.json", "sources/legado/full.json", "shuyuan.json", "full.json",
        "sources/shuyuan.json", "legado/bookSource.json", "bookSource.json",
    };

    private static readonly string[] BookPatterns =
    {
        @"/book/\d+/", @"/book_\d+/", @"/\d+_\d+/", @"/xiaoshuo/\d+/", @"/b/\d+/",
    };

    private static readonly string[] ChapterPatterns =
    {
        @"/book/\d+/\d+\.html", @"/book_\d+/\d+\.html", @"/\d+_\d+/\d+\.html",
        @"/xiaoshuo/\d+/\d+\.html", @"/b/\d+/\d+\.html",
    };

    private static readonly string[] RankKeys =
    {
        "legado/main/full", "full.json", "shuyuan", "booksource", "legado/", "sources/",
    };

    private static readonly JsonArray SearchVariants = (JsonArray)JsonNode.Parse("""
        [
          {"method":"POST","path":"/s.php","param":"s","extra":{"type":"articlename"}},
          {"method":"POST","path":"/s.php","param":"s"},
          {"method":"GET","path":"/s.php","param":"s"},
          {"method":"GET","path":"/modules/article/search.php","param":"searchkey"},
          {"method":"GET","path":"/modules/article/search.php","param":"q"},
          {"method":"POST","path":"/modules/article/search.php","param":"searchkey"},
          {"method":"GET","path":"/search.html","param":"s"},
          {"method":"GET","path":"/search.html","param":"key"},
          {"method":"GET","path":"/search.html","param":"keyword"},
          {"method":"GET","path":"/search.php","param":"keyword"},
          {"method":"GET","path":"/search.php","param":"q"},
          {"method":"POST","path":"/search.php","param":"searchkey"},
          {"method":"POST","path":"/search.php","param":"keyword"},
          {"method":"GET","path":"/so.php","param":"keyword"},
          {"method":"GET","path":"/search","param":"q"},
          {"method":"GET","path":"/search/","param":"keywords"},
          {"method":"GET","path":"/search/","param":"keyword"},
          {"method":"POST","path":"/e/search/index.php","param":"keyboard",
            "extra":{"tbname":"bookname","show":"title,writer","tempid":"1"}}
        ]
        """)!;

    private const string SearchTestQ = "斗破";

    private static readonly Regex TitleRe = new("<title>([^<]{0,40})</title>", RegexOptions.IgnoreCase);
    private static readonly Regex GitHubRepoRe = new(@"^https?://(?:www\.)?github\.com/[^/]+/[^/]+");
    private static readonly Regex GitHubOwnerRe = new(@"^https?://(?:www\.)?github\.com/([^/]+)/([^/#?]+)");
    private static readonly Regex FirstChapterRe = new(@"^第\s*1\s*章", RegexOptions.Compiled);
    private static readonly Regex AriaDecorateRe =
        new(@"^[\s“”""'《》【】〈〉]+|[\s“”""'《》【】〈〉]+$", RegexOptions.Compiled);

    private static readonly HttpClient Http = CreateClient();

    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;
    private readonly string _subscriptionsPath;
    private readonly string _candidatesPath;
    private static readonly object SubsGate = new();
    private static readonly object CandGate = new();

    public SourceSyncState State { get; } = new();

    public SourceRegistry(BackendPaths paths, ConfigStore config)
    {
        _paths = paths;
        _config = config;
        _subscriptionsPath = paths.SubscriptionsPath;
        _candidatesPath = paths.CandidatesPath;
    }

    private static HttpClient CreateClient()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
                                     DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(40) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        return client;
    }

    // ------------------------------------------------------------------
    // 1.5 订阅管理
    // ------------------------------------------------------------------
    private static JsonArray DefaultSubscriptions() => (JsonArray)JsonNode.Parse("""
        [
          {"name":"tickmao/Novel","url":"https://github.com/tickmao/Novel","file":"sources/legado/main/full.json","remark":"社区维护 · 1000+ 小说书源"},
          {"name":"coolxy/legado","url":"https://github.com/coolxy/legado","file":"sources/b778fe6b.json","remark":"阅读App书源(分片),b778fe6b 为全量"},
          {"name":"XIU2/Yuedu","url":"https://github.com/XIU2/Yuedu","file":"shuyuan","remark":"精品书源 26 个,持续更新"},
          {"name":"yolo52 小说","url":"https://github.com/yolo52/Yuedu","file":"shuyuan.json","remark":"小说源 18 条"},
          {"name":"yolo52 轻小说","url":"https://github.com/yolo52/Yuedu","file":"轻小说.json","remark":"轻文分类 18 条(动漫/翻译)"},
          {"name":"YiJieSS 精品","url":"https://gitee.com/YiJieSS/Yuedu/raw/master/bookSource.json","file":"","remark":"gitee 精品书源 30 条"},
          {"name":"源仓库大库","url":"https://legado.aoaostar.com/sources/b778fe6b.json","file":"","remark":"3900+ 书源聚合大库"},
          {"name":"源仓库·破冰","url":"https://legado.aoaostar.com/sources/4dc410d1.json","file":"","remark":"破冰书源 128 条(综合/精品)"},
          {"name":"源仓库·关耳女频","url":"https://legado.aoaostar.com/sources/e3e5d620.json","file":"","remark":"关耳女频 86 条"},
          {"name":"源仓库·三舞313","url":"https://legado.aoaostar.com/sources/2a1f129b.json","file":"","remark":"三舞313 大库 1500+ 条"},
          {"name":"源仓库·开源阅读","url":"https://legado.aoaostar.com/sources/3bb7b751.json","file":"","remark":"开源阅读大库 2100+ 条(含番茄精选)"},
          {"name":"网络书源大库","url":"https://moonbegonia.github.io/Source/yuedu/full.json","file":"","remark":"moonbegonia 有效书源 1123 条"},
          {"name":"通用书源","url":"https://moonbegonia.github.io/Source/yuedu/general.json","file":"","remark":"moonbegonia 通用书源 428 条"}
        ]
        """)!;

    public JsonArray LoadSubscriptions()
    {
        lock (SubsGate)
        {
            if (!File.Exists(_subscriptionsPath))
            {
                var seed = DefaultSubscriptions();
                SaveSubscriptionsLocked(seed);
                return seed;
            }
            JsonArray subs;
            try
            {
                subs = JsonNode.Parse(File.ReadAllText(_subscriptionsPath)) as JsonArray ?? new JsonArray();
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
            {
                return DefaultSubscriptions();
            }
            var existing = subs.OfType<JsonObject>()
                .Select(s => (Url: JsonUtil.Str(s["url"]), File: JsonUtil.Str(s["file"])))
                .ToHashSet();
            foreach (var node in DefaultSubscriptions())
            {
                if (node is not JsonObject preset) continue;
                var key = (JsonUtil.Str(preset["url"]), JsonUtil.Str(preset["file"]));
                if (!existing.Contains(key)) subs.Add(preset.DeepClone());
            }
            return subs;
        }
    }

    private void SaveSubscriptionsLocked(JsonArray subs)
    {
        JsonFiles.Write(_subscriptionsPath, subs);
    }

    public void SaveSubscriptions(JsonArray subs)
    {
        lock (SubsGate) SaveSubscriptionsLocked(subs);
    }

    public JsonObject AddSubscription(string name, string url, string file = "", string remark = "")
    {
        name = name.Trim();
        if (name.Length == 0) name = url;
        url = url.Trim();
        if (!url.StartsWith("http", StringComparison.Ordinal))
        {
            throw new ArgumentException("订阅地址必须是 http(s) 开头");
        }
        var resolved = ResolveRepoFile(url, file);
        lock (SubsGate)
        {
            var subs = LoadSubscriptions();
            foreach (var node in subs)
            {
                if (node is not JsonObject s) continue;
                if (JsonUtil.Str(s["url"]) == url || JsonUtil.Str(s["resolved"]) == resolved)
                {
                    throw new ArgumentException("该订阅已存在");
                }
            }
            var sub = new JsonObject
            {
                ["name"] = name,
                ["url"] = url,
                ["file"] = file,
                ["remark"] = remark,
                ["resolved"] = resolved,
                ["added"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                ["last_sync"] = null,
                ["status"] = "未同步",
                ["count"] = 0,
            };
            subs.Add(sub);
            SaveSubscriptionsLocked(subs);
            return (JsonObject)sub.DeepClone();
        }
    }

    public bool RemoveSubscription(string url)
    {
        lock (SubsGate)
        {
            var subs = LoadSubscriptions();
            var rest = new JsonArray();
            var removed = false;
            foreach (var node in subs)
            {
                if (node is JsonObject s && JsonUtil.Str(s["url"]) == url)
                {
                    removed = true;
                    continue;
                }
                rest.Add(node?.DeepClone());
            }
            if (!removed) return false;
            SaveSubscriptionsLocked(rest);
            return true;
        }
    }

    /// <summary>GitHub 仓库/文件地址 → 书源 JSON 直链（对齐 resolve_repo_file）。</summary>
    public string ResolveRepoFile(string url, string hint = "")
    {
        url = url.Trim();
        if (url.Contains("/blob/", StringComparison.Ordinal))
        {
            return url.Replace("github.com", "raw.githubusercontent.com").Replace("/blob/", "/");
        }
        if (!GitHubRepoRe.IsMatch(url)) return url;
        if (url.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return url;
        var m = GitHubOwnerRe.Match(url);
        if (!m.Success) return url;
        var owner = m.Groups[1].Value;
        var repo = m.Groups[2].Value;

        if (hint.Length > 0)
        {
            foreach (var branch in new[] { "master", "main" })
            {
                var probe = $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{branch}/{hint}";
                if (Probe(probe)) return probe;
            }
        }

        try
        {
            var branch = "master";
            var repoInfo = GetJson($"https://api.github.com/repos/{owner}/{repo}", 15);
            if (repoInfo is JsonObject info)
            {
                var branchName = JsonUtil.Str(info["default_branch"]);
                if (branchName.Length > 0) branch = branchName;
            }
            var tree = GetJson($"https://api.github.com/repos/{owner}/{repo}/git/trees/{branch}?recursive=1", 20);
            if (tree is JsonObject treeObj && treeObj["tree"] is JsonArray nodes)
            {
                var blobs = nodes.OfType<JsonObject>()
                    .Where(t => JsonUtil.Str(t["type"]) == "blob" && JsonUtil.Str(t["path"]).ToLowerInvariant()
                        .EndsWith(".json", StringComparison.Ordinal))
                    .Select(t => JsonUtil.Str(t["path"]))
                    .ToList();
                if (blobs.Count > 0)
                {
                    blobs.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
                    var take = hint.Length > 0 ? 6 : 3;
                    foreach (var path in blobs.Take(take))
                    {
                        var probe = $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{branch}/{path}";
                        if (Probe(probe)) return probe;
                    }
                }
            }
        }
        catch (Exception)
        {
        }

        var files = hint.Length > 0 ? new[] { hint } : RepoFileCandidates;
        foreach (var branch in new[] { "master", "main" })
        {
            foreach (var file in files)
            {
                if (file.Length == 0) continue;
                var probe = $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{branch}/{file}";
                if (Probe(probe)) return probe;
            }
        }
        throw new ArgumentException("仓库中未找到书源 JSON,可填写文件路径或直链");
    }

    private static int Rank(string path)
    {
        var low = path.ToLowerInvariant();
        for (var i = 0; i < RankKeys.Length; i++)
        {
            if (low.Contains(RankKeys[i], StringComparison.Ordinal)) return i;
        }
        return 9;
    }

    private static bool Probe(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = Http.Send(head, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if ((int)response.StatusCode == 200) return true;
            using var get = new HttpRequestMessage(HttpMethod.Get, url);
            using var getResponse = Http.Send(get, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return (int)getResponse.StatusCode == 200;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 2. legado 搜索接口 → search 配置
    // ------------------------------------------------------------------
    public static JsonObject? ConvertLegadoSearch(string? searchUrl)
    {
        var s = (searchUrl ?? "").Trim();
        if (s.Length == 0 || s == "null") return null;
        if (s.StartsWith("@js:", StringComparison.Ordinal) || s.StartsWith("{{", StringComparison.Ordinal))
        {
            return null;
        }

        var method = "GET";
        var urlPart = s;
        var metaMatch = Regex.Match(s, @",(\{.*\})\s*$", RegexOptions.Singleline);
        string body = "";
        if (metaMatch.Success)
        {
            urlPart = s[..metaMatch.Index].Trim();
            try
            {
                var meta = JsonNode.Parse(metaMatch.Groups[1].Value) as JsonObject;
                method = (meta is null ? "GET" : JsonUtil.Str(meta["method"])).ToUpperInvariant();
                if (method.Length == 0) method = "GET";
                body = meta is null ? "" : JsonUtil.Str(meta["body"]);
            }
            catch (System.Text.Json.JsonException)
            {
                method = "GET";
                body = "";
            }
            if (method == "POST" && body.Length > 0)
            {
                var keyMatch = Regex.Match(body, @"(\w+)={{key}}");
                if (keyMatch.Success)
                {
                    var extra = new JsonObject();
                    foreach (var kv in body.Split('&'))
                    {
                        var idx = kv.IndexOf('=');
                        var key = idx >= 0 ? kv[..idx] : kv;
                        var value = idx >= 0 ? kv[(idx + 1)..] : "";
                        if (key.Length > 0 && key != keyMatch.Groups[1].Value &&
                            !value.Contains("{{", StringComparison.Ordinal))
                        {
                            extra[key] = value;
                        }
                    }
                    var conf = new JsonObject
                    {
                        ["method"] = "POST",
                        ["path"] = urlPart,
                        ["param"] = keyMatch.Groups[1].Value,
                    };
                    if (extra.Count > 0) conf["extra"] = extra;
                    return conf;
                }
            }
        }

        urlPart = urlPart.Replace("{{baseUrl}}", "").Replace("{{baseURL}}", "")
            .Replace("{{page}}", "1").Replace("{{pageNum}}", "1").Replace("{{page_num}}", "1");
        var paramMatch = Regex.Match(urlPart, @"[?&](\w+)={{key}}");
        if (paramMatch.Success)
        {
            var param = paramMatch.Groups[1].Value;
            var qIndex = urlPart.IndexOf('?');
            var path = qIndex >= 0 ? urlPart[..qIndex] : urlPart;
            var query = qIndex >= 0 ? urlPart[(qIndex + 1)..] : "";
            var extra = new JsonObject();
            foreach (var kv in query.Split('&'))
            {
                var idx = kv.IndexOf('=');
                var key = idx >= 0 ? kv[..idx] : kv;
                var value = idx >= 0 ? kv[(idx + 1)..] : "";
                if (key.Length > 0 && key != param && value.Length > 0 &&
                    !value.Contains("{{", StringComparison.Ordinal))
                {
                    extra[key] = value;
                }
            }
            var conf = new JsonObject
            {
                ["method"] = "GET",
                ["path"] = path.Length > 0 ? path : "/",
                ["param"] = param,
            };
            if (extra.Count > 0) conf["extra"] = extra;
            return conf;
        }
        return null;
    }

    // ------------------------------------------------------------------
    // 1. 拉取仓库
    // ------------------------------------------------------------------
    public List<RepoSource> FetchRepository(string? url = null)
    {
        var text = QuickGet(url ?? RepoUrl, 30);
        if (text is null) throw new InvalidOperationException("书源仓库拉取失败(网络不可达)");
        var data = JsonNode.Parse(text) as JsonArray
                   ?? throw new InvalidOperationException("书源仓库内容不是 JSON 数组");
        var output = new List<RepoSource>();
        foreach (var node in data)
        {
            if (node is not JsonObject item) continue;
            var u = JsonUtil.Str(item["bookSourceUrl"]).Trim();
            if (u.Length == 0) continue;
            if (!u.StartsWith("http", StringComparison.Ordinal)) u = "https://" + u;
            var hash = u.IndexOf('#');
            if (hash >= 0) u = u[..hash];
            var baseUrl = u.TrimEnd('/');
            var name = JsonUtil.Str(item["bookSourceName"]).Trim();
            if (name.Length == 0) name = baseUrl;
            if (name.Length > 24) name = name[..24];
            output.Add(new RepoSource
            {
                Name = name,
                Base = baseUrl,
                SearchUrl = JsonUtil.Str(item["searchUrl"]),
                Enabled = !item.ContainsKey("enabled") || JsonUtil.Truthy(item["enabled"]),
            });
        }
        return output;
    }

    // ------------------------------------------------------------------
    // 3. 并发探测
    // ------------------------------------------------------------------
    public async Task<List<ProbeItem>> ProbeCandidatesAsync(List<RepoSource> sources, int? limit,
        int maxWorkers = 15)
    {
        if (limit is > 0) sources = sources.Take(limit.Value).ToList();
        var results = new List<ProbeItem>();
        var gate = new object();
        await Parallel.ForEachAsync(sources,
            new ParallelOptions { MaxDegreeOfParallelism = maxWorkers },
            async (source, _) =>
            {
                var started = DateTimeOffset.UtcNow;
                var item = new ProbeItem
                {
                    Name = source.Name,
                    Base = source.Base,
                    SearchUrl = source.SearchUrl,
                };
                var html = await QuickGetAsync(source.Base + "/", 6);
                if (html is null)
                {
                    lock (gate) results.Add(item);
                    return;
                }
                item.Ms = (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
                var title = TitleRe.Match(html);
                item.Title = title.Success ? title.Groups[1].Value.Trim() : "";
                var pattern = FindPattern(html);
                if (pattern.Length > 0)
                {
                    item.BookPattern = pattern;
                    item.Ok = true;
                }
                lock (gate) results.Add(item);
            });
        return results
            .OrderByDescending(item => item.Ok)
            .ThenBy(item => item.Ms)
            .ToList();
    }

    private static string FindPattern(string html)
    {
        foreach (var pattern in BookPatterns)
        {
            if (Regex.IsMatch(html, "href=\"[^\"]*" + pattern + "[^\"]*\"")) return pattern;
        }
        return "";
    }

    // ------------------------------------------------------------------
    // 4. 深度验证
    // ------------------------------------------------------------------
    public async Task<JsonObject> DeepVerifyAsync(ProbeItem item)
    {
        var conf = new JsonObject
        {
            ["name"] = item.Name,
            ["base"] = item.Base,
            ["charset"] = "utf-8",
            ["verify_ssl"] = false,
            ["search"] = ConvertLegadoSearch(item.SearchUrl),
            ["book_href_pattern"] = item.BookPattern,
            ["chapter_href_pattern"] = "",
            ["content_selector"] = "",
            ["toc_reverse"] = false,
            ["toc"] = 0,
            ["content"] = 0,
            ["probed_ms"] = item.Ms,
        };
        try
        {
            var home = await QuickGetAsync(item.Base + "/", 6);
            if (home is null) return conf;
            var match = Regex.Match(home, "href=\"([^\"]*" + item.BookPattern + "[^\"]*)\"");
            if (!match.Success) return conf;
            var bookUrl = match.Groups[1].Value;
            if (bookUrl.StartsWith('/')) bookUrl = item.Base + bookUrl;
            var bookHtml = await QuickGetAsync(bookUrl, 6);
            if (bookHtml is null) return conf;

            var chapters = HtmlBookParser.ParseToc(bookHtml, item.Base, null, null);
            if (chapters.Count == 0) return conf;
            conf["toc"] = chapters.Count;

            var chapterUrls = chapters.Take(30).Select(c => c.Url).ToList();
            foreach (var pattern in ChapterPatterns)
            {
                if (chapterUrls.Any(url => Regex.IsMatch(url, pattern)))
                {
                    conf["chapter_href_pattern"] = pattern;
                    break;
                }
            }
            if (JsonUtil.Str(conf["chapter_href_pattern"]).Length == 0)
            {
                var fallback = Regex.Match(chapters[0].Url, @"(/[^/\s]+\.html)");
                conf["chapter_href_pattern"] = fallback.Success ? Regex.Escape(fallback.Groups[1].Value) : "";
            }

            foreach (var chapter in chapters.Take(5))
            {
                try
                {
                    var html = await QuickGetAsync(chapter.Url, 6) ?? "";
                    var text = HtmlBookParser.ParseContent(html, null);
                    if (text.Length > 200)
                    {
                        conf["content"] = text.Length;
                        break;
                    }
                }
                catch (Exception)
                {
                }
            }

            var first = AriaDecorateRe.Replace(chapters[0].Title.Trim(), "");
            var last = AriaDecorateRe.Replace(chapters[^1].Title.Trim(), "");
            conf["toc_reverse"] = FirstChapterRe.IsMatch(last) && !FirstChapterRe.IsMatch(first);
        }
        catch (Exception)
        {
        }
        return conf;
    }

    // ------------------------------------------------------------------
    // 5. 完整同步
    // ------------------------------------------------------------------
    public async Task<JsonObject> SyncAsync(int? limit, int minContent, string? url = null)
    {
        var started = DateTimeOffset.UtcNow;
        State.Update(stage: "fetching");
        var repo = FetchRepository(url);
        State.Update(stage: "probing", processed: 0);

        var existing = _config.AllSources().OfType<JsonObject>()
            .Select(s => JsonUtil.Str(s["base"]).TrimEnd('/'))
            .ToHashSet(StringComparer.Ordinal);
        var todo = repo.Where(s => !existing.Contains(s.Base.TrimEnd('/'))).ToList();
        var probed = await ProbeCandidatesAsync(todo, limit);
        var ok = probed.Where(p => p.Ok).ToList();
        State.Update(stage: "verifying", processed: probed.Count, ok: ok.Count);

        var candidates = new List<JsonObject>();
        var done = 0;
        await Parallel.ForEachAsync(ok,
            new ParallelOptions { MaxDegreeOfParallelism = 8 },
            async (item, _) =>
            {
                var conf = await DeepVerifyAsync(item);
                var finished = Interlocked.Increment(ref done);
                if (JsonUtil.Double(conf["content"]) >= minContent)
                {
                    lock (candidates) candidates.Add(conf);
                }
                if (finished % 10 == 0 || finished == ok.Count)
                {
                    State.Update(stage: "verifying", processed: probed.Count, ok: finished,
                        candidates: candidates.Count);
                }
            });

        candidates.Sort((a, b) =>
        {
            var byContent = JsonUtil.Double(b["content"]).CompareTo(JsonUtil.Double(a["content"]));
            return byContent != 0 ? byContent : JsonUtil.Double(b["toc"]).CompareTo(JsonUtil.Double(a["toc"]));
        });
        var array = new JsonArray(candidates.Select(c => (JsonNode)c).ToArray());
        SaveCandidates(array);
        State.Update(stage: "done", processed: probed.Count, ok: ok.Count,
            candidates: candidates.Count, running: false);

        return new JsonObject
        {
            ["total"] = repo.Count,
            ["probed"] = probed.Count,
            ["ok"] = ok.Count,
            ["candidates"] = candidates.Count,
            ["elapsed"] = (int)(DateTimeOffset.UtcNow - started).TotalSeconds,
        };
    }

    // ------------------------------------------------------------------
    // 候选池存取
    // ------------------------------------------------------------------
    public void SaveCandidates(JsonArray candidates)
    {
        lock (CandGate) JsonFiles.Write(_candidatesPath, candidates);
    }

    public JsonArray LoadCandidates()
    {
        lock (CandGate)
        {
            if (!File.Exists(_candidatesPath)) return new JsonArray();
            try
            {
                return JsonNode.Parse(File.ReadAllText(_candidatesPath)) as JsonArray ?? new JsonArray();
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
            {
                return new JsonArray();
            }
        }
    }

    public JsonArray CandidatesStatus()
    {
        var existing = _config.AllSources().OfType<JsonObject>()
            .Select(s => JsonUtil.Str(s["base"]))
            .ToHashSet(StringComparer.Ordinal);
        var output = new JsonArray();
        foreach (var node in LoadCandidates())
        {
            if (node is not JsonObject candidate) continue;
            var copy = (JsonObject)candidate.DeepClone();
            copy["status"] = existing.Contains(JsonUtil.Str(candidate["base"])) ? "已存在" : "新";
            output.Add(copy);
        }
        return output;
    }

    // ------------------------------------------------------------------
    // 6. 搜索接口二次修正
    // ------------------------------------------------------------------
    private async Task<int> TestSearchConfAsync(string baseUrl, JsonObject conf)
    {
        var queries = Fuzzy.BuildSearchQueries(SearchTestQ);
        var normQueries = queries.Where(q => q.Length > 0).Select(Fuzzy.Normalize).ToList();
        var path = JsonUtil.Str(conf["path"]);
        var url = path.StartsWith("http", StringComparison.Ordinal) ? path : baseUrl + path;
        string html;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(4500));
            if (JsonUtil.Str(conf["method"]).ToUpperInvariant() == "POST")
            {
                var fields = new Dictionary<string, string> { [JsonUtil.Str(conf["param"])] = SearchTestQ };
                if (conf["extra"] is JsonObject extra)
                {
                    foreach (var (key, value) in extra) fields[key] = JsonUtil.Str(value);
                }
                using var content = new FormUrlEncodedContent(fields);
                using var response = await Http.PostAsync(url, content, cts.Token);
                if ((int)response.StatusCode != 200) return 0;
                var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
                html = DecodeBytes(bytes, response.Content.Headers.ContentType?.CharSet);
            }
            else
            {
                var fields = new List<string> { JsonUtil.Str(conf["param"]) + "=" + WebUtility.UrlEncode(SearchTestQ) };
                if (conf["extra"] is JsonObject extra)
                {
                    foreach (var (key, value) in extra)
                    {
                        fields.Add(WebUtility.UrlEncode(key) + "=" + WebUtility.UrlEncode(JsonUtil.Str(value)));
                    }
                }
                var sep = url.Contains('?', StringComparison.Ordinal) ? "&" : "?";
                using var response = await Http.GetAsync(url + sep + string.Join("&", fields), cts.Token);
                if ((int)response.StatusCode != 200) return 0;
                var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
                html = DecodeBytes(bytes, response.Content.Headers.ContentType?.CharSet);
            }
        }
        catch (Exception)
        {
            return 0;
        }
        List<ParsedSearchItem> items;
        try
        {
            items = HtmlSearchParser.Parse(html, baseUrl, @"[\w\-]*\d+[\w\-]*");
        }
        catch (Exception)
        {
            return 0;
        }
        var hits = 0;
        foreach (var item in items)
        {
            var normalized = Fuzzy.Normalize(item.Title);
            if (normalized.Length == 0) continue;
            var relevant = false;
            foreach (var query in normQueries)
            {
                if (query.Length == 0) continue;
                if (normalized.Contains(query, StringComparison.Ordinal) ||
                    (normalized.Length <= 12 && query.Contains(normalized, StringComparison.Ordinal)))
                {
                    relevant = true;
                    break;
                }
            }
            if (relevant) hits++;
        }
        return hits;
    }

    public async Task<JsonObject> FixSearchConfigsAsync(JsonArray candidates, Action<int, int>? onProgress = null)
    {
        var kept = new List<string>();
        var fixedNames = new List<string>();
        var none = new List<string>();
        var total = candidates.Count;
        var done = 0;
        var gate = new object();
        await Parallel.ForEachAsync(candidates.OfType<JsonObject>().ToList(),
            new ParallelOptions { MaxDegreeOfParallelism = 12 },
            async (candidate, _) =>
            {
                var baseUrl = JsonUtil.Str(candidate["base"]);
                var current = candidate["search"] as JsonObject;
                string name;
                string status;
                if (current is not null && await TestSearchConfAsync(baseUrl, current) > 0)
                {
                    name = JsonUtil.Str(candidate["name"]);
                    status = "kept";
                }
                else
                {
                    JsonObject? best = null;
                    foreach (var node in SearchVariants)
                    {
                        if (node is not JsonObject variant) continue;
                        if (await TestSearchConfAsync(baseUrl, variant) > 0)
                        {
                            best = variant;
                            break;
                        }
                    }
                    candidate["search"] = best is null ? null : best.DeepClone();
                    name = JsonUtil.Str(candidate["name"]);
                    status = best is null ? "none" : "fixed";
                }
                lock (gate)
                {
                    if (status == "kept") kept.Add(name);
                    else if (status == "fixed") fixedNames.Add(name);
                    else none.Add(name);
                    done++;
                    if (onProgress is not null) onProgress(done, total);
                }
            });
        return new JsonObject
        {
            ["fixed"] = new JsonArray(fixedNames.Select(n => (JsonNode)n!).ToArray()),
            ["none"] = new JsonArray(none.Select(n => (JsonNode)n!).ToArray()),
            ["kept"] = new JsonArray(kept.Select(n => (JsonNode)n!).ToArray()),
        };
    }

    // ------------------------------------------------------------------
    // HTTP 基础
    // ------------------------------------------------------------------
    private static JsonNode? GetJson(string url, int timeoutSeconds)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = Http.Send(request, HttpCompletionOption.ResponseContentRead, cts.Token);
            if ((int)response.StatusCode != 200) return null;
            using var stream = response.Content.ReadAsStream(cts.Token);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return JsonNode.Parse(DecodeBytes(buffer.ToArray(), response.Content.Headers.ContentType?.CharSet));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? QuickGet(string url, int timeoutSeconds)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = Http.Send(request, HttpCompletionOption.ResponseContentRead, cts.Token);
            if ((int)response.StatusCode != 200) return null;
            using var stream = response.Content.ReadAsStream(cts.Token);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return DecodeBytes(buffer.ToArray(), response.Content.Headers.ContentType?.CharSet);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<string?> QuickGetAsync(string url, int timeoutSeconds)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token);
            if ((int)response.StatusCode != 200) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
            return DecodeBytes(bytes, response.Content.Headers.ContentType?.CharSet);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>声明字符集可信(且非 ISO-8859-1/ascii)就用它,否则先试 UTF-8,失败再按 GB18030。</summary>
    private static string DecodeBytes(byte[] bytes, string? charset)
    {
        charset = (charset ?? "").Trim().Trim('"').ToLowerInvariant();
        if (charset.Length > 0 && charset is not ("iso-8859-1" or "latin1" or "ascii" or "us-ascii"))
        {
            try
            {
                return Encoding.GetEncoding(charset).GetString(bytes);
            }
            catch (ArgumentException)
            {
            }
        }
        try
        {
            var strict = new UTF8Encoding(false, true);
            return strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
        }
        try
        {
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }
}
