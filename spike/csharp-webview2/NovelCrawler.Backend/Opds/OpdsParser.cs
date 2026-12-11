using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Opds;

/// <summary>OPDS 目录项，对齐 novel/opds.py 的统一 item 结构。</summary>
public sealed class OpdsItem
{
    public string Title = "";
    public string Href = "";
    public string Epub = "";
    public string Cover = "";
    public string Desc = "";
    public string Id = "";
    public string Author = "";
    public string Updated = "";
    public bool IsNav;
    public List<string> Types = new();
}

/// <summary>OPDS 1.x(XML) / 2.x(JSON) 目录解析，逐字对齐 novel/opds.py。</summary>
public static class OpdsParser
{
    private static readonly Regex EntryRe = new("<entry>[\\s\\S]*?</entry>", RegexOptions.Compiled);
    private static readonly Regex TitleRe = new("<title[^>]*>([^<]+)</title>", RegexOptions.Compiled);
    private static readonly Regex LinkDoubleRe = new("<link[^>]*href=\"([^\"]+)\"[^>]*type=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex LinkSingleRe = new("<link[^>]*href='([^']+)'[^>]*type=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex CoverRelFirstRe = new("<link[^>]*rel=[\"']([^\"']+)[\"'][^>]*href=[\"']([^\"']+)[\"']", RegexOptions.Compiled);
    private static readonly Regex CoverHrefFirstRe = new("<link[^>]*href=[\"']([^\"']+)[\"'][^>]*rel=[\"']([^\"']+)[\"']", RegexOptions.Compiled);
    private static readonly Regex SummaryRe = new("<summary[^>]*>([\\s\\S]*?)</summary>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ContentRe = new("<content[^>]*>([\\s\\S]*?)</content>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EntryIdRe = new("<id>([^<]*)</id>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EntryAuthorRe = new("<author>[\\s\\S]*?<name>([^<]*)</name>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EntryUpdatedRe = new("<updated>([^<]*)</updated>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TagRe = new("<[^>]+>", RegexOptions.Compiled);

    private static readonly HashSet<string> SkipRels = new(StringComparer.Ordinal)
    {
        "self", "start", "search", "next", "previous", "last", "first",
    };

    public static List<OpdsItem> ParseCatalog(string? content)
    {
        content = (content ?? "").Trim();
        if (content.Length == 0) return new List<OpdsItem>();
        if (content.StartsWith('{') || content.StartsWith('[')) return ParseOpds2(content);
        return ParseOpds1(content);
    }

    public static string Unescape(string? text) =>
        WebUtility.HtmlDecode(text ?? "").Trim();

    private static string StripTags(string text) => TagRe.Replace(text, "");

    private static string TruncateDesc(string desc) =>
        desc.Length > 400 ? desc[..400] + "…" : desc;

    private static List<OpdsItem> ParseOpds1(string xml)
    {
        var output = new List<OpdsItem>();
        foreach (Match entry in EntryRe.Matches(xml))
        {
            var text = entry.Value;
            var titleMatch = TitleRe.Match(text);
            var title = titleMatch.Success ? Unescape(titleMatch.Groups[1].Value) : "";

            var links = LinkDoubleRe.Matches(text)
                .Select(match => (Href: match.Groups[1].Value, Type: match.Groups[2].Value))
                .ToList();
            if (links.Count == 0)
            {
                links = LinkSingleRe.Matches(text)
                    .Select(match => (Href: match.Groups[1].Value, Type: match.Groups[2].Value))
                    .ToList();
            }

            var epub = links.FirstOrDefault(link => link.Type.ToLowerInvariant().Contains("epub")).Href ?? "";
            var nav = links.FirstOrDefault(link =>
            {
                var type = link.Type.ToLowerInvariant();
                return type.Contains("opds") || type.Contains("atom") ||
                       link.Href.EndsWith(".xml", StringComparison.Ordinal) ||
                       link.Href.EndsWith(".opds", StringComparison.Ordinal);
            }).Href ?? "";

            var cover = "";
            foreach (Match match in CoverRelFirstRe.Matches(text))
            {
                var rel = match.Groups[1].Value.ToLowerInvariant();
                if (rel.Contains("image") || rel.Contains("cover") || rel.Contains("thumb"))
                {
                    cover = match.Groups[2].Value;
                    break;
                }
            }
            if (cover.Length == 0)
            {
                foreach (Match match in CoverHrefFirstRe.Matches(text))
                {
                    var rel = match.Groups[2].Value.ToLowerInvariant();
                    if (rel.Contains("image") || rel.Contains("cover") || rel.Contains("thumb"))
                    {
                        cover = match.Groups[1].Value;
                        break;
                    }
                }
            }

            var desc = "";
            var descMatch = SummaryRe.Match(text);
            if (!descMatch.Success) descMatch = ContentRe.Match(text);
            if (descMatch.Success)
            {
                desc = Unescape(StripTags(descMatch.Groups[1].Value));
            }
            desc = TruncateDesc(desc);

            var item = new OpdsItem
            {
                Title = title,
                Href = nav.Length > 0 ? nav : epub,
                Epub = epub,
                Cover = cover,
                Desc = desc,
                Id = EntryIdRe.Match(text) is { Success: true } idMatch
                    ? Unescape(idMatch.Groups[1].Value)
                    : "",
                Author = EntryAuthorRe.Match(text) is { Success: true } authorMatch
                    ? Unescape(authorMatch.Groups[1].Value)
                    : "",
                Updated = EntryUpdatedRe.Match(text) is { Success: true } updatedMatch
                    ? updatedMatch.Groups[1].Value
                    : "",
                IsNav = nav.Length > 0 && epub.Length == 0,
                Types = links.Take(2).Select(link => link.Type).ToList(),
            };
            if (item.Href.Length > 0 || item.Epub.Length > 0) output.Add(item);
        }
        return output;
    }

    private static OpdsItem PublicationToItem(JsonObject pub)
    {
        var meta = pub["metadata"] as JsonObject ?? new JsonObject();
        var title = JsonUtil.Str(meta["title"]).Trim();
        var desc = TruncateDesc(Unescape(StripTags(JsonUtil.Str(meta["description"]))));

        var epub = "";
        var nav = "";
        var types = new List<string>();
        if (pub["links"] is JsonArray links)
        {
            foreach (var node in links)
            {
                if (node is not JsonObject link) continue;
                var href = JsonUtil.Str(link["href"]).Trim();
                var type = JsonUtil.Str(link["type"]).ToLowerInvariant();
                var rel = JsonUtil.Str(link["rel"]).ToLowerInvariant();
                if (href.Length == 0) continue;
                types.Add(type);
                if (type.Contains("epub"))
                {
                    if (epub.Length == 0) epub = href;
                }
                else if (type.Contains("opds") || rel.Contains("navigation") || rel.Contains("subsection"))
                {
                    if (nav.Length == 0) nav = href;
                }
            }
        }

        var cover = "";
        if (pub["images"] is JsonArray images)
        {
            foreach (var node in images)
            {
                if (node is not JsonObject image) continue;
                var href = JsonUtil.Str(image["href"]).Trim();
                if (href.Length == 0) continue;
                cover = href;
                break;
            }
        }

        return new OpdsItem
        {
            Title = title,
            Href = nav.Length > 0 ? nav : epub,
            Epub = epub,
            Cover = cover,
            Desc = desc,
            IsNav = nav.Length > 0 && epub.Length == 0,
            Types = types,
        };
    }

    private static List<OpdsItem> ParseOpds2(string content)
    {
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(content);
        }
        catch (JsonException)
        {
            return new List<OpdsItem>();
        }
        if (data is JsonArray array) data = new JsonObject { ["publications"] = array.DeepClone() };
        if (data is not JsonObject root) return new List<OpdsItem>();

        var output = new List<OpdsItem>();
        var seen = new HashSet<(string, string)>();

        void Push(OpdsItem item)
        {
            if (item.Href.Length == 0 && item.Epub.Length == 0) return;
            var key = (item.Href, item.Epub);
            if (!seen.Add(key)) return;
            output.Add(item);
        }

        if (root["publications"] is JsonArray publications)
        {
            foreach (var node in publications)
            {
                if (node is JsonObject pub) Push(PublicationToItem(pub));
            }
        }

        if (root["groups"] is JsonArray groups)
        {
            foreach (var node in groups)
            {
                if (node is not JsonObject group) continue;
                var groupMeta = group["metadata"] as JsonObject ?? new JsonObject();
                var groupTitle = JsonUtil.Str(groupMeta["title"]).Trim();
                if (group["links"] is JsonArray groupLinks)
                {
                    foreach (var linkNode in groupLinks)
                    {
                        if (linkNode is not JsonObject link) continue;
                        var href = JsonUtil.Str(link["href"]).Trim();
                        var type = JsonUtil.Str(link["type"]).ToLowerInvariant();
                        var rel = JsonUtil.Str(link["rel"]).ToLowerInvariant();
                        if (href.Length == 0) continue;
                        if (type.Contains("opds") || rel.Contains("subsection") ||
                            rel.Contains("navigation") || type.EndsWith("+json", StringComparison.Ordinal))
                        {
                            Push(new OpdsItem
                            {
                                Title = groupTitle.Length > 0 ? groupTitle : rel,
                                Href = href,
                                IsNav = true,
                                Types = new List<string> { type },
                            });
                        }
                    }
                }
                if (group["publications"] is JsonArray groupPubs)
                {
                    foreach (var pubNode in groupPubs)
                    {
                        if (pubNode is JsonObject pub) Push(PublicationToItem(pub));
                    }
                }
            }
        }

        if (root["links"] is JsonArray topLinks)
        {
            foreach (var node in topLinks)
            {
                if (node is not JsonObject link) continue;
                var href = JsonUtil.Str(link["href"]).Trim();
                var type = JsonUtil.Str(link["type"]).ToLowerInvariant();
                var rel = JsonUtil.Str(link["rel"]).ToLowerInvariant();
                if (href.Length > 0 && type.Contains("opds") && !SkipRels.Contains(rel))
                {
                    Push(new OpdsItem
                    {
                        Title = rel,
                        Href = href,
                        IsNav = true,
                        Types = new List<string> { type },
                    });
                }
            }
        }

        if (root["facets"] is JsonArray facets)
        {
            foreach (var node in facets)
            {
                if (node is not JsonObject facet) continue;
                var facetMeta = facet["metadata"] as JsonObject ?? new JsonObject();
                var facetTitle = JsonUtil.Str(facetMeta["title"]).Trim();
                if (facet["links"] is not JsonArray facetLinks) continue;
                foreach (var linkNode in facetLinks)
                {
                    if (linkNode is not JsonObject link) continue;
                    var href = JsonUtil.Str(link["href"]).Trim();
                    var rawType = JsonUtil.Str(link["type"]);
                    if (href.Length == 0 || !rawType.ToLowerInvariant().Contains("opds")) continue;
                    Push(new OpdsItem
                    {
                        Title = facetTitle.Length > 0 ? facetTitle : "筛选",
                        Href = href,
                        IsNav = true,
                        Types = new List<string> { rawType },
                    });
                }
            }
        }

        return output;
    }

    public static string ResolveAbsolute(string? href, string baseUrl)
    {
        href = (href ?? "").Trim();
        if (href.Length == 0) return "";
        if (href.StartsWith("http://", StringComparison.Ordinal) ||
            href.StartsWith("https://", StringComparison.Ordinal)) return href;
        if (href.StartsWith("//", StringComparison.Ordinal))
        {
            var scheme = "https";
            var colon = baseUrl.IndexOf(':');
            if (colon >= 0)
            {
                var part = baseUrl[..colon];
                if (part.Length > 0) scheme = part;
            }
            return scheme + ":" + href;
        }
        var basePart = baseUrl.Split('?')[0];
        if (basePart.EndsWith(".xml", StringComparison.Ordinal) ||
            basePart.EndsWith(".opds", StringComparison.Ordinal) ||
            basePart.EndsWith(".json", StringComparison.Ordinal))
        {
            var slash = basePart.LastIndexOf('/');
            basePart = (slash >= 0 ? basePart[..slash] : basePart) + "/";
        }
        else if (!basePart.EndsWith("/", StringComparison.Ordinal))
        {
            basePart += "/";
        }
        return basePart + href.TrimStart('/');
    }
}