using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Search;

namespace NovelCrawler.Backend.Download;

/// <summary>详情收集：url → 书源匹配 → 抓详情页提取书名/封面/简介，对齐 searcher.book_from_url。</summary>
public sealed class BookDetailService
{
    private static readonly Regex H1Title = new("<h1[^>]*>\\s*([^<]{1,60})", RegexOptions.Compiled);
    private static readonly Regex HeadTitle = new("<title>([^<]{1,60})</title>", RegexOptions.Compiled);
    private static readonly Regex OgImageFirst = new(
        "<meta[^>]+property=[\"']og:image[\"'][^>]+content=[\"']([^\"']+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OgImageSecond = new(
        "<meta[^>]+content=[\"']([^\"']+)[\"'][^>]+property=[\"']og:image[\"']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CoverImg = new(
        "<img[^>]+src=[\"']([^\"']+)[\"'][^>]*?(?:class=[\"'][^\"']*(?:cover|pic|bookcover|img)[^\"']*[\"']|style=[\"'][^\"']*(?:width|height))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MetaDescFirst = new(
        "<meta[^>]+name=[\"']description[\"'][^>]+content=[\"']([^\"']+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MetaDescSecond = new(
        "<meta[^>]+content=[\"']([^\"']+)[\"'][^>]+name=[\"']description[\"']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ContainerDesc = new(
        "<div[^>]+class=[\"'][^\"']*(?:intro|desc|简介|summary)[^\"']*[\"'][^>]*>([\\s\\S]{0,400}?)</div>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConfigStore _config;
    private readonly HttpFetcher _fetcher;

    public BookDetailService(ConfigStore config, HttpFetcher fetcher)
    {
        _config = config;
        _fetcher = fetcher;
    }

    public DownloadBook? BookFromUrl(string url)
    {
        var source = MatchSource(url);
        if (source is null) return null;

        var baseUrl = JsonUtil.Str(source["base"]).TrimEnd('/');
        var charset = source.ContainsKey("charset") ? JsonUtil.Str(source["charset"]) : "utf-8";
        var verify = source["verify_ssl"] is null || JsonUtil.Truthy(source["verify_ssl"]);

        var nurl = NormalizeUrl(url, baseUrl);
        var html = _fetcher.Fetch(nurl, source: JsonUtil.Str(source["name"]), encoding: charset, verify: verify);

        var title = "";
        var match = H1Title.Match(html);
        if (match.Success) title = match.Groups[1].Value.Trim();
        if (title.Length == 0)
        {
            match = HeadTitle.Match(html);
            if (match.Success) title = match.Groups[1].Value.Trim();
        }
        title = title.Split('_')[0].Trim();

        var cover = "";
        match = OgImageFirst.Match(html);
        if (!match.Success) match = OgImageSecond.Match(html);
        if (match.Success) cover = match.Groups[1].Value.Trim();
        if (cover.Length == 0)
        {
            match = CoverImg.Match(html);
            if (match.Success) cover = match.Groups[1].Value.Trim();
        }
        if (cover.StartsWith('/')) cover = baseUrl + cover;

        var desc = "";
        match = MetaDescFirst.Match(html);
        if (!match.Success) match = MetaDescSecond.Match(html);
        if (match.Success) desc = match.Groups[1].Value.Trim();
        if (desc.Length == 0)
        {
            match = ContainerDesc.Match(html);
            if (match.Success) desc = HtmlBookParser.StripTagsFromHtml(match.Groups[1].Value);
        }
        if (desc.Length > 300) desc = desc[..300] + "…";

        var fallbackTitle = "";
        var path = new Uri(url).AbsolutePath.Trim('/');
        if (path.Length > 0) fallbackTitle = path.Split('/').Last();
        return new DownloadBook
        {
            Title = title.Length > 0 ? title : fallbackTitle,
            Url = nurl,
            Source = JsonUtil.Str(source["name"]),
            Cover = cover,
            Desc = desc,
        };
    }

    public JsonObject? MatchSource(string url)
    {
        var sources = _config.EnabledSources();
        var host = NetLoc(url);
        foreach (var source in sources)
        {
            var baseHost = NetLoc(JsonUtil.Str(source["base"]));
            if (host == baseHost || host.EndsWith("." + baseHost, StringComparison.Ordinal)) return source;
        }
        return null;
    }

    public static string NetLoc(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        var host = uri.Host.ToLowerInvariant();
        return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
    }

    public static string NormalizeUrl(string url, string baseUrl)
    {
        url = url.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (url.StartsWith('/')) return baseUrl.TrimEnd('/') + url;
        return url;
    }
}