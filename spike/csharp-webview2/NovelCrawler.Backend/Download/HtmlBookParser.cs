using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Download;

/// <summary>目录页/正文页解析与正文净化，对齐 novel/parser.py + novel/clean.py。</summary>
public static class HtmlBookParser
{
    private static readonly string[] ContentSelectors =
    {
        "div#content",
        "div.content",
        "div.txt",
        "div#booktext",
        "div.chaptercontent",
        "div.articlecon",
        "div#chaptercontent",
        "div.read-content",
        "div#BookText",
        "div.showtxt",
        "div#nr1",
        "article",
    };

    private static readonly Regex[] NoisePatterns =
    {
        new("一秒记住.*", RegexOptions.Compiled),
        new("本章未完.*", RegexOptions.Compiled),
        new("请收藏本站.*", RegexOptions.Compiled),
        new("最新网址.*", RegexOptions.Compiled),
        new("记住本站网址.*", RegexOptions.Compiled),
        new("手机用户请浏览.*", RegexOptions.Compiled),
        new("章节报错.*", RegexOptions.Compiled),
        new("加入书签.*", RegexOptions.Compiled),
        new("返回目录.*", RegexOptions.Compiled),
        new("天才一秒记住.*", RegexOptions.Compiled),
        new("最快更新.*", RegexOptions.Compiled),
        new("新笔趣阁.*", RegexOptions.Compiled),
        new("笔趣阁.*无弹窗", RegexOptions.Compiled),
        new(@"www\.\S+", RegexOptions.Compiled),
        new(@"http\S+", RegexOptions.Compiled),
    };

    private static readonly Regex TagBlock =
        new("^(最新标签|热门标签|大家都在看|相关推荐|猜你喜欢|推荐阅读)", RegexOptions.Compiled);

    private static readonly Regex BodyPunct =
        new("[。，！？；、…：:]", RegexOptions.Compiled);

    private static readonly Regex StripTags = new("<[^>]+>", RegexOptions.Compiled);

    private const string StrongWords = "全部章节|章节列表|正文卷";

    public static List<Chapter> ParseToc(
        string html,
        string baseUrl,
        string? chapterHrefPattern,
        string? containerWords)
    {
        var document = new HtmlParser().ParseDocument(html);
        var chapters = new List<Chapter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Regex? pattern = string.IsNullOrEmpty(chapterHrefPattern) ? null : new Regex(chapterHrefPattern);

        if (!string.IsNullOrEmpty(containerWords))
        {
            var words = containerWords.Split(new[] { '/', '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(word => word.Trim())
                .Where(word => word.Length > 0)
                .ToList();
            var container = FindContainerByWords(document, words);
            if (container is not null && HasChapterLink(container, pattern))
            {
                foreach (var anchor in container.QuerySelectorAll("a[href]"))
                {
                    CollectChapter(anchor, chapters, seen, baseUrl, pattern);
                }
                if (chapters.Count > 0) return chapters;
            }
        }

        IElement? containerNode = null;
        foreach (var tag in new[] { "h2", "h3", "h1" })
        {
            foreach (var heading in document.QuerySelectorAll(tag))
            {
                var text = LinkText(heading);
                if (!Regex.IsMatch(text, StrongWords)) continue;
                var candidate = SiblingContainer(heading);
                if (candidate is not null && HasChapterLink(candidate, pattern))
                {
                    containerNode = candidate;
                    break;
                }
            }
            if (containerNode is not null) break;
        }

        if (containerNode is null)
        {
            foreach (var tag in new[] { "div", "dt", "p" })
            {
                foreach (var heading in document.QuerySelectorAll(tag))
                {
                    var text = LinkText(heading);
                    if (!Regex.IsMatch(text, StrongWords) || text.Length > 40) continue;
                    var candidate = SiblingContainer(heading);
                    if (candidate is not null && HasChapterLink(candidate, pattern))
                    {
                        containerNode = candidate;
                        break;
                    }
                }
                if (containerNode is not null) break;
            }
        }

        if (containerNode is not null)
        {
            foreach (var anchor in containerNode.QuerySelectorAll("a[href]"))
            {
                CollectChapter(anchor, chapters, seen, baseUrl, pattern);
            }
            if (chapters.Count > 0) return chapters;
        }

        if (pattern is not null)
        {
            // 整页兜底：笔趣阁类模板顶部常有「最新章节」重复块，同一 URL 只保留最后一次出现，
            // 这样正文目录仍按第 1 章 → 最新章顺序排列。
            CollectChaptersKeepLast(document.QuerySelectorAll("a[href]"), chapters, baseUrl, pattern);
        }
        else if (chapters.Count == 0)
        {
            CollectChaptersKeepLast(document.QuerySelectorAll("a[href]"), chapters, baseUrl, null);
        }
        return chapters;
    }

    private static void CollectChaptersKeepLast(
        IEnumerable<IElement> anchors,
        List<Chapter> chapters,
        string baseUrl,
        Regex? pattern)
    {
        var resolved = new List<(string Href, string Title)>();
        foreach (var anchor in anchors)
        {
            var href = ResolveChapterHref(anchor, baseUrl, pattern);
            if (href is null) continue;
            var title = LinkText(anchor);
            if (title.Length == 0) continue;
            if (title is "开始阅读" or "上一章" or "下一章" or "目录") continue;
            resolved.Add((href, title));
        }
        var lastIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < resolved.Count; i++) lastIndex[resolved[i].Href] = i;
        var existing = new HashSet<string>(chapters.Select(chapter => chapter.Url), StringComparer.Ordinal);
        for (var i = 0; i < resolved.Count; i++)
        {
            var (href, title) = resolved[i];
            if (lastIndex[href] != i || !existing.Add(href)) continue;
            chapters.Add(new Chapter { Title = title, Url = href });
        }
    }

    private static string? ResolveChapterHref(IElement anchor, string baseUrl, Regex? pattern)
    {
        var href = (anchor.GetAttribute("href") ?? "").Trim();
        if (pattern is not null && !pattern.IsMatch(href)) return null;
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
            return null;
        }
        var baseWithSlash = baseUrl.TrimEnd('/') + "/";
        return new Uri(new Uri(baseWithSlash), href).ToString();
    }

    public static string ParseContent(string html, string? selector)
    {
        var document = new HtmlParser().ParseDocument(html);
        IElement? box = null;
        if (!string.IsNullOrEmpty(selector)) box = document.QuerySelector(selector);

        if (box is null)
        {
            foreach (var sel in ContentSelectors)
            {
                box = document.QuerySelector(sel);
                if (box is not null) break;
            }
        }

        if (box is null)
        {
            var candidates = new List<(int Length, IElement Element)>();
            foreach (var div in document.QuerySelectorAll("div, article"))
            {
                var text = JoinText(div, "\n");
                if (text.Length > 100) candidates.Add((text.Length, div));
            }
            if (candidates.Count > 0)
            {
                box = candidates.OrderByDescending(item => item.Length).First().Element;
            }
        }

        if (box is null) return "";

        var raw = JoinText(box, "\n");
        var lines = new List<string>();
        var skipBlock = false;
        foreach (var item in raw.Split('\n'))
        {
            var line = item.Trim();
            if (line.Length == 0) continue;
            if (TagBlock.IsMatch(line))
            {
                skipBlock = true;
                continue;
            }
            if (skipBlock)
            {
                if (line.Length >= 20 && BodyPunct.IsMatch(line)) skipBlock = false;
                else continue;
            }
            if (NoisePatterns.Any(pattern => pattern.IsMatch(line))) continue;
            lines.Add(line);
        }
        return string.Join("\n", lines);
    }

    public static string CleanText(string text, JsonArray? rules)
    {
        if (rules is null || rules.Count == 0 || text.Length == 0) return text;
        foreach (var node in rules)
        {
            if (node is not JsonObject rule) continue;
            var pattern = JsonUtil.Str(rule["pattern"]);
            if (pattern.Length == 0) continue;
            var replacement = JsonUtil.Str(rule["replace"]);
            try
            {
                text = new Regex(pattern).Replace(text, replacement);
            }
            catch (ArgumentException)
            {
                // Python re.error 同样跳过非法规则
            }
        }
        return text;
    }

    public static string LinkText(IElement element)
    {
        var parts = new List<string>();
        CollectText(element, parts);
        return string.Concat(parts);
    }

    public static string JoinText(INode root, string separator)
    {
        var parts = new List<string>();
        CollectText(root, parts);
        return string.Join(separator, parts);
    }

    private static void CollectText(INode node, List<string> parts)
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
                CollectText(child, parts);
            }
        }
    }

    private static IElement? FindContainerByWords(IDocument document, List<string> words)
    {
        foreach (var tag in new[] { "h2", "h3", "h1", "dt", "div", "p" })
        {
            foreach (var heading in document.QuerySelectorAll(tag))
            {
                var text = LinkText(heading);
                if (!words.Any(word => text.Contains(word, StringComparison.Ordinal))) continue;
                if (text.Length > 40) continue;
                var candidate = SiblingContainer(heading);
                if (candidate is not null) return candidate;
            }
        }
        return null;
    }

    private static IElement? SiblingContainer(IElement heading)
    {
        var node = heading;
        for (var step = 0; step < 4; step++)
        {
            var next = node.NextElementSibling;
            if (next is null) return null;
            if (next.LocalName is "ul" or "dl" or "ol" or "div") return next;
            node = next;
        }
        return null;
    }

    private static bool HasChapterLink(IElement container, Regex? pattern)
    {
        if (pattern is null) return container.QuerySelectorAll("a[href]").Length > 5;
        foreach (var anchor in container.QuerySelectorAll("a[href]"))
        {
            if (pattern.IsMatch(anchor.GetAttribute("href") ?? "")) return true;
        }
        return false;
    }

    private static void CollectChapter(
        IElement anchor,
        List<Chapter> chapters,
        HashSet<string> seen,
        string baseUrl,
        Regex? pattern)
    {
        var href = (anchor.GetAttribute("href") ?? "").Trim();
        if (pattern is not null && !pattern.IsMatch(href)) return;
        if (href.StartsWith("//", StringComparison.Ordinal)) href = "https:" + href;
        else if (href.StartsWith('/')) href = baseUrl.TrimEnd('/') + href;
        else if (href.StartsWith("http", StringComparison.Ordinal)) { }
        else if (href.Length == 0 ||
                 href.StartsWith('#') ||
                 href.StartsWith("javascript:", StringComparison.Ordinal) ||
                 href.StartsWith("mailto:", StringComparison.Ordinal) ||
                 href.StartsWith("tel:", StringComparison.Ordinal) ||
                 href.StartsWith('?'))
        {
            return;
        }
        else
        {
            var baseWithSlash = baseUrl.TrimEnd('/') + "/";
            href = new Uri(new Uri(baseWithSlash), href).ToString();
        }

        var title = LinkText(anchor);
        if (title.Length == 0) return;
        if (title is "开始阅读" or "上一章" or "下一章" or "目录") return;
        if (!seen.Add(href)) return;
        chapters.Add(new Chapter { Title = title, Url = href });
    }

    public static string StripQuotes(string value)
    {
        return Regex.Replace(value, "^[\\s“”\"'《》【】〈〉]+|[\\s“”\"'《》【】〈〉]+$", "");
    }

    public static string StripTagsFromHtml(string html) => StripTags.Replace(html, "").Trim();
}