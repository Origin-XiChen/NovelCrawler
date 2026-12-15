using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;

namespace NovelCrawler.Backend.Comic;

/// <summary>
/// 咚漫漫画（dongmanmanhua.cn）。
/// 解析逻辑移植自 Haleydu/Cimoc（GPL-3.0，与本项目同许可证）
/// app/src/main/java/com/haleydu/cimoc/source/WebtoonDongManManHua.java @ 891eb3f7。
/// 搜索/详情为静态 HTML；目录 `ul#_listUl > li > a` 通过 `div.paginate > a` 分页，
/// 章节图片在 `div#_imageList img[data-url]`。
/// </summary>
public static class DongManManHua
{
    private const string BaseUrl = "https://www.dongmanmanhua.cn";
    private const string SourceGroup = "dongmanmanhua";
    private const string Ua =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
    private const int MaxTocPages = 60;

    private static Dictionary<string, string> Headers(string? referer = null) => new(StringComparer.Ordinal)
    {
        ["User-Agent"] = Ua,
        ["Referer"] = referer ?? BaseUrl + "/",
        ["Accept-Language"] = "zh-CN,zh;q=0.9",
    };

    private static string Absolute(string href)
    {
        href = (href ?? "").Trim();
        if (href.Length == 0) return "";
        if (href.StartsWith("//", StringComparison.Ordinal)) return "https:" + href;
        if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return href;
        if (href.StartsWith('/')) return BaseUrl + href;
        return BaseUrl + "/" + href;
    }

    private static string NormalizeText(string? text) =>
        Regex.Replace(text ?? "", @"\s+", " ").Trim();

    public static List<ComicSearchHit> Search(ComicHttp http, string keyword, int limit = 20)
    {
        var url = $"{BaseUrl}/search/?keyword={Uri.EscapeDataString(keyword ?? "")}";
        var response = http.Get(url, "GET", Headers(), null, timeout: 20, retries: 2, group: SourceGroup);
        if (response.Status != 200) throw new ComicSourceException($"咚漫漫画 搜索失败 HTTP {response.Status}");
        var parser = new HtmlParser();
        var document = parser.ParseDocument(response.Text);
        var output = new List<ComicSearchHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in document.QuerySelectorAll(".card_wrap.search .card_lst > li > a, .card_wrap.search ul.card_lst li a"))
        {
            var href = (anchor.GetAttribute("href") ?? "").Trim();
            var match = Regex.Match(href, @"title_?no=(\d+)", RegexOptions.IgnoreCase);
            if (!match.Success || !seen.Add(match.Groups[1].Value)) continue;
            var title = NormalizeText(anchor.QuerySelector("div.info > p.subj, p.subj")?.TextContent);
            var image = anchor.QuerySelector("img");
            var cover = (image?.GetAttribute("src") ?? image?.GetAttribute("data-src") ?? "").Trim();
            if (cover.StartsWith("//", StringComparison.Ordinal)) cover = "https:" + cover;
            if (title.Length == 0) title = (image?.GetAttribute("alt") ?? "").Trim();
            if (title.Length == 0) title = match.Groups[1].Value;
            var author = NormalizeText(anchor.QuerySelector("div.info > p.author, p.author")?.TextContent);
            output.Add(new ComicSearchHit(match.Groups[1].Value, title, cover, "zh", author));
            if (output.Count >= Math.Max(1, limit)) break;
        }
        return output;
    }

    public static List<ComicChapterHit> Chapters(ComicHttp http, string comicId)
    {
        var id = (comicId ?? "").Trim().Trim('/');
        if (id.Length == 0) throw new ComicSourceException("咚漫漫画 缺少漫画 ID");
        var firstUrl = $"{BaseUrl}/episodeList?titleNo={Uri.EscapeDataString(id)}";
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        queue.Enqueue(firstUrl);
        visited.Add(firstUrl);

        var collected = new List<(string Path, string Title, string Key, int Sequence)>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var pagesFetched = 0;
        while (queue.Count > 0 && pagesFetched < MaxTocPages)
        {
            var pageUrl = queue.Dequeue();
            pagesFetched++;
            var response = http.Get(pageUrl, "GET", Headers(), null, timeout: 20, retries: 2, group: SourceGroup);
            if (response.Status != 200)
            {
                if (pagesFetched == 1) throw new ComicSourceException($"咚漫漫画 目录获取失败 HTTP {response.Status}");
                continue;
            }
            var parser = new HtmlParser();
            var document = parser.ParseDocument(response.Text);
            foreach (var anchor in document.QuerySelectorAll("ul#_listUl > li > a[href]"))
            {
                var href = (anchor.GetAttribute("href") ?? "").Trim();
                if (href.Length == 0 || href.StartsWith("#", StringComparison.Ordinal)) continue;
                var path = Absolute(href);
                if (path.Length == 0 || !seenPaths.Add(path)) continue;
                var subject = NormalizeText(anchor.QuerySelector("span.subj > span, span.subj")?.TextContent);
                var tx = NormalizeText(anchor.QuerySelector("span.tx")?.TextContent);
                var title = subject.Length > 0
                    ? (tx.Length > 0 ? subject + " " + tx : subject)
                    : NormalizeText(anchor.TextContent);
                if (title.Length == 0) title = path;
                var epMatch = Regex.Match(path, @"episode_no=(\d+)");
                var seqMatch = Regex.Match(href, @"episode_no=(\d+)");
                var key = epMatch.Success ? epMatch.Groups[1].Value : path;
                var sequence = -1;
                if (seqMatch.Success) int.TryParse(seqMatch.Groups[1].Value, out sequence);
                collected.Add((path, title, key, sequence));
            }
            // 目录分页：div.paginate > a 里所有指向其它页的链接（跳过 "#" 与当前页）
            foreach (var pageLink in document.QuerySelectorAll("div.paginate > a[href]"))
            {
                var href = (pageLink.GetAttribute("href") ?? "").Trim();
                if (href.Length == 0 || href == "#" || href.StartsWith("javascript", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!Regex.IsMatch(href, @"page=\d+|list\?title_no=", RegexOptions.IgnoreCase) &&
                    !href.Contains("episodeList", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var next = Absolute(href);
                if (next.Length == 0 || !visited.Add(next)) continue;
                queue.Enqueue(next);
            }
        }
        if (collected.Count == 0) throw new ComicSourceException("咚漫漫画 目录为空(站点可能已改版)");

        // 在线页目录默认按最新在前：按 episode_no 升序排成阅读顺序
        var ordered = collected
            .Select((item, index) => (item, index))
            .OrderBy(pair => pair.item.Sequence < 0 ? int.MaxValue : pair.item.Sequence)
            .ThenBy(pair => pair.index)
            .Select(pair => pair.item)
            .ToList();
        var output = new List<ComicChapterHit>();
        foreach (var item in ordered)
        {
            output.Add(new ComicChapterHit(item.Path, item.Title, "", item.Title, "zh"));
        }
        return output;
    }

    public static List<string> Pages(ComicHttp http, string comicId, string chapterId)
    {
        var path = (chapterId ?? "").Trim();
        if (path.Length == 0) throw new ComicSourceException("咚漫漫画 缺少章节链接");
        var url = path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : Absolute(path);
        if (url.Length == 0) throw new ComicSourceException("咚漫漫画 章节链接非法");
        var response = http.Get(url, "GET",
            Headers(BaseUrl + "/"), null, timeout: 25, retries: 2, group: SourceGroup);
        if (response.Status != 200) throw new ComicSourceException($"咚漫漫画 章节页获取失败 HTTP {response.Status}");
        var parser = new HtmlParser();
        var document = parser.ParseDocument(response.Text);
        var output = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var img in document.QuerySelectorAll("div#_imageList img"))
        {
            var src = (img.GetAttribute("data-url") ?? img.GetAttribute("data-src") ?? "").Trim();
            if (src.Length == 0) continue;
            if (src.StartsWith("//", StringComparison.Ordinal)) src = "https:" + src;
            if (!src.StartsWith("http", StringComparison.Ordinal)) continue;
            if (seen.Add(src)) output.Add(src);
        }
        if (output.Count == 0) throw new ComicSourceException("咚漫漫画 未解析到章节图片(可能为动态漫或已改版)");
        return output;
    }
}
