using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Download;

/// <summary>EPUB 导出器，逐字对齐 novel/exporter.py write_epub（ZIP_STORED、mimetype 首位）。</summary>
public static class EpubWriter
{
    private static string Esc(string? value)
    {
        var text = value ?? "";
        return text.Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&#x27;");
    }

    private static string ImgMediaType(byte[] data)
    {
        if (data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (data.Length >= 6)
        {
            var head = Encoding.ASCII.GetString(data, 0, 6);
            if (head is "GIF87a" or "GIF89a") return "image/gif";
        }
        if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P') return "image/webp";
        if (data.Length >= 2 && data[0] == 'B' && data[1] == 'M') return "image/bmp";
        return "image/jpeg";
    }

    private static string Xhtml(string title, string body)
    {
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
               "<!DOCTYPE html>\n" +
               "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:epub=\"http://www.idpf.org/2007/ops\">\n" +
               $"<head><title>{title}</title></head>\n" +
               "<body>\n" +
               body + "\n" +
               "</body>\n" +
               "</html>\n";
    }

    public static string Write(
        string bookTitle,
        string sourceName,
        List<JsonObject> chapters,
        string outPath,
        byte[]? cover = null,
        Dictionary<string, byte[]>? images = null,
        string? bookKey = null)
    {
        if (chapters.Count == 0) throw new DownloadFailureException("没有可导出的章节，未写入 EPUB");
        var titleSeed = bookTitle.Length > 0 ? bookTitle : "novel";
        var uid = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(titleSeed))).ToLowerInvariant()[..16];
        var safeTitle = Esc(bookTitle.Length > 0 ? bookTitle : "小说");

        var chapFiles = new List<(string Name, string Content)>();
        var navPoints = new List<string>();
        var manifestItems = new List<string>();
        var spineItems = new List<string>();
        var imgManifest = new List<string>();

        for (var i = 1; i <= chapters.Count; i++)
        {
            var chapter = chapters[i - 1];
            var fname = $"chap{i}.xhtml";
            var rawTitle = JsonUtil.Str(chapter["title"]);
            var title = Esc(rawTitle.Length > 0 ? rawTitle : $"第{i}章");
            var text = JsonUtil.Str(chapter["text"]);
            var paragraphs = string.Join("", text.Split('\n')
                .Where(line => line.Trim().Length > 0)
                .Select(line => $"<p>{Esc(line)}</p>"));
            if (paragraphs.Length == 0) paragraphs = "<p></p>";

            var imgsHtml = "";
            if (chapter["images"] is JsonArray chapterImages)
            {
                foreach (var image in chapterImages)
                {
                    var imgName = JsonUtil.Str(image);
                    imgsHtml += $"<p><img src=\"images/{Esc(imgName)}\" alt=\"\" style=\"max-width:100%; display:block; margin:8px auto\"/></p>";
                }
            }

            chapFiles.Add((fname, Xhtml(title, $"<h2>{title}</h2>{imgsHtml}{paragraphs}")));
            navPoints.Add($"<navPoint id=\"c{i}\" playOrder=\"{i}\"><navLabel><text>{title}</text></navLabel><content src=\"{fname}\"/></navPoint>");
            manifestItems.Add($"<item id=\"c{i}\" href=\"{fname}\" media-type=\"application/xhtml+xml\"/>");
            spineItems.Add($"<itemref idref=\"c{i}\"/>");
            if (chapter["images"] is JsonArray imgs)
            {
                foreach (var image in imgs)
                {
                    var imgName = JsonUtil.Str(image);
                    var bytes = images is not null && images.TryGetValue(imgName, out var found) ? found : Array.Empty<byte>();
                    imgManifest.Add($"<item id=\"img_{i}_{Esc(imgName)}\" href=\"images/{Esc(imgName)}\" media-type=\"{ImgMediaType(bytes)}\"/>");
                }
            }
        }

        var coverItem = "";
        var coverMeta = "";
        var coverName = "";
        var coverBytes = Array.Empty<byte>();
        if (cover is { Length: > 0 })
        {
            var coverMime = ImgMediaType(cover);
            var coverExt = coverMime switch
            {
                "image/png" => "png",
                "image/gif" => "gif",
                "image/webp" => "webp",
                "image/bmp" => "bmp",
                _ => "jpg",
            };
            coverName = $"cover.{coverExt}";
            coverItem = $"<item id=\"cover-image\" href=\"images/{coverName}\" media-type=\"{coverMime}\" properties=\"cover-image\"/>";
            coverMeta = "\n    <meta name=\"cover\" content=\"cover-image\"/>";
            coverBytes = cover;
        }

        const string containerXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                                    "<container version=\"1.0\" xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\">\n" +
                                    "  <rootfiles>\n" +
                                    "    <rootfile full-path=\"OEBPS/content.opf\" media-type=\"application/oebps-package+xml\"/>\n" +
                                    "  </rootfiles>\n" +
                                    "</container>\n";

        var manifestBlock = string.Join("\n", manifestItems.Select(item => "    " + item));
        var imgBlock = string.Join("\n", imgManifest.Select(item => "    " + item));
        var coverLine = coverItem.Length > 0 ? "    " + coverItem : "";
        var spineBlock = string.Join("\n", spineItems.Select(item => "    " + item));
        var modified = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        var contentOpf = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                         "<package xmlns=\"http://www.idpf.org/2007/opf\" version=\"3.0\" unique-identifier=\"bookid\" xml:lang=\"zh-CN\">\n" +
                         "  <metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\">\n" +
                         $"    <dc:identifier id=\"bookid\">urn:uuid:{uid}</dc:identifier>\n" +
                         $"    <dc:title>{safeTitle}</dc:title>\n" +
                         "    <dc:language>zh-CN</dc:language>\n" +
                         "    <dc:creator>网络小说</dc:creator>\n" +
                         $"    <dc:source>{Esc(sourceName)}</dc:source>\n" +
                         $"    <meta property=\"dcterms:modified\">{modified}</meta>{coverMeta}\n" +
                         "  </metadata>\n" +
                         "  <manifest>\n" +
                         manifestBlock + "\n" +
                         "    <item id=\"ncx\" href=\"toc.ncx\" media-type=\"application/x-dtbncx+xml\"/>\n" +
                         imgBlock + "\n" +
                         coverLine + "\n" +
                         "  </manifest>\n" +
                         "  <spine toc=\"ncx\">\n" +
                         spineBlock + "\n" +
                         "  </spine>\n" +
                         "</package>\n";

        var tocNcx = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                     "<ncx xmlns=\"http://www.daisy.org/z3986/2005/ncx/\" version=\"2005-1\">\n" +
                     "  <head>\n" +
                     $"    <meta name=\"dtb:uid\" content=\"urn:uuid:{uid}\"/>\n" +
                     "    <meta name=\"dtb:depth\" content=\"1\"/>\n" +
                     "  </head>\n" +
                     $"  <docTitle><text>{safeTitle}</text></docTitle>\n" +
                     "  <docAuthor><text>网络小说</text></docAuthor>\n" +
                     "  <navMap>\n" +
                     string.Join("\n", navPoints) + "\n" +
                     "  </navMap>\n" +
                     "</ncx>\n";

        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // ZIP 目录在 Dispose 时才写完；同目录临时文件关闭后再替换，失败时保留旧书。
        var tmp = outPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                if (bookKey is not null) zip.Comment = DownloadTarget.EpubComment(bookKey);
                WriteEntry(zip, "mimetype", "application/epub+zip");
                WriteEntry(zip, "META-INF/container.xml", containerXml);
                WriteEntry(zip, "OEBPS/content.opf", contentOpf);
                WriteEntry(zip, "OEBPS/toc.ncx", tocNcx);
                foreach (var (name, content) in chapFiles)
                {
                    WriteEntry(zip, "OEBPS/" + name, content);
                }
                if (images is not null)
                {
                    foreach (var (name, bytes) in images)
                    {
                        WriteBytes(zip, "OEBPS/images/" + name, bytes);
                    }
                }
                if (coverBytes.Length > 0 && coverName.Length > 0)
                {
                    WriteBytes(zip, "OEBPS/images/" + coverName, coverBytes);
                }
            }
            File.Move(tmp, outPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return outPath;
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        WriteBytes(zip, name, Encoding.UTF8.GetBytes(content));
    }

    private static void WriteBytes(ZipArchive zip, string name, byte[] content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using var entryStream = entry.Open();
        entryStream.Write(content, 0, content.Length);
    }
}
