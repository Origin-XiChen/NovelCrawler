using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Reading;

namespace NovelCrawler.Backend.Mobile;

/// <summary>手机离线包（与 novel/mobile_bundle.py 同语义）：整本书打成 ZIP，手机导入后断网可读。</summary>
public sealed class MobileBundle
{
    public const int BundleVersion = 2;

    private static readonly XNamespace ContainerNs = "urn:oasis:names:tc:opendocument:xmlns:container";
    private static readonly XNamespace OpfNs = "http://www.idpf.org/2007/opf";

    private static readonly Regex AssetRef =
        new("/api/epub_asset\\?[^\"'()\\s]*?[&?]path=([^\"'()\\s]+)", RegexOptions.Compiled);

    private static readonly Regex LegacyH2 =
        new("<h2[^>]*id=[\"']c\\d+[\"']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ImageExt =
        { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".svg" };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly CoverStore _covers;

    public MobileBundle(CoverStore covers) => _covers = covers;

    private static string ChapterName(int idx) => $"chapters/{idx:00000}.json";

    private static string AssetName(int seq, string assetPath)
    {
        var ext = Path.GetExtension(assetPath).ToLowerInvariant();
        if (ext.Length < 1 || ext.Length > 6) ext = ".bin";
        return $"assets/{seq:0000}{ext}";
    }

    private static string Serialize(JsonNode node) => node.ToJsonString(JsonOptions);

    private static void WriteText(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteStored(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static void Report(Action<int, int>? onStage, int done, int total)
    {
        if (onStage is not null && (done % 20 == 0 || done >= total))
        {
            try
            {
                onStage(done, total);
            }
            catch
            {
                // 进度回调失败不影响打包
            }
        }
    }

    private static string Unquote(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static (long Size, double Mtime) Stat(string src)
    {
        try
        {
            var info = new FileInfo(src);
            if (!info.Exists) return (0, 0);
            var mtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0;
            return (info.Length, mtime);
        }
        catch (IOException)
        {
            return (0, 0);
        }
    }

    /// <summary>EPUB 章节数：只读 OPF 的 spine；spine 只有 1 项时按旧版 h2 锚点回退。</summary>
    public static int EpubChapterCount(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var containerRaw = ReadEntry(archive, "META-INF/container.xml");
            if (containerRaw is null) return 0;
            var container = XDocument.Load(new MemoryStream(containerRaw));
            var rootfile = container.Descendants(ContainerNs + "rootfile").FirstOrDefault();
            var opfPath = rootfile?.Attribute("full-path")?.Value;
            if (string.IsNullOrEmpty(opfPath)) return 0;
            var opfRaw = ReadEntry(archive, opfPath);
            if (opfRaw is null) return 0;
            var opf = XDocument.Load(new MemoryStream(opfRaw));
            var baseDir = PyPath.DirName(opfPath);
            var manifest = new Dictionary<string, string>(StringComparer.Ordinal);
            var manifestElement = opf.Root?.Elements(OpfNs + "manifest").FirstOrDefault();
            if (manifestElement is not null)
            {
                foreach (var item in manifestElement.Elements(OpfNs + "item"))
                {
                    var id = item.Attribute("id")?.Value;
                    if (id is null) continue;
                    manifest[id] = item.Attribute("href")?.Value ?? "";
                }
            }
            var hrefs = new List<string>();
            var spine = opf.Root?.Elements(OpfNs + "spine").FirstOrDefault();
            if (spine is not null)
            {
                foreach (var itemref in spine.Elements(OpfNs + "itemref"))
                {
                    var idref = itemref.Attribute("idref")?.Value;
                    if (idref is null || !manifest.TryGetValue(idref, out var href)) continue;
                    hrefs.Add(PyPath.NormPath(PyPath.Join(baseDir, href)));
                }
            }
            if (hrefs.Count != 1) return hrefs.Count;
            var chapterRaw = ReadEntry(archive, hrefs[0]);
            if (chapterRaw is null) return 0;
            var text = Encoding.UTF8.GetString(chapterRaw);
            var count = LegacyH2.Matches(text).Count;
            return count > 0 ? count : 1;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Xml.XmlException
                                       or UnauthorizedAccessException)
        {
            return 0;
        }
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

    /// <summary>导出整本 TXT/EPUB，返回写入 manifest.json 的内容。</summary>
    public JsonObject NovelBundle(string src, string outPath, JsonArray rules, Action<int, int>? onStage = null)
    {
        var fname = Path.GetFileName(src);
        var stem = Path.GetFileNameWithoutExtension(fname);
        var isEpub = fname.EndsWith(".epub", StringComparison.OrdinalIgnoreCase);
        var toc = new JsonArray();
        var assets = new JsonObject();
        var cover = "";
        JsonObject manifest;

        using (var zip = ZipFile.Open(outPath, ZipArchiveMode.Create))
        {
            if (isEpub)
            {
                var chapters = EpubReader.Parse(src);
                var total = chapters.Count;
                foreach (var chapter in chapters)
                {
                    var idx = chapter.Idx;
                    var html = chapter.Html ?? "";
                    WriteText(zip, ChapterName(idx), Serialize(new JsonObject
                    {
                        ["idx"] = idx,
                        ["title"] = chapter.Title,
                        ["html"] = html,
                        ["text"] = chapter.Text,
                    }));
                    toc.Add(new JsonObject
                    {
                        ["idx"] = idx,
                        ["title"] = chapter.Title,
                        ["volume"] = chapter.Volume ?? "",
                        ["path"] = chapter.Path,
                    });
                    foreach (Match match in AssetRef.Matches(html))
                    {
                        var assetPath = Unquote(match.Groups[1].Value);
                        if (assets.ContainsKey(assetPath)) continue;
                        byte[] data;
                        try
                        {
                            data = EpubReader.ReadAsset(src, assetPath);
                        }
                        catch
                        {
                            continue;
                        }
                        var arc = AssetName(assets.Count + 1, assetPath);
                        assets[assetPath] = arc;
                        WriteStored(zip, arc, data);
                        if (cover.Length == 0 && IsImage(assetPath) &&
                            Path.GetFileName(assetPath).ToLowerInvariant().Contains("cover"))
                        {
                            cover = arc;
                        }
                    }
                    Report(onStage, idx, total);
                }
                var coverPath = EpubReader.EpubCoverPath(src);
                if (coverPath.Length > 0 && !assets.ContainsKey(coverPath))
                {
                    try
                    {
                        var arc = AssetName(assets.Count + 1, coverPath);
                        WriteStored(zip, arc, EpubReader.ReadAsset(src, coverPath));
                        assets[coverPath] = arc;
                    }
                    catch
                    {
                        // 封面资源缺失时忽略，不影响正文
                    }
                }
                if (cover.Length == 0)
                {
                    cover = assets[coverPath] is JsonNode node ? JsonUtil.Str(node) : "";
                    if (cover.Length == 0) cover = AddSidecarCover(zip, fname, assets);
                }
            }
            else
            {
                var chapters = TxtBookReader.ParseTxt(src);
                var total = chapters.Count;
                var hasRules = rules.Count > 0;
                foreach (var chapter in chapters)
                {
                    var idx = chapter.Idx;
                    var text = chapter.Text;
                    if (hasRules) text = HtmlBookParser.CleanText(text, rules);
                    WriteText(zip, ChapterName(idx), Serialize(new JsonObject
                    {
                        ["idx"] = idx,
                        ["title"] = chapter.Title,
                        ["text"] = text,
                    }));
                    toc.Add(new JsonObject
                    {
                        ["idx"] = idx,
                        ["title"] = chapter.Title,
                    });
                    Report(onStage, idx, total);
                }
                cover = AddSidecarCover(zip, fname, assets);
            }

            var (size, mtime) = Stat(src);
            manifest = new JsonObject
            {
                ["bundle_version"] = BundleVersion,
                ["kind"] = isEpub ? "epub" : "txt",
                ["id"] = $"novel:{fname}",
                ["title"] = stem,
                ["file"] = fname,
                ["chapters"] = toc,
                ["total"] = toc.Count,
                ["assets"] = assets,
                ["cover"] = cover,
                ["src_size"] = size,
                ["src_mtime"] = mtime,
                ["generated"] = (long)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0),
            };
            WriteText(zip, "manifest.json", Serialize(manifest));
        }
        return manifest;
    }

    private static bool IsImage(string path)
    {
        var lower = path.ToLowerInvariant();
        return ImageExt.Any(lower.EndsWith);
    }

    private string AddSidecarCover(ZipArchive zip, string fname, JsonObject assets)
    {
        try
        {
            var path = _covers.EnsureCover(fname);
            if (path.Length == 0) return "";
            byte[] data;
            try
            {
                data = File.ReadAllBytes(path);
            }
            catch (IOException)
            {
                return "";
            }
            if (data.Length == 0) return "";
            var arc = AssetName(assets.Count + 1, path);
            WriteStored(zip, arc, data);
            assets[Path.GetFileName(path)] = arc;
            return arc;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>读取已生成包里的 manifest.json（用于打包完成后回填大小/校验）。</summary>
    public static JsonObject ReadManifest(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var raw = ReadEntry(archive, "manifest.json");
            if (raw is null) return new JsonObject();
            return JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }
}