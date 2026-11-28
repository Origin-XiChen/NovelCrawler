using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Download;

/// <summary>TXT → EPUB，对齐 gui_server.py 的 /api/convert。</summary>
public sealed class Converter
{
    private static readonly Regex ChapterSplit = new(@"【章节】第\d+章", RegexOptions.Compiled);
    private static readonly Regex TitleFind = new(@"==\s*([^=]{1,60}?)\s*==", RegexOptions.Compiled);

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
            var segs = ChapterSplit.Split(text);
            var titles = TitleFind.Matches(text).Select(match => match.Groups[1].Value).ToList();
            var chapters = new List<JsonObject>();
            for (var i = 1; i < segs.Length; i++)
            {
                var seg = segs[i].Trim();
                if (seg.Length == 0) continue;
                var title = (i - 1 < titles.Count ? titles[i - 1] : $"第{i}章").Trim();
                chapters.Add(new JsonObject
                {
                    ["title"] = title.Length > 0 ? title : $"第{i}章",
                    ["text"] = seg,
                });
            }
            if (chapters.Count == 0)
            {
                var blocks = new List<string>();
                foreach (var block in text.Split("\n\n"))
                {
                    var trimmed = block.Trim();
                    if (trimmed.Length == 0) continue;
                    blocks.Add(trimmed);
                    if (blocks.Count >= 500) break;
                }
                for (var i = 0; i < blocks.Count; i++)
                {
                    chapters.Add(new JsonObject { ["title"] = $"第{i + 1}章", ["text"] = blocks[i] });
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