using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using NovelCrawler.Backend.Search;

namespace NovelCrawler.Backend.Comic;

public sealed class ComicSourceException : Exception
{
    public ComicSourceException(string message) : base(message)
    {
    }
}

public sealed record ComicSearchHit(string Id, string Title, string Cover, string Lang, string Desc);

public sealed record ComicChapterHit(string Id, string Title, string Volume, string Chapter, string Lang);

/// <summary>
/// 内置 Cimoc 漫画源规则（由 novel/comic_cimoc.py 的 RULES 导出为嵌入资源）。
/// 解析逻辑移植自 Haleydu/Cimoc（GPL-3.0，与本项目同许可证）及社区维护规则；
/// 每条规则可用 origin 字段标注来源文件与提交，规则导入/源列表会一并展示。
/// </summary>
public static class CimocRules
{
    private static readonly Lazy<IReadOnlyDictionary<string, JsonObject>> Cache =
        new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyDictionary<string, JsonObject> All => Cache.Value;

    private static IReadOnlyDictionary<string, JsonObject> Load()
    {
        var assembly = typeof(CimocRules).Assembly;
        using var stream = assembly.GetManifestResourceStream("NovelCrawler.Backend.Resources.comic_rules.json");
        var output = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (stream is null) return output;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (JsonNode.Parse(reader.ReadToEnd()) is not JsonObject rules) return output;
        foreach (var (key, value) in rules)
        {
            if (value is JsonObject rule) output[key] = rule;
        }
        return output;
    }
}

/// <summary>
/// Cimoc 规则解释器，对齐 novel/comic_cimoc.py 的 CimocSource：
/// selector(json/regex/lazy/base64_json) 解析、{kw}/{cid}/{ep}/{base} 模板、域名候选轮换。
/// </summary>
public sealed class CimocSource
{
    private static readonly Regex FormatToken = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    private readonly JsonObject _rule;
    private readonly ComicHttp _http;
    private readonly List<string> _candidates;
    private int _candidateIndex;

    public CimocSource(JsonObject rule, ComicHttp http)
    {
        _rule = rule;
        _http = http;
        var baseUrl = JsonUtil.Str(rule["base"]);
        _candidates = new List<string> { baseUrl };
        if (rule["base_candidates"] is JsonArray extra)
        {
            foreach (var item in extra)
            {
                var candidate = JsonUtil.Str(item);
                if (candidate.Length > 0 && candidate != baseUrl) _candidates.Add(candidate);
            }
        }
    }

    public JsonObject Rule => _rule;

    public string Key => JsonUtil.Str(_rule["key"]);

    public string Name => JsonUtil.Str(_rule["name"]);

    public bool Enabled => _rule["enabled"] is null || JsonUtil.Truthy(_rule["enabled"]);

    public string Base => _candidates.Count == 0 ? "" : _candidates[_candidateIndex];

    public string Referer => JsonUtil.Str(_rule["referer"]);

    private bool RotateBase()
    {
        if (_candidateIndex + 1 >= _candidates.Count) return false;
        _candidateIndex++;
        return true;
    }

    private ComicResponse Request(JsonObject conf, IReadOnlyDictionary<string, object?> ctx)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["User-Agent"] = ComicHttp.DefaultUserAgent,
        };
        if (_rule["headers"] is JsonObject ruleHeaders)
        {
            foreach (var (key, value) in ruleHeaders)
            {
                headers[key] = JsonUtil.Str(value);
            }
        }
        if (conf["headers"] is JsonObject confHeaders)
        {
            foreach (var (key, value) in confHeaders)
            {
                headers[Format(key, ctx)] = Format(JsonUtil.Str(value), ctx);
            }
        }

        var urlCtx = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in ctx) urlCtx[key] = value;
        urlCtx["base"] = Base;

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (conf["params"] is JsonObject confParams)
        {
            foreach (var (key, value) in confParams)
            {
                parameters[key] = Format(JsonUtil.Str(value), urlCtx);
            }
        }

        var method = JsonUtil.Str(conf["method"]);
        if (method.Length == 0) method = "GET";
        var isPost = method == "POST";

        Exception? last = null;
        for (var attempt = 0; attempt < Math.Max(1, _candidates.Count); attempt++)
        {
            var url = Format(JsonUtil.Str(conf["url"]), urlCtx);
            try
            {
                var response = isPost
                    ? _http.Get(url, "POST", headers, parameters.Count > 0 ? parameters : null, timeout: 20, retries: 2)
                    : _http.Get(url, "GET", headers, null, timeout: 20, retries: 2,
                        query: parameters.Count > 0 ? parameters : null);
                if (response.Status != 200)
                {
                    throw new ComicSourceException($"{Name} 请求失败 HTTP {response.Status}");
                }
                return response;
            }
            catch (ComicSourceException)
            {
                throw;
            }
            catch (ComicHttpException ex) when (!ShouldRotate(ex))
            {
                throw;
            }
            catch (ComicHttpException ex)
            {
                last = ex;
                if (!RotateBase()) throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                           or ArgumentException)
            {
                last = ex;
                if (!RotateBase()) throw;
            }
        }
        throw last is null
            ? new ComicSourceException($"{Name} 请求失败")
            : new ComicSourceException($"{Name} 请求失败: {last.Message}");
    }

    // Python 侧：_get 把 4xx 转成 requests.HTTPError（RequestException → 轮换域名），
    // 429/503/5xx 是 RuntimeError（不轮换）。
    private static bool ShouldRotate(ComicHttpException ex) =>
        ex.Status == 0 || (ex.Status is >= 400 and < 500 and not 429);

    public List<ComicSearchHit> Search(string keyword, int limit = 20)
    {
        if (_rule["search"] is not JsonObject conf) throw new ComicSourceException($"{Name} 缺少 search 配置");
        var response = Request(conf, new Dictionary<string, object?> { ["kw"] = keyword });
        var parse = conf["parse"] as JsonObject ?? new JsonObject();
        var type = ParseType(parse);
        var items = type switch
        {
            "json" => ParseJsonList(response.Text, parse),
            "selector" => ParseSelectorList(response.Text, parse),
            _ => new List<Dictionary<string, string>>(),
        };

        var idRegex = JsonUtil.Str((parse["fields"] as JsonObject)?["id_regex"]);
        Regex? idPattern = idRegex.Length > 0 ? new Regex(idRegex) : null;
        var output = new List<ComicSearchHit>();
        foreach (var item in items.Take(Math.Max(0, limit)))
        {
            if (idPattern is not null && item.TryGetValue("id", out var rawId))
            {
                var match = idPattern.Match(rawId);
                if (match.Success)
                {
                    item["id"] = match.Groups.Count > 1 ? match.Groups[1].Value : match.Groups[0].Value;
                }
            }
            output.Add(new ComicSearchHit(
                Get(item, "id"),
                Get(item, "title"),
                Abs(Get(item, "cover")),
                "zh",
                Get(item, "desc")));
        }
        return output;
    }

    public List<ComicChapterHit> Chapters(string comicId)
    {
        if (_rule["toc"] is not JsonObject conf) throw new ComicSourceException($"{Name} 缺少 toc 配置");

        if (conf["pager"] is JsonObject pager)
        {
            var items = new List<Dictionary<string, string>>();
            var page = 1;
            var maxPages = JsonUtil.Int(pager["max_pages"], 100);
            while (page <= maxPages)
            {
                var pagerConf = new JsonObject
                {
                    ["url"] = pager["url"]?.DeepClone(),
                    ["method"] = "POST",
                    ["headers"] = pager["headers"]?.DeepClone(),
                };
                var response = Request(pagerConf,
                    new Dictionary<string, object?> { ["cid"] = comicId, ["page"] = page });
                var parse = pager["parse"] as JsonObject ?? new JsonObject();
                var pageItems = ParseSelectorList(response.Text, parse);
                if (pageItems.Count == 0) break;
                items.AddRange(pageItems);
                page++;
            }
            if (JsonUtil.Truthy(pager["reverse"])) items.Reverse();
            return items.Select(MapChapter).ToList();
        }

        var tocResponse = Request(conf, new Dictionary<string, object?> { ["cid"] = comicId });
        var tocParse = conf["parse"] as JsonObject ?? new JsonObject();
        var type = ParseType(tocParse);
        List<Dictionary<string, string>> tocItems;
        if (type == "json") tocItems = ParseJsonList(tocResponse.Text, tocParse);
        else if (type == "selector") tocItems = ParseSelectorList(tocResponse.Text, tocParse);
        else return new List<ComicChapterHit>();

        return tocItems
            .Where(item => Get(item, "title").Trim().Length > 0)
            .Select(MapChapter)
            .ToList();
    }

    public List<string> Pages(string comicId, string epId)
    {
        if (_rule["pages"] is not JsonObject conf) throw new ComicSourceException($"{Name} 缺少 pages 配置");
        var parse = conf["parse"] as JsonObject ?? new JsonObject();
        var type = ParseType(parse);
        if (type == "js") throw new ComicSourceException($"{Name} 图片地址经 JS 混淆,此源暂不可用");
        if (type == "lazy") return DedupUrls(PagesLazy(comicId, epId, conf));

        var response = Request(conf, new Dictionary<string, object?> { ["cid"] = comicId, ["ep"] = epId });
        var html = response.Text;

        if (type == "base64_json") return DedupUrls(ParseBase64Json(html, parse));

        var jsonPattern = JsonUtil.Str(parse["json_regex"]);
        if (jsonPattern.Length > 0)
        {
            var match = new Regex(jsonPattern, RegexOptions.Singleline).Match(html);
            if (match.Success)
            {
                JsonNode? urls;
                try
                {
                    urls = JsonNode.Parse(match.Groups[1].Value);
                }
                catch (JsonException)
                {
                    return new List<string>();
                }
                var output = new List<string>();
                if (urls is JsonArray array)
                {
                    foreach (var item in array)
                    {
                        var text = JsonPathLite.PyStr(item);
                        if (text.StartsWith("http", StringComparison.Ordinal)) output.Add(text);
                    }
                }
                return DedupUrls(output);
            }
        }

        if (type == "url_regex")
        {
            var output = new List<string>();
            foreach (Match match in new Regex(JsonUtil.Str(parse["url_regex"])).Matches(html))
            {
                var url = PyStrip(FindAllValue(match)).Replace("&amp;", "&");
                if (url.StartsWith("http", StringComparison.Ordinal)) output.Add(url);
            }
            return DedupUrls(ApplyFilters(output, parse));
        }

        if (type == "regex")
        {
            var groupIndex = JsonUtil.Int(parse["list_group"], 0);
            var output = new List<string>();
            foreach (Match match in new Regex(JsonUtil.Str(parse["url_regex"])).Matches(html))
            {
                var raw = match.Groups.Count > 2 && groupIndex < match.Groups.Count
                    ? match.Groups[groupIndex].Value
                    : FindAllValue(match);
                var url = PyStrip(raw).Replace("\\/", "/").Replace("&amp;", "&");
                if (url.StartsWith("http", StringComparison.Ordinal)) output.Add(url);
            }
            return DedupUrls(ApplyFilters(output, parse));
        }

        return new List<string>();
    }

    private List<string> PagesLazy(string comicId, string epId, JsonObject conf)
    {
        var baseUrl = Format(JsonUtil.Str(conf["url"]),
            new Dictionary<string, object?> { ["cid"] = comicId, ["ep"] = epId, ["base"] = Base });
        var ruleHeaders = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_rule["headers"] is JsonObject rawHeaders)
        {
            foreach (var (key, value) in rawHeaders) ruleHeaders[key] = JsonUtil.Str(value);
        }
        IReadOnlyDictionary<string, string>? headers = ruleHeaders.Count > 0 ? ruleHeaders : null;

        var first = _http.GetPlain(baseUrl, headers);
        if (first is null) throw new ComicSourceException($"{Name} 图片列表首页拉取失败");
        var html = first.Text;

        var maxPage = 1;
        var pagerPattern = JsonUtil.Str(conf["lazy_pager"]);
        if (pagerPattern.Length > 0)
        {
            foreach (Match match in new Regex(pagerPattern).Matches(html))
            {
                if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var pageNumber))
                {
                    maxPage = Math.Max(maxPage, pageNumber);
                }
            }
        }
        var pageCap = JsonUtil.Int(conf["max_pages"], 120);
        maxPage = Math.Min(maxPage, pageCap);

        var selectorParts = JsonUtil.Str(conf["page_selector"]).Split('|');
        var attrText = conf.ContainsKey("page_attr") ? JsonUtil.Str(conf["page_attr"]) : "src";
        var attrs = attrText.Split('|');
        var imgPattern = new Regex(
            "<img[^>]*\\b(?:" + string.Join("|", attrs) + ")\\s*=\\s*[\"']([^\"']+)[\"']",
            RegexOptions.IgnoreCase);

        var output = new List<string>();
        var missing = new List<int>();
        for (var page = 1; page <= maxPage; page++)
        {
            string? pageHtml = page == 1 ? html : null;
            if (pageHtml is null)
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var response = _http.GetPlain($"{baseUrl}?p={page}", headers);
                    if (response is not null && response.Status == 200)
                    {
                        pageHtml = response.Text;
                        break;
                    }
                    Thread.Sleep(TimeSpan.FromSeconds(1.2 * (attempt + 1)));
                }
            }
            if (pageHtml is null)
            {
                missing.Add(page);
                continue;
            }
            var src = "";
            foreach (var _ in selectorParts)
            {
                var match = imgPattern.Match(pageHtml);
                if (match.Success)
                {
                    src = match.Groups[1].Value;
                    break;
                }
            }
            if (src.Length > 0)
            {
                if (src.StartsWith("//", StringComparison.Ordinal)) src = "https:" + src;
                output.Add(src);
            }
        }
        if (missing.Count > 0)
        {
            throw new ComicSourceException(
                $"{Name} 分页拉取失败 {missing.Count} 页: [{string.Join(", ", missing.Take(10))}]");
        }
        return output;
    }

    private List<Dictionary<string, string>> ParseJsonList(string html, JsonObject conf)
    {
        string block;
        if (JsonUtil.Truthy(conf["json_direct"]))
        {
            block = html;
        }
        else
        {
            var pattern = JsonUtil.Str(conf["json_regex"]);
            var match = new Regex(pattern, RegexOptions.Singleline).Match(html);
            if (!match.Success) return new List<Dictionary<string, string>>();
            block = match.Groups[1].Value;
        }

        JsonNode? data;
        try
        {
            data = JsonNode.Parse(block);
        }
        catch (JsonException)
        {
            return new List<Dictionary<string, string>>();
        }

        JsonNode? listPath = null;
        if (JsonUtil.Truthy(conf["list_path"])) listPath = conf["list_path"];
        else if (JsonUtil.Truthy(conf["list"])) listPath = JsonValue.Create("$");
        var items = listPath is null ? data : JsonPath(data, JsonUtil.Str(listPath));
        if (items is not JsonArray array) return new List<Dictionary<string, string>>();

        var fields = conf["fields"] as JsonObject ?? new JsonObject();
        var output = new List<Dictionary<string, string>>();
        foreach (var node in array)
        {
            var record = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (field, path) in fields)
            {
                if (field == "cover_prefix") continue;
                var value = JsonPath(node, JsonUtil.Str(path));
                if (value is not null) record[field] = JsonPathLite.PyStr(value);
            }
            if (fields.ContainsKey("cover_prefix") && record.TryGetValue("cover", out var cover) && cover.Length > 0)
            {
                record["cover"] = JsonUtil.Str(fields["cover_prefix"]) + cover;
            }
            var tagPath = JsonUtil.Str(conf["tag_path"]);
            if (tagPath.Length > 0)
            {
                var tag = JsonPath(node, tagPath);
                if (tag is not null) record["tag"] = JsonPathLite.PyStr(tag);
            }
            foreach (var field in record.Keys.ToList())
            {
                if (record[field].Contains('{')) record[field] = Format(record[field], record);
            }
            if (record.TryGetValue("id", out var id) && id.Length > 0) output.Add(record);
        }
        return output;
    }

    private static List<Dictionary<string, string>> ParseSelectorList(string html, JsonObject conf)
    {
        var selector = JsonUtil.Str(conf["selector"]);
        if (selector.Trim().Length == 0) return new List<Dictionary<string, string>>();
        var document = new HtmlParser().ParseDocument(html);
        var items = new List<Dictionary<string, string>>();
        var fields = conf["fields"] as JsonObject ?? new JsonObject();
        foreach (var element in document.QuerySelectorAll(selector))
        {
            var record = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (field, spec) in fields)
            {
                record[field] = SelectorField(element, JsonUtil.Str(spec));
            }
            if (record.TryGetValue("id", out var id) && id.Length > 0) items.Add(record);
        }

        if (conf["title_replace"] is JsonArray replacements)
        {
            foreach (var replacement in replacements)
            {
                if (replacement is not JsonArray pair || pair.Count < 2) continue;
                var pattern = new Regex(JsonUtil.Str(pair[0]));
                var target = JsonUtil.Str(pair[1]);
                foreach (var record in items)
                {
                    if (record.TryGetValue("title", out var title))
                    {
                        record["title"] = pattern.Replace(title, target).Trim();
                    }
                }
            }
        }

        var sortBy = JsonUtil.Str(conf["sort_by"]);
        if (sortBy.Length > 0)
        {
            items = items.OrderBy(record => SortKey(record, sortBy)).ToList();
        }
        if (JsonUtil.Truthy(conf["reverse"])) items.Reverse();
        return items;
    }

    private static long SortKey(Dictionary<string, string> record, string field)
    {
        var value = Get(record, field);
        var digits = value.TrimStart('-');
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return 0;
        return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;
    }

    private static string SelectorField(IElement element, string spec)
    {
        spec = spec.Trim();
        var space = spec.IndexOf(' ');
        var head = space >= 0 ? spec[..space] : spec;
        var rest = space >= 0 ? spec[(space + 1)..] : "";
        if (rest.Length > 0 && head is not ("attr:" or "text" or "split_href"))
        {
            var sub = head.Length > 0 ? element.QuerySelector(head) : null;
            if (sub is not null) element = sub;
            spec = rest;
        }

        if (spec.StartsWith("attr:", StringComparison.Ordinal))
        {
            foreach (var raw in spec[5..].Split('|'))
            {
                var attribute = raw.Trim();
                if (attribute.Length == 0 || attribute.StartsWith("attr:", StringComparison.Ordinal)) continue;
                var value = element.GetAttribute(attribute) ?? "";
                if (value.Length > 0) return value;
            }
            return "";
        }
        if (spec == "text") return CollectText(element);

        if (spec.StartsWith("split_href:", StringComparison.Ordinal))
        {
            var index = int.TryParse(spec["split_href:".Length..], NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            var href = element.GetAttribute("href") ?? "";
            var parts = href.Split('/').Where(part => part.Length > 0).ToList();
            if (index < 0) index += parts.Count;
            if (index < 0 || index >= parts.Count) return "";
            return parts[index].Replace(".html", "");
        }

        if (spec.StartsWith("regex:", StringComparison.Ordinal))
        {
            var match = new Regex(spec[6..]).Match(element.OuterHtml);
            if (match.Success)
            {
                return match.Groups.Count > 1 ? match.Groups[1].Value : match.Groups[0].Value;
            }
            return "";
        }
        return "";
    }

    private static string CollectText(INode node)
    {
        var builder = new StringBuilder();
        AppendText(node, builder);
        return Whitespace.Replace(builder.ToString(), " ").Trim();
    }

    private static void AppendText(INode node, StringBuilder builder)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    if (builder.Length > 0) builder.Append(' ');
                    builder.Append(text.Data);
                    break;
                case IComment comment:
                    if (builder.Length > 0) builder.Append(' ');
                    builder.Append(comment.Data);
                    break;
                case IElement:
                    AppendText(child, builder);
                    break;
            }
        }
    }

    private static List<string> ParseBase64Json(string html, JsonObject parse)
    {
        var host = new Regex(JsonUtil.Str(parse["host_re"])).Match(html);
        var imgData = new Regex(JsonUtil.Str(parse["img_re"]), RegexOptions.Singleline).Match(html);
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

        var pre = new Regex(JsonUtil.Str(parse["pre_re"])).Match(html);
        var preText = pre.Success ? pre.Groups[1].Value : "";
        var output = new List<string>();
        if (array is not JsonArray items) return output;
        foreach (var item in items)
        {
            if (item is not JsonObject obj) continue;
            if (!obj.TryGetPropertyValue("img", out var img) || !JsonUtil.Truthy(img)) continue;
            output.Add(host.Groups[1].Value + preText + JsonPathLite.PyStr(img));
        }
        return output;
    }

    private static List<string> ApplyFilters(List<string> urls, JsonObject parse)
    {
        if (parse["url_exclude"] is JsonArray excludes)
        {
            var needles = excludes.Select(JsonUtil.Str).Where(text => text.Length > 0).ToList();
            if (needles.Count > 0)
            {
                urls = urls.Where(url => !needles.Any(url.Contains)).ToList();
            }
        }
        if (parse["url_replace"] is JsonArray replace && replace.Count >= 2)
        {
            var oldValue = JsonUtil.Str(replace[0]);
            var newValue = JsonUtil.Str(replace[1]);
            urls = urls.Select(url => url.Replace(oldValue, newValue)).ToList();
        }
        return urls;
    }

    private static List<string> DedupUrls(IEnumerable<string> urls)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();
        foreach (var url in urls)
        {
            if (url.Length > 0 && seen.Add(url)) output.Add(url);
        }
        return output;
    }

    private static string FindAllValue(Match match) =>
        match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;

    /// <summary>Python str.strip(" '\"")：去两端空格/单引号/双引号。</summary>
    private static string PyStrip(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && text[start] is ' ' or '\'' or '"') start++;
        while (end > start && text[end - 1] is ' ' or '\'' or '"') end--;
        return text[start..end];
    }

    private static JsonNode? JsonPath(JsonNode? node, string path)
    {
        if (string.IsNullOrEmpty(path)) return node;
        var trimmed = path.Trim();
        if (trimmed == "$") return node;
        if (!trimmed.StartsWith("$.", StringComparison.Ordinal)) trimmed = "$." + trimmed;
        var current = node;
        foreach (var part in trimmed[2..].Split('.'))
        {
            if (current is null) return null;
            if (current is JsonArray array)
            {
                if (!int.TryParse(part.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                        out var index))
                {
                    return null;
                }
                if (index < 0) index += array.Count;
                if (index < 0 || index >= array.Count) return null;
                current = array[index];
            }
            else if (current is JsonObject obj)
            {
                current = obj.TryGetPropertyValue(part, out var value) ? value : null;
            }
            else
            {
                return null;
            }
        }
        return current;
    }

    private static string Format(string? template, IReadOnlyDictionary<string, object?> ctx)
    {
        if (string.IsNullOrEmpty(template)) return template ?? "";
        return FormatToken.Replace(template, match =>
        {
            if (!ctx.TryGetValue(match.Groups[1].Value, out var value) || value is null) return "";
            return value switch
            {
                string text => text,
                bool flag => flag ? "True" : "False",
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? "",
            };
        });
    }

    private static string Format(string template, IReadOnlyDictionary<string, string> ctx)
    {
        if (string.IsNullOrEmpty(template)) return template;
        return FormatToken.Replace(template, match =>
            ctx.TryGetValue(match.Groups[1].Value, out var value) ? value : "");
    }

    private static string ParseType(JsonObject parse)
    {
        var type = JsonUtil.Str(parse["type"]);
        return type.Length == 0 ? "selector" : type;
    }

    private static string Get(Dictionary<string, string> record, string key) =>
        record.TryGetValue(key, out var value) ? value : "";

    private static ComicChapterHit MapChapter(Dictionary<string, string> item) =>
        new(Get(item, "id"), Get(item, "title"), Get(item, "tag"), Get(item, "chapter"), "zh");

    private string Abs(string href)
    {
        if (href.Length == 0) return "";
        if (href.StartsWith("http", StringComparison.Ordinal)) return href;
        if (href.StartsWith("//", StringComparison.Ordinal)) return "https:" + href;
        return Base.TrimEnd('/') + "/" + href.TrimStart('/');
    }
}