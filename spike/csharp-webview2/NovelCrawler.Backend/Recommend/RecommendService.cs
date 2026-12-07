using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using NovelCrawler.Backend.Opds;
using NovelCrawler.Backend.Search;

namespace NovelCrawler.Backend.Recommend;

/// <summary>
/// 书籍推荐 / 新书发现 / OPDS 轻小说榜单，对齐 novel/recommend.py 与 novel/discover.py。
/// <para>
/// 三者都是「后台抓取 + 内存缓存 + 立即返回 running 快照，前端轮询」的模式：
/// 页面第一次来先拿到空列表和 <c>running=true</c>，抓完下一轮轮询就有数据。
/// 数据 30 分钟（轻小说 20 分钟）过期，失败后至少间隔 60 秒才自动重试，避免轮询打站点。
/// </para>
/// </summary>
public sealed class RecommendService
{
    private const int WebTtlSeconds = 30 * 60;
    private const int LightTtlSeconds = 20 * 60;
    private const int DiscoverTtlSeconds = 30 * 60;
    private const int RetryGapSeconds = 60;
    private const int PerGenre = 24;
    private const int MaxWebItems = 180;
    private const int DiscoverPerSource = 8;
    private const int DiscoverMaxItems = 48;
    private const int FetchWorkers = 4;

    /// <summary>栏目标题关键词 → 展示分类（按顺序匹配）。</summary>
    private static readonly (string Label, string[] Words)[] Genres =
    {
        ("玄幻", new[] { "玄幻" }),
        ("奇幻", new[] { "奇幻", "魔幻" }),
        ("仙侠", new[] { "仙侠", "修真" }),
        ("武侠", new[] { "武侠" }),
        ("都市", new[] { "都市", "现代" }),
        ("历史", new[] { "历史", "穿越" }),
        ("军事", new[] { "军事", "战争" }),
        ("科幻", new[] { "科幻", "末世" }),
        ("游戏", new[] { "游戏", "网游", "竞技" }),
        ("悬疑", new[] { "悬疑", "推理", "侦探", "灵异" }),
        ("言情", new[] { "言情", "爱情", "青春" }),
        ("文学", new[] { "文学", "名著" }),
    };

    private static readonly (string Key, string Name, string Url)[] LightLists =
    {
        ("recent", "最近更新", "https://opds.wol.moe/zh_CN/lastUpdate.xml"),
        ("all_visit", "总排行", "https://opds.wol.moe/zh_CN/allVisit.xml"),
        ("month_visit", "月排行", "https://opds.wol.moe/zh_CN/monthVisit.xml"),
        ("week_visit", "周排行", "https://opds.wol.moe/zh_CN/weekVisit.xml"),
        ("day_visit", "日排行", "https://opds.wol.moe/zh_CN/dayVisit.xml"),
        ("anime", "已动画化", "https://opds.wol.moe/zh_CN/anime.xml"),
        ("new", "最新入库", "https://opds.wol.moe/zh_CN/postDate.xml"),
        ("full", "完本小说", "https://opds.wol.moe/zh_CN/fullFlag.xml"),
        ("good", "收藏榜", "https://opds.wol.moe/zh_CN/goodNum.xml"),
        ("size", "字数榜", "https://opds.wol.moe/zh_CN/size.xml"),
    };

    private static readonly Regex BracketTag = new(@"\[([^\]]{2,12})\]", RegexOptions.Compiled);
    private static readonly Regex HeadingTag = new(@"^h[1-5]$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DefaultBookHref = new(@"/book/\d+", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex HttpPrefix = new(@"^https?://", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed class WebState
    {
        public bool Running;
        public List<JsonObject> Items = new();
        public List<JsonObject> Sources = new();
        public double Updated;
        public double Attempt;
        public string Error = "";
    }

    private sealed class LightState
    {
        public bool Running;
        public List<JsonObject> Items = new();
        public double Updated;
        public double Attempt;
        public string Error = "";
    }

    private sealed class DiscoverState
    {
        public bool Running;
        public List<JsonObject> Items = new();
        public List<JsonObject> Sources = new();
        public double Updated;
        public double Attempt;
        public string Error = "";
    }

    private sealed class BookLink
    {
        public string Title = "";
        public string Url = "";
        public string Cover = "";
        public string Genre = "";
    }

    private readonly ConfigStore _config;
    private readonly BackendPaths _paths;
    private readonly object _gate = new();
    private readonly WebState _web = new();
    private readonly DiscoverState _discover = new();
    private readonly Dictionary<string, LightState> _light = new(StringComparer.Ordinal);

    public RecommendService(ConfigStore config, BackendPaths paths)
    {
        _config = config;
        _paths = paths;
    }

    // ---------------- 对外快照 ----------------

    public JsonObject WebSnapshot(bool refresh)
    {
        JsonObject data;
        bool need;
        lock (_gate)
        {
            data = new JsonObject
            {
                ["running"] = _web.Running,
                ["items"] = CloneArray(_web.Items),
                ["sources"] = CloneArray(_web.Sources),
                ["updated"] = _web.Updated,
                ["error"] = _web.Error,
            };
            need = refresh || ShouldStart(_web.Updated, WebTtlSeconds, _web.Items.Count, _web.Running, _web.Attempt);
        }
        if (need) StartWeb();
        lock (_gate)
        {
            data["running"] = _web.Running;
            data["genres"] = BuildGenres(_web.Items);
        }
        return data;
    }

    public JsonObject LightSnapshot(string key, bool refresh)
    {
        if (LightLists.All(item => item.Key != key)) key = "recent";
        JsonObject data;
        bool need;
        LightState state;
        lock (_gate)
        {
            state = LightStateLocked(key);
            data = new JsonObject
            {
                ["key"] = key,
                ["running"] = state.Running,
                ["items"] = CloneArray(state.Items),
                ["updated"] = state.Updated,
                ["error"] = state.Error,
                ["lists"] = new JsonArray(LightLists
                    .Select(item => (JsonNode?)new JsonObject { ["key"] = item.Key, ["name"] = item.Name })
                    .ToArray()),
            };
            need = refresh || ShouldStart(state.Updated, LightTtlSeconds, state.Items.Count, state.Running, state.Attempt);
        }
        if (need) StartLight(key);
        lock (_gate) data["running"] = LightStateLocked(key).Running;
        return data;
    }

    public JsonObject DiscoverSnapshot(bool refresh)
    {
        JsonObject data;
        bool need;
        lock (_gate)
        {
            data = new JsonObject
            {
                ["running"] = _discover.Running,
                ["items"] = CloneArray(_discover.Items),
                ["sources"] = CloneArray(_discover.Sources),
                ["updated"] = _discover.Updated,
                ["error"] = _discover.Error,
            };
            need = refresh || ShouldStart(_discover.Updated, DiscoverTtlSeconds, _discover.Items.Count,
                _discover.Running, _discover.Attempt);
        }
        if (need) StartDiscover();
        lock (_gate) data["running"] = _discover.Running;
        return data;
    }

    // ---------------- 刷新调度 ----------------

    private static bool ShouldStart(double updated, int ttlSeconds, int itemCount, bool running, double attempt)
    {
        if (running) return false;
        var now = Now();
        var stale = updated > 0 && now - updated > ttlSeconds;
        var empty = itemCount == 0;
        var retryOk = now - attempt >= RetryGapSeconds;
        return stale || (empty && retryOk);
    }

    private void StartWeb()
    {
        lock (_gate)
        {
            if (_web.Running) return;
            _web.Running = true;
            _web.Attempt = Now();
            _web.Error = "";
        }
        _ = Task.Run(RunWeb);
    }

    private void StartLight(string key)
    {
        lock (_gate)
        {
            var state = LightStateLocked(key);
            if (state.Running) return;
            state.Running = true;
            state.Attempt = Now();
            state.Error = "";
        }
        _ = Task.Run(() => RunLight(key));
    }

    private void StartDiscover()
    {
        lock (_gate)
        {
            if (_discover.Running) return;
            _discover.Running = true;
            _discover.Attempt = Now();
            _discover.Error = "";
        }
        _ = Task.Run(RunDiscover);
    }

    // ---------------- 抓取：网文推荐 ----------------

    private void RunWeb()
    {
        try
        {
            var sources = EnabledSources();
            var fetcher = NewFetcher();
            var items = new List<JsonObject>();
            var reports = new List<JsonObject>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            var results = new List<(List<JsonObject> Items, JsonObject Report)>();
            var resultGate = new object();
            Parallel.For(0, sources.Count, new ParallelOptions { MaxDegreeOfParallelism = FetchWorkers }, index =>
            {
                var parsed = ParseHomepage(sources[index], fetcher, withGenres: true);
                lock (resultGate) results.Add(parsed);
            });

            foreach (var (got, report) in results)
            {
                reports.Add(report);
                foreach (var item in got)
                {
                    if (items.Count >= MaxWebItems) break;
                    var url = JsonUtil.Str(item["url"]);
                    if (url.Length == 0 || !seen.Add(url)) continue;
                    items.Add(item);
                }
            }

            if (items.Count == 0) items = DiscoverFallback();
            reports.Sort((a, b) =>
            {
                var byOk = JsonUtil.Bool(b["ok"]).CompareTo(JsonUtil.Bool(a["ok"]));
                return byOk != 0 ? byOk : JsonUtil.Int(b["count"]).CompareTo(JsonUtil.Int(a["count"]));
            });

            lock (_gate)
            {
                _web.Items = items;
                _web.Sources = reports;
                _web.Updated = Now();
                _web.Running = false;
                _web.Error = items.Count > 0 ? "" : "暂时没有抓到推荐，请稍后重试";
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _web.Running = false;
                _web.Error = Truncate(ex.Message, 160);
            }
        }
    }

    private (List<JsonObject> Items, JsonObject Report) ParseHomepage(JsonObject source, HttpFetcher fetcher, bool withGenres)
    {
        var name = JsonUtil.Str(source["name"]);
        var baseUrl = JsonUtil.Trimmed(source["base"]).TrimEnd('/');
        var report = new JsonObject { ["name"] = name, ["ok"] = false, ["count"] = 0, ["error"] = "" };
        if (baseUrl.Length == 0)
        {
            report["error"] = "缺少站点地址";
            return (new List<JsonObject>(), report);
        }

        string html;
        try
        {
            html = FetchHomepage(fetcher, baseUrl, source, name);
        }
        catch (Exception ex)
        {
            report["error"] = Truncate(ex.Message, 120);
            return (new List<JsonObject>(), report);
        }

        var regex = BookPattern(source);
        var items = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var perGenre = new Dictionary<string, int>(StringComparer.Ordinal);

        void Push(BookLink book, string genre)
        {
            if (items.Count >= MaxWebItems) return;
            if (book.Url.Length == 0 || seen.Contains(book.Url)) return;
            var used = perGenre.TryGetValue(genre, out var count) ? count : 0;
            if (withGenres && used >= PerGenre) return;
            seen.Add(book.Url);
            perGenre[genre] = used + 1;
            var item = new JsonObject
            {
                ["title"] = book.Title,
                ["url"] = book.Url,
                ["source"] = name,
                ["base"] = baseUrl,
                ["cover"] = book.Cover,
            };
            if (withGenres) item["genre"] = genre;
            items.Add(item);
        }

        IHtmlDocument document;
        try
        {
            document = new HtmlParser().ParseDocument(html);
        }
        catch (Exception ex)
        {
            report["error"] = Truncate(ex.Message, 120);
            return (items, report);
        }

        if (withGenres)
        {
            // ① 按首页栏目标题（h1~h5）归类：标题本身带题材词，其容器/后续兄弟里的书归入该分类
            foreach (var heading in document.QuerySelectorAll("h1,h2,h3,h4,h5"))
            {
                var label = GenreOf(Text(heading));
                if (label.Length == 0) continue;

                IElement? container = null;
                var node = heading.ParentElement;
                for (var depth = 0; depth < 4 && node is not null; depth++)
                {
                    var count = AnchorItems(node, regex, baseUrl, wantGenre: false).Count;
                    if (count is >= 1 and <= 80)
                    {
                        container = node;
                        break;
                    }
                    node = node.ParentElement;
                }
                if (container is not null)
                {
                    foreach (var book in AnchorItems(container, regex, baseUrl, wantGenre: true)) Push(book, label);
                }
                for (var sibling = heading.NextElementSibling; sibling is not null; sibling = sibling.NextElementSibling)
                {
                    if (HeadingTag.IsMatch(sibling.TagName)) break;
                    foreach (var book in AnchorItems(sibling, regex, baseUrl, wantGenre: true)) Push(book, label);
                }
            }
        }

        // ② 剩下的按链接旁的题材标签归类，再退回「网文」
        var body = document.Body;
        if (body is not null)
        {
            foreach (var book in AnchorItems(body, regex, baseUrl, wantGenre: true))
            {
                Push(book, book.Genre.Length > 0 ? book.Genre : (withGenres ? "网文" : ""));
            }
        }

        report["ok"] = true;
        report["count"] = items.Count;
        return (items, report);
    }

    private static List<BookLink> AnchorItems(IElement node, Regex regex, string baseUrl, bool wantGenre)
    {
        var output = new List<BookLink>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in node.QuerySelectorAll("a[href]"))
        {
            var href = (anchor.GetAttribute("href") ?? "").Trim();
            if (href.Length == 0 || !regex.IsMatch(href)) continue;
            var title = Text(anchor);
            if (title.Length < 2 || title.Length > 60) title = (anchor.GetAttribute("title") ?? "").Trim();
            if (title.Length < 2 || title.Length > 60) continue;
            var url = Resolve(baseUrl + "/", href);
            if (url.Length == 0 || !seen.Add(url)) continue;
            var cover = "";
            var img = anchor.QuerySelector("img");
            if (img is not null)
            {
                var src = img.GetAttribute("src")
                          ?? img.GetAttribute("data-src")
                          ?? img.GetAttribute("data-original")
                          ?? "";
                src = src.Trim();
                if (src.Length > 0) cover = Resolve(baseUrl + "/", src);
            }
            output.Add(new BookLink
            {
                Title = title,
                Url = url,
                Cover = cover,
                Genre = wantGenre ? GenreNear(anchor) : "",
            });
        }
        return output;
    }

    // ---------------- 抓取：新书发现 ----------------

    private void RunDiscover()
    {
        try
        {
            var sources = EnabledSources();
            var fetcher = NewFetcher();
            var items = new List<JsonObject>();
            var reports = new List<JsonObject>();
            var titles = new HashSet<string>(StringComparer.Ordinal);

            var results = new List<(List<JsonObject> Items, JsonObject Report)>();
            var resultGate = new object();
            Parallel.For(0, sources.Count, new ParallelOptions { MaxDegreeOfParallelism = FetchWorkers }, index =>
            {
                var parsed = ParseDiscoverSource(sources[index], fetcher);
                lock (resultGate) results.Add(parsed);
            });

            foreach (var (got, report) in results)
            {
                reports.Add(report);
                foreach (var item in got)
                {
                    if (items.Count >= DiscoverMaxItems) break;
                    var title = JsonUtil.Str(item["title"]);
                    if (title.Length == 0 || !titles.Add(title)) continue;
                    items.Add(item);
                }
            }

            reports.Sort((a, b) =>
            {
                var byOk = JsonUtil.Bool(b["ok"]).CompareTo(JsonUtil.Bool(a["ok"]));
                return byOk != 0 ? byOk : JsonUtil.Int(b["count"]).CompareTo(JsonUtil.Int(a["count"]));
            });

            lock (_gate)
            {
                _discover.Items = items;
                _discover.Sources = reports;
                _discover.Updated = Now();
                _discover.Running = false;
                _discover.Error = "";
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _discover.Running = false;
                _discover.Error = Truncate(ex.Message, 160);
                _discover.Updated = Now();
            }
        }
    }

    private (List<JsonObject> Items, JsonObject Report) ParseDiscoverSource(JsonObject source, HttpFetcher fetcher)
    {
        var name = JsonUtil.Str(source["name"]);
        var baseUrl = JsonUtil.Trimmed(source["base"]).TrimEnd('/');
        var report = new JsonObject { ["name"] = name, ["ok"] = false, ["count"] = 0, ["error"] = "" };
        if (baseUrl.Length == 0)
        {
            report["error"] = "缺少站点地址";
            return (new List<JsonObject>(), report);
        }

        string html;
        try
        {
            html = FetchHomepage(fetcher, baseUrl, source, name);
        }
        catch (Exception ex)
        {
            report["error"] = Truncate(ex.Message, 120);
            return (new List<JsonObject>(), report);
        }

        IHtmlDocument document;
        try
        {
            document = new HtmlParser().ParseDocument(html);
        }
        catch (Exception ex)
        {
            report["error"] = Truncate(ex.Message, 120);
            return (new List<JsonObject>(), report);
        }

        var regex = BookPattern(source);
        var items = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var body = document.Body;
        if (body is not null)
        {
            foreach (var book in AnchorItems(body, regex, baseUrl, wantGenre: false))
            {
                if (items.Count >= DiscoverPerSource) break;
                if (!seen.Add(book.Url)) continue;
                items.Add(new JsonObject
                {
                    ["title"] = book.Title,
                    ["url"] = book.Url,
                    ["source"] = name,
                    ["base"] = baseUrl,
                    ["cover"] = book.Cover,
                });
            }
        }
        report["ok"] = true;
        report["count"] = items.Count;
        return (items, report);
    }

    /// <summary>网文抓取全失败时，退回「新书发现」的缓存。</summary>
    private List<JsonObject> DiscoverFallback()
    {
        var output = new List<JsonObject>();
        lock (_gate)
        {
            foreach (var item in _discover.Items)
            {
                var title = JsonUtil.Str(item["title"]);
                var url = JsonUtil.Str(item["url"]);
                if (title.Length == 0 || url.Length == 0) continue;
                output.Add(new JsonObject
                {
                    ["title"] = title,
                    ["url"] = url,
                    ["source"] = JsonUtil.Str(item["source"]),
                    ["base"] = JsonUtil.Str(item["base"]),
                    ["cover"] = JsonUtil.Str(item["cover"]),
                    ["genre"] = "网文",
                });
            }
        }
        return output;
    }

    // ---------------- 抓取：轻小说 OPDS ----------------

    private void RunLight(string key)
    {
        var meta = LightLists.First(item => item.Key == key);
        try
        {
            var text = OpdsClient.Fetch(meta.Url, 45, _paths.OpdsCookiesPath);
            var entries = OpdsParser.ParseCatalog(text);
            var items = new List<JsonObject>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (entry.IsNav) continue;
                var title = (entry.Title ?? "").Trim();                var epub = OpdsParser.ResolveAbsolute(entry.Epub, meta.Url);
                var href = OpdsParser.ResolveAbsolute(entry.Href, meta.Url);
                var url = epub.Length > 0 ? epub : href;
                if (title.Length == 0 || url.Length == 0 || !seen.Add(url)) continue;
                items.Add(new JsonObject
                {
                    ["title"] = title,
                    ["url"] = url,
                    ["epub"] = epub,
                    ["href"] = href,
                    ["cover"] = OpdsParser.ResolveAbsolute(entry.Cover, meta.Url),
                    ["desc"] = entry.Desc ?? "",
                    ["source"] = "轻小说文库",
                    ["category"] = "轻小说",
                    ["list"] = key,
                });
            }
            lock (_gate)
            {
                var state = LightStateLocked(key);
                state.Items = items;
                state.Updated = Now();
                state.Running = false;
                state.Error = items.Count > 0 ? "" : "该列表暂时没有内容";
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                var state = LightStateLocked(key);
                state.Running = false;
                state.Error = Truncate(ex.Message, 160);
            }
        }
    }

    // ---------------- 工具 ----------------

    private LightState LightStateLocked(string key)
    {
        if (!_light.TryGetValue(key, out var state))
        {
            state = new LightState();
            _light[key] = state;
        }
        return state;
    }

    private List<JsonObject> EnabledSources()
    {
        var output = new List<JsonObject>();
        foreach (var source in _config.AllSources().OfType<JsonObject>())
        {
            var enabled = source["enabled"] is null || JsonUtil.Truthy(source["enabled"]);
            if (!enabled) continue;
            if (JsonUtil.Trimmed(source["base"]).Length == 0) continue;
            output.Add(source);
        }
        return output;
    }

    private static HttpFetcher NewFetcher() => new()
    {
        MinDelay = TimeSpan.FromSeconds(0.1),
        MaxDelay = TimeSpan.FromSeconds(0.4),
        MaxRetries = 1,
    };

    /// <summary>抓书源首页，按书源配置里的编码与 SSL 校验开关。</summary>
    private static string FetchHomepage(HttpFetcher fetcher, string baseUrl, JsonObject source, string name)
    {
        var charset = JsonUtil.Str(source["charset"]).Trim();
        var verify = source["verify_ssl"] is null || JsonUtil.Bool(source["verify_ssl"], true);
        return fetcher.Fetch($"{baseUrl}/", source: name,
            encoding: charset.Length > 0 ? charset : null,
            verify: verify);
    }

    private static Regex BookPattern(JsonObject source)
    {
        var raw = JsonUtil.Str(source["book_href_pattern"]);
        if (raw.Length > 0)
        {
            try
            {
                return new Regex(raw, RegexOptions.Compiled);
            }
            catch (ArgumentException)
            {
                // 规则写错时退回默认
            }
        }
        return DefaultBookHref;
    }

    private static JsonArray BuildGenres(List<JsonObject> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var genre = JsonUtil.Str(item["genre"]);
            if (genre.Length == 0) genre = "网文";
            counts[genre] = counts.TryGetValue(genre, out var count) ? count + 1 : 1;
        }
        var genres = new JsonArray
        {
            (JsonNode?)new JsonObject { ["key"] = "全部", ["name"] = "全部", ["count"] = items.Count },
        };
        foreach (var (label, _) in Genres)
        {
            if (counts.TryGetValue(label, out var count) && count > 0)
            {
                genres.Add(new JsonObject { ["key"] = label, ["name"] = label, ["count"] = count });
            }
        }
        if (counts.TryGetValue("网文", out var rest) && rest > 0)
        {
            genres.Add(new JsonObject { ["key"] = "网文", ["name"] = "未分类", ["count"] = rest });
        }
        return genres;
    }

    private static JsonArray CloneArray(List<JsonObject> items) =>
        new(items.Select(item => (JsonNode?)item.DeepClone()).ToArray());

    private static string GenreOf(string text)
    {
        foreach (var (label, words) in Genres)
        {
            if (words.Any(word => text.Contains(word, StringComparison.Ordinal))) return label;
        }
        return "";
    }

    private static string TagGenre(IElement element)
    {
        var classes = (element.GetAttribute("class") ?? "").ToLowerInvariant();
        var text = Text(element);
        var looksTagged = text.StartsWith("[", StringComparison.Ordinal)
                          || classes.Contains("lei", StringComparison.Ordinal)
                          || classes.Contains("cat", StringComparison.Ordinal)
                          || classes.Contains("tag", StringComparison.Ordinal)
                          || classes.Contains("sort", StringComparison.Ordinal);
        return looksTagged ? GenreOf(text) : "";
    }

    /// <summary>从书链接旁边（前后兄弟节点、父节点文本里的 [玄幻] 标记）提取题材。</summary>
    private static string GenreNear(IElement anchor)
    {
        var sibling = anchor.NextElementSibling;
        for (var i = 0; i < 3 && sibling is not null; i++, sibling = sibling.NextElementSibling)
        {
            var found = TagGenre(sibling);
            if (found.Length > 0) return found;
        }
        sibling = anchor.PreviousElementSibling;
        for (var i = 0; i < 3 && sibling is not null; i++, sibling = sibling.PreviousElementSibling)
        {
            var found = TagGenre(sibling);
            if (found.Length > 0) return found;
        }
        var node = anchor.ParentElement;
        for (var depth = 0; depth < 2 && node is not null; depth++, node = node.ParentElement)
        {
            var match = BracketTag.Match(Text(node));
            if (!match.Success) continue;
            var found = GenreOf(match.Groups[1].Value);
            if (found.Length > 0) return found;
        }
        return "";
    }

    private static string Text(IElement element) =>
        Whitespace.Replace(element.TextContent ?? "", " ").Trim();

    private static string Resolve(string baseUrl, string href)
    {
        href = (href ?? "").Trim();
        if (href.Length == 0) return "";
        if (href.StartsWith("//", StringComparison.Ordinal)) return "https:" + href;
        if (HttpPrefix.IsMatch(href)) return href;
        return OpdsParser.ResolveAbsolute(href, baseUrl);
    }

    private static double Now() =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];
}
