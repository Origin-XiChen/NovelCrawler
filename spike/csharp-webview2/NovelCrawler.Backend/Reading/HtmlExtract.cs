using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Reading;

/// <summary>EPUB 章节 HTML 清洗与资源重写，逐条对齐 novel/epub.py 的 _strip_html / extract_html 管线。</summary>
public static class HtmlExtract
{
    private static readonly Regex ScriptStyleHeadNav = new(@"<(script|style|head|nav)[\s\S]*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Br = new(@"<br[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BlockClose = new(@"</(p|div|h[1-6]|li)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnyTag = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex ManyNewlines = new(@"\n{3,}", RegexOptions.Compiled);

    private static readonly Regex FontDecl = new(@"\bfont-family\s*:\s*[^;}]+;?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FontShorthand = new(@"(?<![\w-])\bfont\s*:\s*[^;}]+;?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CssImport = new("@import[^;]*;?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CssUrl = new(@"url\(\s*(['""]?)([^'"") \s]*)\1\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StyleBlock = new(@"<style[^>]*>([\s\S]*?)</style>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StyleLink = new(
        @"<link[^>]*rel\s*=\s*[""']stylesheet[""'][^>]*href\s*=\s*[""']([^""']+)[""'][^>]*/?>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlBodyTag = new(@"</?(html|body)[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ImgTag = new("<img([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FontFace = new(@"<font\b[^>]*\bface\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AudioTag = new("<audio([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VideoTag = new("<video([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SourceTag = new("<source([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ImageTag = new("<image([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnchorTag = new(@"<a\b[^>]*\shref\s*=\s*(""([^""]*)""|'([^']*)'|([^\s>]+))[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EventAttr = new(@"\son\w+\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HrefAttr = new(@"href\s*=\s*(""([^""]*)""|'([^']*)'|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SrcAttr = new(@"src\s*=\s*(""([^""]*)""|'([^']*)'|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SvgHrefAttr = new(@"(?:href|xlink:href)\s*=\s*(""([^""]*)""|'([^']*)'|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex XhtmlExt = new(@"\.x?html$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>HTML → 纯文本（保留段落换行，去除脚本/样式/导航）。</summary>
    public static string StripHtml(string html)
    {
        var text = ScriptStyleHeadNav.Replace(html, "");
        text = Br.Replace(text, "\n");
        text = BlockClose.Replace(text, "\n");
        text = AnyTag.Replace(text, "");
        text = ManyNewlines.Replace(text, "\n\n");
        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0);
        return string.Join("\n", lines).Trim();
    }

    public static string StripFontDecls(string css)
    {
        css = FontDecl.Replace(css, "");
        return FontShorthand.Replace(css, "");
    }

    /// <summary>HTML → 结构化文本：样式内联、资源地址重写到 /api/epub_asset、跨章标记、XSS 清理。</summary>
    public static string ExtractHtml(string html, string chPath, string epubFile, ZipArchive? archive)
    {
        var styleBlocks = StyleBlock.Matches(html).Select(m => m.Groups[1].Value).ToList();
        if (archive is not null)
        {
            foreach (Match link in StyleLink.Matches(html))
            {
                var href = link.Groups[1].Value;
                if (href.StartsWith("http:", StringComparison.Ordinal) ||
                    href.StartsWith("https:", StringComparison.Ordinal) ||
                    href.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }
                var cssPath = PyPath.NormPath(PyPath.Join(PyPath.DirName(chPath), href));
                var entry = archive.GetEntry(cssPath);
                if (entry is null) continue;
                var cssRaw = ReadEntryText(entry);
                var cssSafe = CssImport.Replace(cssRaw, "");
                cssSafe = RewriteCssUrls(cssSafe, cssPath, epubFile);
                styleBlocks.Add(cssSafe);
            }
        }
        html = ScriptStyleHeadNav.Replace(html, "");
        if (styleBlocks.Count > 0)
        {
            var safe = CssImport.Replace(string.Join("\n", styleBlocks), "");
            safe = RewriteCssUrls(safe, chPath, epubFile);
            safe = StripFontDecls(safe);
            html = "<style>" + safe + "</style>\n" + html;
        }
        html = HtmlBodyTag.Replace(html, "");
        html = ImgTag.Replace(html, match => RewriteImg(match.Groups[1].Value, chPath, epubFile));
        html = FontFace.Replace(html, "<font");
        html = AudioTag.Replace(html, match => RewriteMedia(match.Groups[1].Value, chPath, epubFile, "audio"));
        html = VideoTag.Replace(html, match => RewriteMedia(match.Groups[1].Value, chPath, epubFile, "video"));
        html = SourceTag.Replace(html, match => RewriteMedia(match.Groups[1].Value, chPath, epubFile, "source"));
        html = ImageTag.Replace(html, match => RewriteSvg(match.Groups[1].Value, chPath, epubFile));
        html = RewriteXhtmlLinks(html, chPath, epubFile);
        html = EventAttr.Replace(html, "");
        html = HrefAttr.Replace(html, StripBadHref);
        return html;
    }

    private static string RewriteImg(string attrs, string chPath, string epubFile)
    {
        var src = SrcAttr.Match(attrs);
        if (!src.Success) return "<img>";
        var value = AttrValue(src).Trim();
        if (value.Length == 0 || IsExternal(value)) return "<img" + attrs + ">";
        var full = PyPath.NormPath(PyPath.Join(PyPath.DirName(chPath), value));
        var api = AssetUrl(epubFile, full);
        return "<img src=\"" + api + "\"" + attrs[(src.Index + src.Length)..] + ">";
    }

    private static string RewriteMedia(string attrs, string chPath, string epubFile, string tag)
    {
        var src = SrcAttr.Match(attrs);
        if (!src.Success) return "<" + tag + attrs + ">";
        var value = AttrValue(src).Trim();
        if (value.Length == 0 || IsExternal(value)) return "<" + tag + attrs + ">";
        var full = PyPath.NormPath(PyPath.Join(PyPath.DirName(chPath), value));
        var api = AssetUrl(epubFile, full);
        return "<" + tag + " src=\"" + api + "\"" + attrs[(src.Index + src.Length)..] + ">";
    }

    private static string RewriteSvg(string attrs, string chPath, string epubFile)
    {
        var src = SvgHrefAttr.Match(attrs);
        if (!src.Success) return "<image" + attrs + ">";
        var value = AttrValue(src).Trim();
        if (value.Length == 0 || IsExternal(value)) return "<image" + attrs + ">";
        var full = PyPath.NormPath(PyPath.Join(PyPath.DirName(chPath), value));
        var api = AssetUrl(epubFile, full);
        return "<image xlink:href=\"" + api + "\"" + attrs[(src.Index + src.Length)..] + ">";
    }

    private static string RewriteCssUrls(string css, string cssPath, string epubFile)
    {
        var baseDir = PyPath.DirName(cssPath);
        return CssUrl.Replace(css, match =>
        {
            var quote = match.Groups[1].Value;
            var inner = match.Groups[2].Value.Trim();
            if (inner.Length == 0 || inner.StartsWith("data:", StringComparison.Ordinal) ||
                inner.StartsWith("http:", StringComparison.Ordinal) ||
                inner.StartsWith("https:", StringComparison.Ordinal) ||
                inner.StartsWith('/'))
            {
                return match.Value;
            }
            var full = PyPath.NormPath(PyPath.Join(baseDir, inner));
            var api = AssetUrl(epubFile, full);
            return $"url({quote}{api}{quote})";
        });
    }

    private static string RewriteXhtmlLinks(string html, string chPath, string epubFile)
    {
        var baseDir = PyPath.DirName(chPath);
        var ownName = PyPath.BaseName(chPath).ToLowerInvariant();
        return AnchorTag.Replace(html, match =>
        {
            var href = AttrValue(match).Trim();
            if (href.Length == 0 || href.StartsWith("http:", StringComparison.Ordinal) ||
                href.StartsWith("https:", StringComparison.Ordinal) ||
                href.StartsWith("data:", StringComparison.Ordinal) ||
                href.StartsWith("mailto:", StringComparison.Ordinal) ||
                href.StartsWith('#'))
            {
                return match.Value;
            }
            var noHash = href.Split('#')[0];
            if (!XhtmlExt.IsMatch(noHash)) return match.Value;
            if (PyPath.BaseName(noHash).ToLowerInvariant() == ownName) return match.Value;
            var full = PyPath.NormPath(PyPath.Join(baseDir, noHash));
            return "<a data-epub-chap=\"" + PyPath.Quote(full) + "\"" + match.Value[2..];
        });
    }

    private static string StripBadHref(Match match)
    {
        var value = AttrValue(match).Trim().ToLowerInvariant();
        if (value.StartsWith("javascript:", StringComparison.Ordinal) ||
            value.StartsWith("vbscript:", StringComparison.Ordinal))
        {
            return "";
        }
        return match.Value;
    }

    /// <summary>取 Python `(m.group(2) or m.group(3) or m.group(4) or "")` 的值。</summary>
    private static string AttrValue(Match match)
    {
        foreach (var index in new[] { 2, 3, 4 })
        {
            if (index < match.Groups.Count && match.Groups[index].Success) return match.Groups[index].Value;
        }
        return "";
    }

    private static bool IsExternal(string value)
    {
        return value.StartsWith("data:", StringComparison.Ordinal) ||
               value.StartsWith("http", StringComparison.Ordinal);
    }

    private static string AssetUrl(string epubFile, string full)
    {
        return "/api/epub_asset?file=" + PyPath.Quote(epubFile) + "&path=" + PyPath.Quote(full);
    }

    private static string ReadEntryText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return TxtBookReader.DecodeUtf8Replace(buffer.ToArray());
    }
}