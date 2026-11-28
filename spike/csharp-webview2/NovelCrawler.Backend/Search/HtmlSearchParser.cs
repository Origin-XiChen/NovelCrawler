using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace NovelCrawler.Backend.Search;

public sealed record ParsedSearchItem(string Title, string Url, string Cover, string Desc);

/// <summary>搜索结果页解析，对齐 novel/parser.py parse_search_results。</summary>
public static class HtmlSearchParser
{
    private const string NameSelectors = "span.name, div.name, .bookname, .result-item .name";

    private static readonly Regex TitleNoise =
        new("文章列表|最新章节|最新章节列表|免费阅读", RegexOptions.Compiled);

    private static readonly Regex SiteSuffix = new("笔趣阁$", RegexOptions.Compiled);

    private static readonly Regex SpaceRun = new(@"\s+", RegexOptions.Compiled);

    public static List<ParsedSearchItem> Parse(string html, string baseUrl, string? bookHrefPattern, int maxResults = 20)
    {
        var document = new HtmlParser().ParseDocument(html);
        var results = new List<ParsedSearchItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var box in document.QuerySelectorAll(NameSelectors))
        {
            var link = box.QuerySelector("a[href]");
            if (link is null) continue;
            var href = (link.GetAttribute("href") ?? "").Trim();
            var title = LinkTitle(link);
            if (title.Length == 0) continue;
            var url = Absolute(href, baseUrl);
            if (url is null || !seen.Add(url)) continue;
            results.Add(new ParsedSearchItem(title, url, ItemCover(box), ItemDesc(box)));
            if (results.Count >= maxResults) return results;
        }

        if (results.Count == 0 && !string.IsNullOrEmpty(bookHrefPattern))
        {
            var pattern = new Regex(bookHrefPattern);
            foreach (var link in document.QuerySelectorAll("a[href]"))
            {
                var href = (link.GetAttribute("href") ?? "").Trim();
                if (!pattern.IsMatch(href)) continue;
                var url = Absolute(href, baseUrl);
                if (url is null || !seen.Add(url)) continue;
                var title = LinkTitle(link);
                if (title.Length < 2) continue;
                results.Add(new ParsedSearchItem(title, url, ItemCover(link), ItemDesc(link)));
                if (results.Count >= maxResults) break;
            }
        }

        return results;
    }

    private static string LinkTitle(IElement link)
    {
        var title = link.GetAttribute("title");
        if (string.IsNullOrEmpty(title)) title = JoinStrings(link, "");
        title = TitleNoise.Replace(title!, "").Trim();
        title = SiteSuffix.Replace(title, "").Trim();
        return title;
    }

    private static string Absolute(string href, string baseUrl)
    {
        href = href.Trim();
        if (href.StartsWith("//", StringComparison.Ordinal)) return "https:" + href;
        if (href.StartsWith('/')) return baseUrl.TrimEnd('/') + href;
        if (href.StartsWith("http", StringComparison.Ordinal)) return href;
        if (href.Length == 0 ||
            href.StartsWith('#') ||
            href.StartsWith("javascript:", StringComparison.Ordinal) ||
            href.StartsWith("mailto:", StringComparison.Ordinal) ||
            href.StartsWith("tel:", StringComparison.Ordinal) ||
            href.StartsWith('?'))
        {
            return null!;
        }

        var baseWithSlash = baseUrl.TrimEnd('/') + "/";
        return Uri.TryCreate(new Uri(baseWithSlash, UriKind.Absolute), href, out var joined)
            ? joined.ToString()
            : null!;
    }

    private static IElement? ResultContainer(IElement element)
    {
        var li = element.Ancestors<IElement>().FirstOrDefault(node => node.LocalName == "li");
        return li ?? element.Ancestors<IElement>().FirstOrDefault(node => node.LocalName == "div");
    }

    private static string ItemCover(IElement element)
    {
        var container = ResultContainer(element);
        var img = container?.QuerySelector("img[src]");
        return img?.GetAttribute("src")?.Trim() ?? "";
    }

    private static string ItemDesc(IElement element)
    {
        var container = ResultContainer(element);
        if (container is null) return "";
        var text = JoinStrings(container, " ");
        return text.Length <= 120 ? text : text[..120];
    }

    private static string JoinStrings(INode root, string separator)
    {
        var parts = new List<string>();
        Walk(root, parts);
        var joined = string.Join(separator, parts);
        return separator == " " ? SpaceRun.Replace(joined, " ").Trim() : joined;
    }

    private static void Walk(INode node, List<string> parts)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child is IText text)
            {
                var value = text.Data.Trim();
                if (value.Length > 0) parts.Add(value);
            }
            else
            {
                Walk(child, parts);
            }
        }
    }
}