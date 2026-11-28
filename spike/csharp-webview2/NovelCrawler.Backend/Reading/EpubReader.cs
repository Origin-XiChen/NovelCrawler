using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NovelCrawler.Backend.Reading;

public sealed class EpubChapter
{
    public int Idx { get; init; }
    public string Title { get; init; } = "";
    public string Text { get; init; } = "";
    public string Html { get; init; } = "";
    public string Path { get; init; } = "";
    public string Volume { get; init; } = "";
}

public sealed class EpubException : Exception
{
    public EpubException(string message) : base(message)
    {
    }
}

public sealed class EpubAssetMissingException : Exception
{
}

/// <summary>EPUB 解包与章节提取，对齐 novel/epub.py（spine 顺序、NCX 分卷、旧版单文件按 h2 锚点拆章）。</summary>
public static class EpubReader
{
    private static readonly XNamespace ContainerNs = "urn:oasis:names:tc:opendocument:xmlns:container";
    private static readonly XNamespace OpfNs = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace NcxNs = "http://www.daisy.org/z3986/2005/ncx/";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static readonly Regex TitleTag = new("<title[^>]*>([^<]+)</title>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LegacyAnchor = new(@"<h2[^>]*id=[""']c(\d+)[""'][^>]*>(.*?)</h2>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public static List<EpubChapter> Parse(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var containerRaw = ReadEntry(archive, "META-INF/container.xml")
                           ?? throw new EpubException("不是有效的 EPUB(缺少 META-INF/container.xml)");
        var container = LoadXml(containerRaw);
        var rootfile = container.Descendants(ContainerNs + "rootfile").FirstOrDefault()
                       ?? throw new EpubException("EPUB 缺少 rootfile");
        var opfPath = rootfile.Attribute("full-path")?.Value ?? "";
        var opfRaw = ReadEntry(archive, opfPath) ?? throw new EpubException("EPUB 缺少内容清单");
        var opf = LoadXml(opfRaw);
        var baseDir = PyPath.DirName(opfPath);

        var manifest = new Dictionary<string, string>(StringComparer.Ordinal);
        var manifestElement = opf.Root?.Elements(OpfNs + "manifest").FirstOrDefault();
        if (manifestElement is not null)
        {
            foreach (var item in manifestElement.Elements(OpfNs + "item"))
            {
                manifest[item.Attribute("id")?.Value ?? ""] = item.Attribute("href")?.Value ?? "";
            }
        }
        var spineRefs = new List<string>();
        var spine = opf.Root?.Elements(OpfNs + "spine").FirstOrDefault();
        if (spine is not null)
        {
            foreach (var itemref in spine.Elements(OpfNs + "itemref"))
            {
                var idref = itemref.Attribute("idref")?.Value;
                if (!string.IsNullOrEmpty(idref)) spineRefs.Add(idref);
            }
        }

        var volumeMap = ParseNcxVolumes(archive, baseDir);
        var epubFile = PyPath.BaseName(path.Replace('\\', '/'));
        var chapters = new List<EpubChapter>();
        foreach (var idref in spineRefs)
        {
            if (!manifest.TryGetValue(idref, out var href) || string.IsNullOrEmpty(href)) continue;
            var chapterPath = PyPath.NormPath(PyPath.Join(baseDir, href));
            var raw = ReadEntry(archive, chapterPath);
            if (raw is null) continue;
            var html = DecodeUtf8OrGbk(raw);
            var titleMatch = TitleTag.Match(html);
            var title = titleMatch.Success ? titleMatch.Groups[1].Value.Trim() : $"第{chapters.Count + 1}章";
            chapters.Add(new EpubChapter
            {
                Idx = chapters.Count + 1,
                Title = title,
                Text = HtmlExtract.StripHtml(html),
                Html = HtmlExtract.ExtractHtml(html, chapterPath, epubFile, archive),
                Path = chapterPath,
                Volume = volumeMap.TryGetValue(chapterPath, out var volume) ? volume ?? "" : "",
            });
        }

        // 兼容旧版单文件 EPUB：spine 只有 1 项但正文含多个 <h2 id="cN"> 锚点时分章
        if (chapters.Count == 1)
        {
            var single = chapters[0];
            var raw = ReadEntry(archive, single.Path) ?? Array.Empty<byte>();
            var rawHtml = TxtBookReader.DecodeUtf8Replace(raw);
            var anchors = LegacyAnchor.Matches(rawHtml);
            if (anchors.Count > 1)
            {
                var rebuilt = new List<EpubChapter>();
                var positions = anchors.Select(match => match.Index).ToList();
                positions.Add(rawHtml.Length);
                for (var k = 0; k < anchors.Count; k++)
                {
                    var anchor = anchors[k];
                    var seg = rawHtml[anchor.Index..positions[k + 1]];
                    var title = Regex.Replace(anchor.Groups[2].Value, "<[^>]+>", "").Trim();
                    if (title.Length == 0) title = $"第{k + 1}章";
                    rebuilt.Add(new EpubChapter
                    {
                        Idx = k + 1,
                        Title = title,
                        Text = HtmlExtract.StripHtml(seg),
                        Html = HtmlExtract.ExtractHtml(seg, single.Path, epubFile, archive),
                        Path = single.Path,
                    });
                }
                chapters = rebuilt;
            }
        }
        return chapters;
    }

    public static (string Title, string Text, string Html) ReadChapter(string path, int idx)
    {
        var chapters = Parse(path);
        if (idx < 1 || idx > chapters.Count) throw new EpubException($"章节序号越界: {idx}");
        var chapter = chapters[idx - 1];
        return (chapter.Title, chapter.Text, chapter.Html);
    }

    /// <summary>按 zip 内路径读取资源；".." 段视为非法路径。</summary>
    public static byte[] ReadAsset(string path, string assetPath)
    {
        if (PyPath.HasParentSegment(assetPath)) throw new EpubException("非法资源路径");
        var normalized = PyPath.NormalizeAssetPath(assetPath);
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.GetEntry(normalized);
        if (entry is null) throw new EpubAssetMissingException();
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>按 OPF 声明取封面在 zip 内的路径（EPUB3 properties=cover-image，EPUB2 meta[name=cover]）。</summary>
    public static string EpubCoverPath(string src)
    {
        try
        {
            using var archive = ZipFile.OpenRead(src);
            var containerRaw = ReadEntry(archive, "META-INF/container.xml");
            if (containerRaw is null) return "";
            var container = LoadXml(containerRaw);
            var rootfile = container.Descendants(ContainerNs + "rootfile").FirstOrDefault();
            var opfPath = rootfile?.Attribute("full-path")?.Value;
            if (string.IsNullOrEmpty(opfPath)) return "";
            var opfRaw = ReadEntry(archive, opfPath);
            if (opfRaw is null) return "";
            var opf = LoadXml(opfRaw);
            var baseDir = PyPath.DirName(opfPath);
            var items = opf.Descendants(OpfNs + "manifest")
                .SelectMany(manifest => manifest.Elements(OpfNs + "item"))
                .ToList();
            var byId = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                byId[item.Attribute("id")?.Value ?? ""] = item.Attribute("href")?.Value ?? "";
            }
            foreach (var item in items)
            {
                var properties = item.Attribute("properties")?.Value ?? "";
                if (properties.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("cover-image"))
                {
                    var href = item.Attribute("href")?.Value ?? "";
                    return PyPath.NormPath(PyPath.Join(baseDir, href));
                }
            }
            foreach (var element in opf.Root?.DescendantsAndSelf() ?? Enumerable.Empty<XElement>())
            {
                if (element.Name.LocalName != "meta" || element.Attribute("name")?.Value != "cover") continue;
                var content = (element.Attribute("content")?.Value ?? "").Trim();
                if (byId.TryGetValue(content, out var href) && !string.IsNullOrEmpty(href))
                {
                    return PyPath.NormPath(PyPath.Join(baseDir, href));
                }
                break;
            }
            return "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static Dictionary<string, string> ParseNcxVolumes(ZipArchive archive, string opfDir)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        XDocument ncx;
        try
        {
            var raw = ReadEntry(archive, PyPath.NormPath(PyPath.Join(opfDir, "toc.ncx")));
            if (raw is null) return result;
            ncx = LoadXml(raw);
        }
        catch (Exception)
        {
            return result;
        }
        var navMap = ncx.Descendants(NcxNs + "navMap").FirstOrDefault();
        if (navMap is null) return result;

        void Handle(XElement navPoint, string volume = "")
        {
            var label = (navPoint.Element(NcxNs + "navLabel")?.Element(NcxNs + "text")?.Value ?? "").Trim();
            var src = (navPoint.Element(NcxNs + "content")?.Attribute("src")?.Value ?? "").Trim();
            var children = navPoint.Elements(NcxNs + "navPoint").ToList();
            if (children.Count > 0)
            {
                if (src.Length > 0)
                {
                    var full = PyPath.NormPath(PyPath.Join(opfDir, src.Split('#')[0]));
                    result[full] = volume;
                }
                foreach (var child in children) Handle(child, label.Length > 0 ? label : volume);
            }
            else if (src.Length > 0)
            {
                var full = PyPath.NormPath(PyPath.Join(opfDir, src.Split('#')[0]));
                result[full] = volume;
            }
        }

        foreach (var navPoint in navMap.Elements(NcxNs + "navPoint")) Handle(navPoint);
        return result;
    }

    private static XDocument LoadXml(byte[] raw)
    {
        using var stream = new MemoryStream(raw);
        return XDocument.Load(stream);
    }

    private static byte[]? ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        if (entry is null) return null;
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>UTF-8 严格解码，失败回退 GBK errors=replace（与 parse_epub 一致）。</summary>
    private static string DecodeUtf8OrGbk(byte[] raw)
    {
        try
        {
            return StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(936, EncoderFallback.ReplacementFallback,
                new DecoderReplacementFallback("\uFFFD")).GetString(raw);
        }
    }
}