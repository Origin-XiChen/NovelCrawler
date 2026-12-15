using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;

namespace NovelCrawler.Backend.Comic;

/// <summary>
/// Bun漫画 / G社（包子漫画新版，Astro 模板 + apikk.top 公开接口）。
/// 章节图片列表为自定义混淆串（J7r…nQ 包裹，字符表替换 + 7 字符分块奇偶反转 + base64url JSON）。
/// </summary>
public static class BunManga
{
    private const string ApiBase = "https://v2.apikk.top";
    private const string ImageHostLine2 = "https://c-nd2-1.6wm.top";
    private const string ImageHostDefault = "https://c-nd3-1.6wm.top";
    private const string SourceGroup = "bunmanhua";
    private const string Ua =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private static readonly string[] Bases = { "https://m.baozimh.one", "https://m.g-mh.org" };

    private const string SrcAlphabet = "_-9876543210abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string DstAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    private const string TokenPrefix = "J7r";
    private const string TokenSuffix = "nQ";
    private const string MarkerA = "kD";
    private const string MarkerB = "W4s";

    private static Dictionary<string, string> Headers(string baseUrl) => new(StringComparer.Ordinal)
    {
        ["User-Agent"] = Ua,
        ["Referer"] = baseUrl + "/",
        ["Accept-Language"] = "zh-CN,zh;q=0.9",
    };

    private static Dictionary<string, string> ApiHeaders(string referer) => new(StringComparer.Ordinal)
    {
        ["User-Agent"] = Ua,
        ["Referer"] = referer,
    };

    public static List<ComicSearchHit> Search(ComicHttp http, string keyword, int limit = 20)
    {
        Exception? last = null;
        foreach (var baseUrl in Bases)
        {
            try
            {
                var url = $"{baseUrl}/s?q={Uri.EscapeDataString(keyword ?? "")}";
                var response = http.Get(url, "GET", Headers(baseUrl), null, timeout: 20, retries: 1, group: SourceGroup);
                if (response.Status != 200) continue;
                var parser = new HtmlParser();
                var document = parser.ParseDocument(response.Text);
                var output = new List<ComicSearchHit>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var anchor in document.QuerySelectorAll("div.cardlist a[href^='/manga/']"))
                {
                    var href = (anchor.GetAttribute("href") ?? "").Trim();
                    var slug = href.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                    if (slug.Length == 0 || !seen.Add(slug)) continue;
                    var title = anchor.QuerySelector("h3.cardtitle")?.TextContent.Trim() ?? "";
                    var img = anchor.QuerySelector("img");
                    if (title.Length == 0 && img is not null) title = (img.GetAttribute("alt") ?? "").Trim();
                    var cover = (img?.GetAttribute("src") ?? img?.GetAttribute("data-src") ?? "").Trim();
                    if (title.Length == 0) title = slug;
                    output.Add(new ComicSearchHit(slug, title, cover, "zh", ""));
                    if (output.Count >= Math.Max(1, limit)) break;
                }
                if (output.Count > 0) return output;
                last = new ComicSourceException("Bun漫画 搜索无结果");
            }
            catch (Exception ex) when (ex is ComicHttpException or HttpRequestException or TaskCanceledException or IOException)
            {
                last = ex;
            }
        }
        if (last is null) return new List<ComicSearchHit>();
        throw new ComicSourceException($"Bun漫画 搜索失败: {last.Message}");
    }

    public static List<ComicChapterHit> Chapters(ComicHttp http, string comicId)
    {
        var slug = (comicId ?? "").Trim().Trim('/');
        if (slug.Length == 0) throw new ComicSourceException("Bun漫画 缺少漫画 ID");
        Exception? last = null;
        foreach (var baseUrl in Bases)
        {
            try
            {
                var page = http.Get($"{baseUrl}/manga/{Uri.EscapeDataString(slug)}", "GET", Headers(baseUrl),
                    null, timeout: 20, retries: 1, group: SourceGroup);
                if (page.Status != 200) continue;
                var match = Regex.Match(page.Text, "data-mid=\"(\\d+)\"");
                if (!match.Success)
                {
                    last = new ComicSourceException("Bun漫画 详情页缺少漫画编号");
                    continue;
                }
                var mid = match.Groups[1].Value;
                var api = http.Get($"{ApiBase}/api/manga/get?mid={mid}&mode=all", "GET",
                    ApiHeaders(baseUrl + "/"), null, timeout: 20, retries: 1, group: SourceGroup);
                if (api.Status != 200) throw new ComicHttpException($"Bun漫画 目录接口 HTTP {api.Status}", api.Status);
                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(api.Text);
                }
                catch (JsonException ex)
                {
                    throw new ComicSourceException("Bun漫画 目录接口返回非 JSON: " + ex.Message);
                }
                var chapters = (node?["data"] as JsonObject)?["chapters"] as JsonArray;
                if (chapters is null) throw new ComicSourceException("Bun漫画 目录接口缺少 chapters");
                var output = new List<ComicChapterHit>();
                foreach (var item in chapters)
                {
                    if (item is not JsonObject chapter) continue;
                    var id = JsonUtil.Str(chapter["id"]);
                    var attrs = chapter["attributes"] as JsonObject;
                    var title = JsonUtil.Str(attrs?["title"]).Trim();
                    if (id.Length == 0 || title.Length == 0) continue;
                    output.Add(new ComicChapterHit($"{mid}:{id}", title, "", title, "zh"));
                }
                if (output.Count == 0) throw new ComicSourceException("Bun漫画 目录为空");
                return output;
            }
            catch (Exception ex) when (ex is ComicHttpException or HttpRequestException or TaskCanceledException
                                           or IOException or ComicSourceException)
            {
                last = ex;
            }
        }
        throw new ComicSourceException($"Bun漫画 目录获取失败: {last?.Message ?? "无响应"}");
    }

    public static List<string> Pages(ComicHttp http, string comicId, string epId)
    {
        var parts = (epId ?? "").Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out _) || !int.TryParse(parts[1], out _))
        {
            throw new ComicSourceException("Bun漫画 章节标识非法");
        }
        var api = http.Get($"{ApiBase}/api/v2/chapter/getinfo?m={parts[0]}&c={parts[1]}", "GET",
            ApiHeaders("https://m.baozimh.one/"), null, timeout: 20, retries: 2, group: SourceGroup);
        if (api.Status != 200) throw new ComicHttpException($"Bun漫画 章节接口 HTTP {api.Status}", api.Status);
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(api.Text);
        }
        catch (JsonException ex)
        {
            throw new ComicSourceException("Bun漫画 章节接口返回非 JSON: " + ex.Message);
        }
        var info = (node?["data"] as JsonObject)?["info"] as JsonObject;
        var images = info?["images"] as JsonObject;
        var token = JsonUtil.Str(images?["images"]);
        if (token.Length == 0) throw new ComicSourceException("Bun漫画 章节接口缺少图片数据");
        var line = JsonUtil.Int(images?["line"], 1);
        var items = DecodeImages(token);
        var host = line == 2 ? ImageHostLine2 : ImageHostDefault;
        var ordered = items
            .Select(node => (Node: node, Order: JsonUtil.Int(node["order"], int.MaxValue)))
            .OrderBy(pair => pair.Order)
            .Select(pair => JsonUtil.Str(pair.Node["url"]).Trim())
            .Where(url => url.Length > 0)
            .Select(url => url.StartsWith("http", StringComparison.Ordinal) ? url
                : url.StartsWith("/", StringComparison.Ordinal) ? host + url : host + "/" + url)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ordered.Count == 0) throw new ComicSourceException("Bun漫画 图片列表为空");
        return ordered;
    }

    /// <summary>解码章节图片混淆串 → 图片条目数组（每项含 url/order）。</summary>
    internal static List<JsonObject> DecodeImages(string token)
    {
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal) ||
            !token.EndsWith(TokenSuffix, StringComparison.Ordinal))
        {
            throw new ComicSourceException("Bun漫画 图片数据格式不匹配");
        }
        var inner = token[TokenPrefix.Length..^TokenSuffix.Length];
        var remain = inner.Length - MarkerA.Length - MarkerB.Length;
        if (remain <= 0) throw new ComicSourceException("Bun漫画 图片数据过短");
        var groupSize = remain / 3;
        var sizeA = (remain - groupSize) / 2;
        var sizeB = remain - groupSize - sizeA;
        var partA = inner[..sizeA];
        if (inner.Substring(sizeA, MarkerA.Length) != MarkerA)
        {
            throw new ComicSourceException("Bun漫画 图片数据校验失败(kD)");
        }
        var partB = inner.Substring(sizeA + MarkerA.Length, sizeB);
        var markerStart = sizeA + MarkerA.Length + sizeB;
        if (inner.Substring(markerStart, MarkerB.Length) != MarkerB)
        {
            throw new ComicSourceException("Bun漫画 图片数据校验失败(W4s)");
        }
        var partC = inner[(markerStart + MarkerB.Length)..];
        if (partC.Length != groupSize) throw new ComicSourceException("Bun漫画 图片数据长度校验失败");

        var combined = partC + partA + partB;
        var mapped = new StringBuilder(combined.Length);
        foreach (var ch in combined)
        {
            var index = SrcAlphabet.IndexOf(ch);
            if (index < 0) throw new ComicSourceException("Bun漫画 图片数据含非法字符");
            mapped.Append(DstAlphabet[index]);
        }
        var shuffled = mapped.ToString();
        var unshuffled = new StringBuilder(shuffled.Length);
        for (var offset = 0; offset < shuffled.Length; offset += 7)
        {
            var length = Math.Min(7, shuffled.Length - offset);
            var group = shuffled.Substring(offset, length);
            if ((offset / 7) % 2 == 1)
            {
                var chars = group.ToCharArray();
                Array.Reverse(chars);
                unshuffled.Append(chars);
            }
            else
            {
                unshuffled.Append(group);
            }
        }
        var text = unshuffled.ToString();
        var pad = (4 - text.Length % 4) % 4;
        if (pad > 0) text += new string('=', pad);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/'));
        }
        catch (FormatException ex)
        {
            throw new ComicSourceException("Bun漫画 图片数据解码失败: " + ex.Message);
        }
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(Encoding.UTF8.GetString(bytes));
        }
        catch (JsonException ex)
        {
            throw new ComicSourceException("Bun漫画 图片数据不是合法 JSON: " + ex.Message);
        }
        if (parsed is not JsonArray array) throw new ComicSourceException("Bun漫画 图片数据不是数组");
        return array.OfType<JsonObject>().Select(item => (JsonObject)item.DeepClone()).ToList();
    }
}
