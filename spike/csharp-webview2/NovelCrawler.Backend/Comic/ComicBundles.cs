using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using NovelCrawler.Backend.Mobile;

namespace NovelCrawler.Backend.Comic;

/// <summary>漫画离线包（逐页 JPEG + manifest.json），对齐 novel/mobile_bundle.py。</summary>
public static class ComicBundles
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonObject ComicBundle(string src, string outPath, JsonNode? meta, string title,
        Action<int, int>? onStage)
    {
        var fname = Path.GetFileName(src);
        var bookTitle = title.Trim();
        if (bookTitle.Length == 0) bookTitle = Path.GetFileName(Path.GetDirectoryName(src) ?? "");
        var (size, mtime) = Stat(src);
        if (!PdfImages.TryReadPages(src, out var pages))
        {
            throw new InvalidDataException("PDF 无法解析");
        }
        var total = pages.Count;
        using (var archive = ZipFile.Open(outPath, ZipArchiveMode.Create))
        {
            for (var i = 1; i <= total; i++)
            {
                WriteEntry(archive, $"pages/{i:0000}.jpg", pages[i - 1], CompressionLevel.NoCompression);
                Report(onStage, i, total);
            }
            var manifest = new JsonObject
            {
                ["bundle_version"] = MobileBundle.BundleVersion,
                ["kind"] = "comic",
                ["id"] = $"comic:{bookTitle}/{fname}",
                ["title"] = bookTitle,
                ["file"] = fname,
                ["chapters"] = new JsonArray(),
                ["total"] = total,
                ["num_pages"] = total,
                ["meta"] = MetaValue(meta),
                ["assets"] = new JsonObject(),
                ["cover"] = total > 0 ? "pages/0001.jpg" : "",
                ["src_size"] = size,
                ["src_mtime"] = mtime,
                ["generated"] = JsonUtil.NowSeconds(),
            };
            WriteEntry(archive, "manifest.json",
                JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJson), CompressionLevel.Optimal);
            return manifest;
        }
    }

    public static JsonObject ComicBundleAll(string bookDir, string title, List<string> pdfs, string outPath,
        JsonNode? meta, Action<int, int>? onStage)
    {
        var counts = new List<(string Name, int Count, List<byte[]> Pages)>();
        var totalPages = 0;
        var newest = 0.0;
        long totalSize = 0;
        foreach (var fname in pdfs)
        {
            var path = Path.Combine(bookDir, fname);
            if (!File.Exists(path)) continue;
            if (!PdfImages.TryReadPages(path, out var pages)) continue;
            counts.Add((fname, pages.Count, pages));
            totalPages += pages.Count;
            try
            {
                var info = new FileInfo(path);
                var mtime = (info.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;
                if (mtime > newest) newest = mtime;
                totalSize += info.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var done = 0;
        var chapters = new JsonArray();
        using (var archive = ZipFile.Open(outPath, ZipArchiveMode.Create))
        {
            foreach (var (fname, count, pages) in counts)
            {
                var label = Path.GetFileNameWithoutExtension(fname);
                var start = done + 1;
                foreach (var page in pages)
                {
                    done++;
                    WriteEntry(archive, $"pages/{done:0000}.jpg", page, CompressionLevel.NoCompression);
                    Report(onStage, done, totalPages);
                }
                chapters.Add(new JsonObject
                {
                    ["label"] = label,
                    ["from"] = start,
                    ["pages"] = count,
                });
            }
            var manifest = new JsonObject
            {
                ["bundle_version"] = MobileBundle.BundleVersion,
                ["kind"] = "comic",
                ["id"] = $"comic:{title}/__all__",
                ["title"] = title,
                ["file"] = "__all__",
                ["chapters"] = chapters,
                ["total"] = done,
                ["num_pages"] = done,
                ["meta"] = MetaValue(meta),
                ["assets"] = new JsonObject(),
                ["cover"] = done > 0 ? "pages/0001.jpg" : "",
                ["src_size"] = totalSize,
                ["src_mtime"] = newest,
                ["generated"] = JsonUtil.NowSeconds(),
            };
            WriteEntry(archive, "manifest.json",
                JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJson), CompressionLevel.Optimal);
            return manifest;
        }
    }

    private static JsonNode? MetaValue(JsonNode? meta) =>
        meta is null || !JsonUtil.Truthy(meta) ? null : meta.DeepClone();

    private static (long Size, double Mtime) Stat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return (info.Length, (info.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    private static void Report(Action<int, int>? onStage, int done, int total)
    {
        if (onStage is null || (done % 20 != 0 && done < total)) return;
        try
        {
            onStage(done, total);
        }
        catch
        {
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] data, CompressionLevel level)
    {
        var entry = archive.CreateEntry(name, level);
        using var stream = entry.Open();
        stream.Write(data);
    }
}