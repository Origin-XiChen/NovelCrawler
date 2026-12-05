using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Sources;

namespace NovelCrawler.Backend.Search;

public sealed class Book
{
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Url { get; set; } = "";
    public string Source { get; set; } = "";
    public string RawTitle { get; set; } = "";
    public string Cover { get; set; } = "";
    public string Desc { get; set; } = "";
}

public sealed class SourceStatus
{
    public string Status { get; set; } = "no_search";
    public int Count { get; set; }
    public string Error { get; set; } = "";
    public bool Throttled { get; set; }
}

public sealed class SearchResult
{
    public List<Book> Books { get; init; } = new();
    public List<JsonObject> Sources { get; init; } = new();
    public int TotalSources { get; init; }
    public int DoneSources { get; init; }
    public bool TimedOut { get; init; }
    public int SkippedUnsearchable { get; init; }
}

/// <summary>多源搜索聚合，对齐 novel/searcher.py（search_source / search_all）。</summary>
public sealed class SearchService
{
    private const double DefaultTotalTimeout = 60.0;

    private static readonly Regex ThrottleWait = new(@"搜索间隔\s*(\d+)", RegexOptions.Compiled);

    private readonly ConfigStore _config;

    public SearchService(ConfigStore config, HttpFetcher fetcher)
    {
        _config = config;
        Fetcher = fetcher;
    }

    public HttpFetcher Fetcher { get; }

    public void Configure(JsonObject settings)
    {
        var proxy = JsonUtil.Str(settings["proxy"]).Trim();
        Fetcher.Proxy = proxy.Length > 0 ? proxy : null;
        Fetcher.DefaultVerify = settings["verify_ssl"] is null || JsonUtil.Truthy(settings["verify_ssl"]);
    }

    public async Task<SearchResult> SearchAllAsync(
        string keyword,
        List<string>? sourceNames = null,
        Action<int, int, string, string, List<Book>>? onProgress = null,
        HashSet<string>? skipNames = null,
        Func<bool>? cancelCheck = null,
        double? totalTimeout = null,
        int maxWorkers = 3,
        bool includeUnsearchable = false)
    {
        var sources = LoadEnabledSources();
        if (sourceNames is { Count: > 0 })
        {
            var wanted = new HashSet<string>(sourceNames, StringComparer.Ordinal);
            sources = sources.Where(s => wanted.Contains(JsonUtil.Str(s["name"]))).ToList();
        }
        if (skipNames is { Count: > 0 })
        {
            sources = sources.Where(s => !skipNames.Contains(JsonUtil.Str(s["name"]))).ToList();
        }

        var unsearchable = sources.Where(s => !ConfigStore.IsSearchable(s)).ToList();
        sources = sources.Where(ConfigStore.IsSearchable).ToList();

        if (sources.Count == 0)
        {
            var meta = new List<JsonObject>();
            if (includeUnsearchable)
            {
                foreach (var s in unsearchable)
                {
                    meta.Add(new JsonObject
                    {
                        ["name"] = JsonUtil.Str(s["name"]),
                        ["status"] = "no_search",
                        ["count"] = 0,
                        ["error"] = "该源没有搜索规则",
                    });
                }
            }
            return new SearchResult { Books = new List<Book>(), Sources = meta };
        }

        var queries = Fuzzy.BuildSearchQueries(keyword);
        var budget = totalTimeout ?? DefaultTotalTimeout;
        var unlimited = double.IsPositiveInfinity(budget) || budget <= 0;
        var startAt = Environment.TickCount64 / 1000.0;
        var deadline = startAt + budget;

        var submitted = new List<(Task<(List<Book> Books, JsonObject Meta)> Task, string Name)>();
        foreach (var source in sources)
        {
            var captured = source;
            var task = Task.Run(() =>
            {
                var status = new SourceStatus();
                List<Book> books;
                try
                {
                    books = SearchSource(captured, queries, status);
                }
                catch (Exception ex)
                {
                    status.Status = "error";
                    status.Error = Truncate(ex.Message, 150);
                    SourceFailureCache.Record(JsonUtil.Str(captured["name"]));
                    books = new List<Book>();
                }
                var meta = new JsonObject
                {
                    ["name"] = JsonUtil.Str(captured["name"]),
                    ["status"] = status.Status,
                    ["count"] = status.Count,
                    ["error"] = status.Error,
                };
                return (books, meta);
            });
            submitted.Add((task, JsonUtil.Str(source["name"])));
        }

        var allBooks = new List<Book>();
        var allKeys = new HashSet<string>(StringComparer.Ordinal);
        var sourceMeta = new List<JsonObject>();
        var handled = new HashSet<Task<(List<Book> Books, JsonObject Meta)>>();
        var doneCount = 0;
        var timedOut = false;

        while (true)
        {
            var active = submitted
                .Where(entry => !handled.Contains(entry.Task))
                .Select(entry => entry.Task)
                .ToList();
            if (active.Count == 0) break;

            Task<(List<Book> Books, JsonObject Meta)> completed;
            if (unlimited)
            {
                completed = await Task.WhenAny(active);
            }
            else
            {
                var wait = deadline - Environment.TickCount64 / 1000.0;
                if (wait <= 0)
                {
                    timedOut = true;
                    break;
                }
                var any = Task.WhenAny(active);
                var delay = Task.Delay(TimeSpan.FromSeconds(wait));
                var first = await Task.WhenAny(any, delay);
                if (!ReferenceEquals(first, any))
                {
                    timedOut = true;
                    break;
                }
                completed = await any;
            }

            handled.Add(completed);
            var (books, meta) = await completed;
            var newBooks = Collect(books, meta, allBooks, allKeys, sourceMeta);
            doneCount++;
            onProgress?.Invoke(doneCount, sources.Count, JsonUtil.Str(meta["name"]), JsonUtil.Str(meta["status"]), newBooks);
            if (cancelCheck is not null && cancelCheck()) break;
        }

        if (timedOut)
        {
            foreach (var (task, name) in submitted)
            {
                if (handled.Contains(task)) continue;
                if (task.IsCompleted)
                {
                    var (books, meta) = await task;
                    var newBooks = Collect(books, meta, allBooks, allKeys, sourceMeta);
                    doneCount++;
                    onProgress?.Invoke(doneCount, sources.Count, JsonUtil.Str(meta["name"]), JsonUtil.Str(meta["status"]), newBooks);
                }
                else
                {
                    var meta = new JsonObject
                    {
                        ["name"] = name,
                        ["status"] = "timeout",
                        ["count"] = 0,
                        ["error"] = $"超过 {budget.ToString("F0", CultureInfo.InvariantCulture)} 秒未返回,已跳过",
                    };
                    sourceMeta.Add(meta);
                    doneCount++;
                    onProgress?.Invoke(doneCount, sources.Count, name, "timeout", new List<Book>());
                }
            }
        }

        return new SearchResult
        {
            Books = allBooks,
            Sources = sourceMeta,
            TotalSources = sources.Count,
            DoneSources = doneCount,
            TimedOut = timedOut,
            SkippedUnsearchable = unsearchable.Count,
        };
    }

    public List<Book> SearchSource(JsonObject source, List<string> queries, SourceStatus status)
    {
        if (source["api_rules"] is JsonObject api && JsonUtil.Truthy(api["search"]))
        {
            status.Status = "ok";
            status.Error = "";
            return SearchSourceApi(source, queries, status);
        }

        if (source["search"] is not JsonObject sconf || !JsonUtil.Truthy(sconf))
        {
            status.Status = "no_search";
            status.Count = 0;
            status.Error = "";
            return new List<Book>();
        }

        status.Status = "ok";
        status.Error = "";

        var name = JsonUtil.Str(source["name"]);
        var baseUrl = JsonUtil.Str(source["base"]).TrimEnd('/');
        var charset = source["charset"] is null ? "utf-8" : JsonUtil.Str(source["charset"]);
        Fetcher.SetInterval(name, JsonUtil.Double(source["search_interval"]));
        var verify = VerifyOf(source);

        var results = new List<Book>();
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);
        var method = JsonUtil.Str(sconf["method"]).ToUpperInvariant();
        var param = JsonUtil.Str(sconf["param"]);
        var extra = ReadStringMap(sconf["extra"] as JsonObject);
        var bookHrefPattern = source["book_href_pattern"] is null ? null : JsonUtil.Str(source["book_href_pattern"]);

        foreach (var q in queries)
        {
            if (q.Length == 0) continue;
            try
            {
                var path = JsonUtil.Str(sconf["path"]);
                if (!path.StartsWith("http", StringComparison.Ordinal) && !path.StartsWith('/')) path = "/" + path;
                var searchUrl = path.StartsWith("http", StringComparison.Ordinal) ? path : baseUrl + path;

                string? html = null;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    if (method == "POST")
                    {
                        var data = new Dictionary<string, string> { [param] = q };
                        if (extra is not null)
                        {
                            foreach (var (key, value) in extra) data[key] = value;
                        }
                        html = Fetcher.Fetch(searchUrl, source: name, method: "POST", data: data,
                            encoding: charset, verify: verify);
                    }
                    else
                    {
                        var parameters = new Dictionary<string, string> { [param] = q };
                        if (extra is not null)
                        {
                            foreach (var (key, value) in extra) parameters[key] = value;
                        }
                        html = Fetcher.Fetch(searchUrl + "?" + UrlEncode(parameters), source: name,
                            encoding: charset, verify: verify);
                    }

                    if (html.Contains("搜索间隔") || html.Contains("操作频繁") || html.Contains("请稍后再"))
                    {
                        var match = ThrottleWait.Match(html);
                        var wait = match.Success
                            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) + 2
                            : 17;
                        status.Throttled = true;
                        Thread.Sleep(TimeSpan.FromSeconds(wait));
                        continue;
                    }
                    break;
                }

                var items = HtmlSearchParser.Parse(html ?? "", baseUrl, bookHrefPattern);
                var normQueries = queries.Where(x => x.Length > 0).Select(Fuzzy.Normalize).ToList();
                foreach (var item in items)
                {
                    if (seenUrls.Contains(item.Url)) continue;
                    if (!Relevant(item.Title, normQueries)) continue;
                    seenUrls.Add(item.Url);
                    var cover = (item.Cover ?? "").Trim();
                    if (cover.StartsWith('/')) cover = baseUrl + cover;
                    results.Add(new Book
                    {
                        Title = item.Title,
                        Author = "",
                        Url = item.Url,
                        Source = name,
                        Cover = cover,
                        Desc = item.Desc,
                    });
                }
                if (results.Count > 0) break;
            }
            catch (Exception ex)
            {
                status.Status = "error";
                status.Error = Truncate(ex.Message, 150);
                SourceFailureCache.Record(name);
                break;
            }
        }

        status.Count = results.Count;
        if (results.Count > 0) status.Status = "ok";
        else if (status.Status == "ok") status.Status = "empty";
        return results;
    }

    private List<Book> SearchSourceApi(JsonObject source, List<string> queries, SourceStatus status)
    {
        var conf = (JsonObject)source["api_rules"]!["search"]!;
        var name = JsonUtil.Str(source["name"]);
        var baseUrl = JsonUtil.Str(source["base"]).TrimEnd('/');
        var charset = source["charset"] is null ? "utf-8" : JsonUtil.Str(source["charset"]);
        var headers = ReadStringMap(source["headers"] as JsonObject);
        var verify = VerifyOf(source);
        var listPath = conf["list"] is null ? "$" : JsonUtil.Str(conf["list"]);
        var namePath = conf["name"] is null || !JsonUtil.Truthy(conf["name"]) ? null : JsonUtil.Str(conf["name"]);
        var authorPath = conf["author"] is null || !JsonUtil.Truthy(conf["author"]) ? null : JsonUtil.Str(conf["author"]);
        var coverPath = conf["cover"] is null || !JsonUtil.Truthy(conf["cover"]) ? null : JsonUtil.Str(conf["cover"]);
        var introPath = conf["intro"] is null || !JsonUtil.Truthy(conf["intro"]) ? null : JsonUtil.Str(conf["intro"]);
        var idPath = conf["id"] is null || !JsonUtil.Truthy(conf["id"]) ? null : JsonUtil.Str(conf["id"]);
        string urlTemplate;
        if (conf["book_url"] is not null && JsonUtil.Truthy(conf["book_url"])) urlTemplate = JsonUtil.Str(conf["book_url"]);
        else if (conf["url_tpl"] is not null && JsonUtil.Truthy(conf["url_tpl"])) urlTemplate = JsonUtil.Str(conf["url_tpl"]);
        else urlTemplate = "";

        var output = new List<Book>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var q in queries)
        {
            JsonNode? data;
            try
            {
                var url = JsonPathLite.RenderTemplate(JsonUtil.Str(conf["url"]),
                    new Dictionary<string, JsonNode?> { ["kw"] = JsonValue.Create(q) });
                var html = Fetcher.Fetch(url, source: name, encoding: charset, headers: headers, verify: verify);
                data = JsonNode.Parse(html);
            }
            catch
            {
                continue;
            }

            var listNode = JsonPathLite.Extract(data, listPath);
            var items = new List<JsonNode?>();
            if (listNode is JsonArray array) items.AddRange(array.Select(node => (JsonNode?)node));
            else if (listNode is JsonObject obj) items.Add(obj);

            foreach (var item in items)
            {
                try
                {
                    var bookName = (namePath is not null
                        ? JsonPathLite.PyStr(JsonPathLite.Extract(item, namePath))
                        : JsonPathLite.PyOrEmpty(item)).Trim();

                    var author = authorPath is null
                        ? ""
                        : JsonPathLite.PyOrEmpty(JsonPathLite.Extract(item, authorPath)).Trim();
                    var cover = coverPath is null
                        ? ""
                        : JsonPathLite.PyOrEmpty(JsonPathLite.Extract(item, coverPath)).Trim();
                    var desc = introPath is null
                        ? ""
                        : JsonPathLite.PyOrEmpty(JsonPathLite.Extract(item, introPath)).Trim();
                    var bid = idPath is null ? null : JsonPathLite.Extract(item, idPath);
                    var url = JsonPathLite.RenderTemplate(urlTemplate, new Dictionary<string, JsonNode?>
                    {
                        ["node"] = item,
                        ["id"] = bid,
                        ["kw"] = JsonValue.Create(q),
                    });
                    if (url.Length > 0 && !url.StartsWith("http", StringComparison.Ordinal)) url = baseUrl + url;
                    if (bookName.Length == 0 || url.Length == 0) continue;
                    if (!seen.Add(bookName + "|" + url)) continue;
                    output.Add(new Book
                    {
                        Title = bookName,
                        Author = author,
                        Url = url,
                        Source = name,
                        Cover = cover,
                        Desc = desc,
                    });
                }
                catch
                {
                    // 单条记录异常不影响其他结果（对齐 Python 的 per-item try/except）
                }
            }
        }

        status.Count = output.Count;
        status.Status = output.Count > 0 ? "ok" : "empty";
        return output;
    }

    private List<JsonObject> LoadEnabledSources()
    {
        var output = new List<JsonObject>();
        foreach (var node in _config.AllSources())
        {
            if (node is not JsonObject source) continue;
            var enabled = source.ContainsKey("enabled") ? JsonUtil.Truthy(source["enabled"]) : true;
            if (enabled) output.Add(source);
        }
        return output;
    }

    private static List<Book> Collect(
        List<Book> books,
        JsonObject meta,
        List<Book> allBooks,
        HashSet<string> allKeys,
        List<JsonObject> sourceMeta)
    {
        var added = new List<Book>();
        foreach (var book in books)
        {
            var cleaned = TitleClean.Clean(book.Title);
            if (cleaned.Length == 0) continue;
            var key = book.Source + "|" + cleaned;
            if (!allKeys.Add(key)) continue;
            book.RawTitle = book.Title;
            book.Title = cleaned;
            allBooks.Add(book);
            added.Add(book);
        }
        sourceMeta.Add(meta);
        return added;
    }

    private static bool Relevant(string title, List<string> normQueries)
    {
        if (normQueries.Count == 0) return true;
        var normalized = Fuzzy.Normalize(title);
        if (normalized.Length == 0) return false;
        foreach (var query in normQueries)
        {
            if (query.Length == 0) continue;
            if (normalized.Contains(query, StringComparison.Ordinal)) return true;
            if (normalized.Length <= 12 && query.Contains(normalized, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool? VerifyOf(JsonObject source)
    {
        if (!source.TryGetPropertyValue("verify_ssl", out var node)) return true;
        return node is null ? null : JsonUtil.Truthy(node);
    }

    private static Dictionary<string, string>? ReadStringMap(JsonObject? obj)
    {
        if (obj is null || obj.Count == 0) return null;
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in obj) output[key] = JsonUtil.Str(value);
        return output;
    }

    private static string UrlEncode(Dictionary<string, string> parameters)
    {
        return string.Join("&", parameters.Select(pair => QuotePlus(pair.Key) + "=" + QuotePlus(pair.Value)));
    }

    private static string QuotePlus(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var builder = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            var ch = (char)b;
            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-' or '~') builder.Append(ch);
            else if (ch == ' ') builder.Append('+');
            else builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    internal static string Truncate(string text, int length)
    {
        return text.Length <= length ? text : text[..length];
    }
}