using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using NovelCrawler.Backend.Download;

namespace NovelCrawler.Backend.Comic;

/// <summary>漫画 PDF 写出/压缩/拆分（零第三方 PDF 库，JPEG 直嵌 DCTDecode），对齐 novel/comic.py 的同名函数。</summary>
public static class ComicPdfFile
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    public static void Write(string path, IReadOnlyList<byte[]> images)
    {
        var data = Build(images);
        File.WriteAllBytes(path, data);
    }

    /// <summary>逐页抽取内嵌图（无图页白页占位）→ 按质量档重编码 → 重建 PDF，对齐 compress_comic_pdf。</summary>
    public static void Compress(string src, string dst, string quality)
    {
        var pages = ReadPages(src);
        var images = new List<byte[]>(pages.Count);
        foreach (var page in pages) images.Add(ComicImages.Shrink(page, quality));
        Write(dst, images);
    }

    /// <summary>按固定页数拆为多卷「原名_拆N.pdf」，返回输出文件路径列表。</summary>
    public static List<string> Split(string src, int pagesPerPart, string outDir)
    {
        var pages = ReadPages(src);
        var baseName = Path.GetFileNameWithoutExtension(src);
        var outs = new List<string>();
        var start = 0;
        var index = 0;
        while (start < pages.Count)
        {
            index++;
            var end = Math.Min(start + pagesPerPart, pages.Count);
            var slice = pages.GetRange(start, end - start);
            var output = Path.Combine(outDir, $"{baseName}_拆{index}.pdf");
            Write(output, slice);
            outs.Add(output);
            start = end;
        }
        return outs;
    }

    /// <summary>按章节页区间拆分合集 PDF；目标文件已存在则跳过，返回 (拆分信息, 跳过数)。</summary>
    public static (List<JsonObject> Made, int Skipped) SplitChapters(
        string src, IReadOnlyList<JsonObject> chapters, string outDir)
    {
        var pages = ReadPages(src);
        var total = pages.Count;
        var made = new List<JsonObject>();
        var skipped = 0;
        foreach (var chapter in chapters)
        {
            var first = JsonUtil.Int(chapter["first_page"]);
            var last = JsonUtil.Int(chapter["last_page"]);
            if (first < 1 || last < first)
            {
                skipped++;
                continue;
            }
            first = Math.Min(first, total);
            last = Math.Min(last, total);
            var label = JsonUtil.Str(chapter["label"]);
            var name = Downloader.SafeFileName(label.Length > 0 ? label : $"第{first}页") + ".pdf";
            var output = Path.Combine(outDir, name);
            if (File.Exists(output))
            {
                skipped++;
                continue;
            }
            var slice = new List<byte[]>();
            for (var page = first - 1; page < last; page++) slice.Add(pages[page]);
            Write(output, slice);
            made.Add(new JsonObject
            {
                ["label"] = label,
                ["file"] = name,
                ["pages"] = last - first + 1,
            });
        }
        return (made, skipped);
    }

    /// <summary>由拆分结果构建 per_chapter 版 meta（卷分组沿用原 meta.volumes）。</summary>
    public static JsonObject BuildSplitMeta(JsonObject meta, IReadOnlyList<JsonObject> made)
    {
        var byLabel = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in made) byLabel[JsonUtil.Str(item["label"])] = item;
        var volumes = new JsonArray();
        var chapters = new JsonArray();
        foreach (var volume in meta["volumes"] as JsonArray ?? new JsonArray())
        {
            if (volume is not JsonObject volumeObj) continue;
            var volumeChapters = new JsonArray();
            foreach (var chapter in volumeObj["chapters"] as JsonArray ?? new JsonArray())
            {
                if (chapter is not JsonObject chapterObj) continue;
                var label = JsonUtil.Str(chapterObj["label"]);
                if (!byLabel.TryGetValue(label, out var entry)) continue;
                var item = new JsonObject
                {
                    ["chapter"] = chapterObj["chapter"]?.DeepClone(),
                    ["title"] = chapterObj["title"]?.DeepClone(),
                    ["label"] = chapterObj["label"]?.DeepClone(),
                    ["pdf"] = JsonUtil.Str(entry["file"]),
                    ["pages"] = JsonUtil.Int(entry["pages"]),
                };
                volumeChapters.Add(item);
                chapters.Add(item.DeepClone());
            }
            if (volumeChapters.Count > 0)
            {
                volumes.Add(new JsonObject
                {
                    ["volume"] = volumeObj["volume"]?.DeepClone(),
                    ["chapters"] = volumeChapters,
                });
            }
        }
        return new JsonObject
        {
            ["mode"] = "per_chapter",
            ["chapters"] = chapters,
            ["volumes"] = volumes,
        };
    }

    private static List<byte[]> ReadPages(string src)
    {
        if (!PdfImages.TryReadPages(src, out var pages))
        {
            throw new InvalidOperationException("PDF 解析失败");
        }
        return pages;
    }

    private static byte[] Build(IReadOnlyList<byte[]> images)
    {
        using var output = new MemoryStream();
        var offsets = new Dictionary<int, long>();
        var objectCount = 2 + images.Count * 3;

        void Ascii(string text) => output.Write(Latin1.GetBytes(text));
        void Begin(int number)
        {
            offsets[number] = output.Position;
            Ascii($"{number} 0 obj\n");
        }

        Ascii("%PDF-1.4\n");
        output.Write(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' });

        Begin(1);
        Ascii("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        Begin(2);
        var kids = string.Join(" ", Enumerable.Range(0, images.Count)
            .Select(index => $"{3 + index * 3} 0 R"));
        Ascii($"<< /Type /Pages /Kids [ {kids} ] /Count {images.Count} >>\nendobj\n");

        for (var index = 0; index < images.Count; index++)
        {
            var pageNumber = 3 + index * 3;
            var contentNumber = pageNumber + 1;
            var imageNumber = pageNumber + 2;
            var image = images[index];
            var size = ComicImages.JpegSize(image) ?? (1200, 1697);
            var width = Math.Max(1, size.Item1);
            var height = Math.Max(1, size.Item2);
            var pageWidth = (width * 72.0 / 96.0).ToString("0.###", CultureInfo.InvariantCulture);
            var pageHeight = (height * 72.0 / 96.0).ToString("0.###", CultureInfo.InvariantCulture);
            var content = Latin1.GetBytes(
                $"q\n{pageWidth} 0 0 {pageHeight} 0 0 cm\n/Im0 Do\nQ\n");

            Begin(pageNumber);
            Ascii("<< /Type /Page /Parent 2 0 R " +
                  $"/MediaBox [0 0 {pageWidth} {pageHeight}] " +
                  $"/Resources << /XObject << /Im0 {imageNumber} 0 R >> >> " +
                  $"/Contents {contentNumber} 0 R >>\nendobj\n");

            Begin(contentNumber);
            Ascii($"<< /Length {content.Length} >>\nstream\n");
            output.Write(content);
            Ascii("\nendstream\nendobj\n");

            Begin(imageNumber);
            Ascii("<< /Type /XObject /Subtype /Image " +
                  $"/Width {width} /Height {height} /ColorSpace /DeviceRGB " +
                  $"/BitsPerComponent 8 /Filter /DCTDecode /Length {image.Length} >>\nstream\n");
            output.Write(image);
            Ascii("\nendstream\nendobj\n");
        }

        var xrefOffset = output.Position;
        Ascii($"xref\n0 {objectCount + 1}\n0000000000 65535 f \n");
        for (var number = 1; number <= objectCount; number++)
        {
            Ascii($"{offsets[number]:D10} 00000 n \n");
        }
        Ascii($"trailer\n<< /Size {objectCount + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return output.ToArray();
    }
}