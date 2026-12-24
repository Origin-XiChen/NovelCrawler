using System.Text;
using System.Text.Json.Nodes;
using NovelCrawler.Backend.Reading;

namespace NovelCrawler.Backend.Download;

/// <summary>TXT → EPUB，对齐 gui_server.py 的 /api/convert。</summary>
public sealed class Converter
{
    private readonly BookFiles _files;
    private readonly CoverStore _covers;

    public Converter(BookFiles files, CoverStore covers)
    {
        _files = files;
        _covers = covers;
    }

    public (int Status, JsonObject Body) Convert(string fname)
    {
        if (!fname.ToLowerInvariant().EndsWith(".txt", StringComparison.Ordinal))
        {
            return (400, new JsonObject { ["error"] = "仅支持 TXT 转 EPUB" });
        }
        var src = _files.ResolveBookFile(fname);
        if (src is null)
        {
            return (404, new JsonObject { ["error"] = "文件不存在" });
        }
        var outDir = Path.GetDirectoryName(src) ?? "";
        try
        {
            // Python 以文本模式读取（通用换行）——统一成 \n 再切分，避免段尾残留 \r
            var text = File.ReadAllText(src, new UTF8Encoding(false)).Replace("\r\n", "\n").Replace('\r', '\n');
            var chapters = new List<JsonObject>();
            foreach (var chapter in TxtBookReader.ParseMarked(text))
            {
                chapters.Add(new JsonObject
                {
                    ["title"] = chapter.Title.Length > 0 ? chapter.Title : $"第{chapter.Idx}章",
                    ["text"] = chapter.Text,
                });
            }
            if (chapters.Count == 0)
            {
                // 无分章标记时只限制目录长度，不能截掉第 500 段之后的正文。
                var blocks = text.Split("\n\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                foreach (var group in blocks.Chunk(Math.Max(1, (blocks.Length + 499) / 500)))
                {
                    chapters.Add(new JsonObject { ["title"] = $"第{chapters.Count + 1}章", ["text"] = string.Join("\n\n", group) });
                }
            }
            if (chapters.Count == 0)
            {
                return (400, new JsonObject { ["error"] = "文件内容为空" });
            }

            var stem = Path.GetFileNameWithoutExtension(fname);
            var bookTitle = stem.Split('[')[0].Trim();
            if (bookTitle.Length == 0) bookTitle = "小说";
            var outPath = Path.Combine(outDir, stem + ".epub");
            var cover = Array.Empty<byte>();
            try
            {
                cover = _covers.CoverBytesFor(fname);
            }
            catch (Exception)
            {
                // 与 Python 一致：封面失败不影响导出
            }
            EpubWriter.Write(bookTitle, "TXT转换", chapters, outPath, cover.Length > 0 ? cover : null);
            return (200, new JsonObject
            {
                ["ok"] = true,
                ["file"] = Path.GetFileName(outPath),
                ["chapters"] = chapters.Count,
                ["size"] = new FileInfo(outPath).Length,
            });
        }
        catch (Exception exc)
        {
            return (500, new JsonObject { ["error"] = $"转换失败: {exc.Message}" });
        }
    }
}
