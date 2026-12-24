using System.Text;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Reading;

public sealed class TxtChapter
{
    public int Idx { get; init; }
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>TXT 阅读器，对齐 novel/reader.py（【章节】第N章 + == 标题 ==，按 (mtime,size) 缓存）。</summary>
public static class TxtBookReader
{
    private static readonly Regex ChapterMark =
        new(@"^【章节】第(\d+|[一二三四五六七八九十百千零两]+)章$", RegexOptions.Compiled);
    private static readonly Regex HeadLine =
        new(@"^==\s*(.+?)\s*==$", RegexOptions.Compiled);

    private static readonly Dictionary<string, (DateTime Mtime, long Size, List<TxtChapter> Chapters)> Cache =
        new(StringComparer.Ordinal);
    private static readonly object CacheGate = new();

    public static List<TxtChapter> ParseTxt(string path)
    {
        var text = ReadUniversal(path);
        var chapters = ParseMarked(text);
        if (chapters.Count == 0 && !string.IsNullOrWhiteSpace(text))
        {
            chapters.Add(new TxtChapter
            {
                Idx = 1,
                Title = Path.GetFileNameWithoutExtension(path),
                Text = text.Trim(),
            });
        }
        return chapters;
    }

    internal static List<TxtChapter> ParseMarked(string text)
    {
        var chapters = new List<TxtChapter>();
        TxtChapter? cur = null;
        var buffer = new List<string>();
        var lines = text.TrimStart('\uFEFF').Split('\n');
        var count = text.Length > 0 && text[^1] == '\n' ? lines.Length - 1 : lines.Length;
        if (text.Length == 0) count = 0;
        for (var i = 0; i < count; i++)
        {
            var line = lines[i];
            var stripped = line.Trim();
            if (ChapterMark.IsMatch(stripped))
            {
                if (cur is not null)
                {
                    cur.Text = string.Join("\n", buffer).Trim();
                    chapters.Add(cur);
                }
                cur = new TxtChapter { Idx = chapters.Count + 1 };
                buffer = new List<string>();
                continue;
            }
            if (cur is null) continue;
            var head = HeadLine.Match(stripped);
            if (head.Success && cur.Title.Length == 0)
            {
                cur.Title = head.Groups[1].Value.Trim();
                continue;
            }
            buffer.Add(line);
        }
        if (cur is not null)
        {
            cur.Text = string.Join("\n", buffer).Trim();
            chapters.Add(cur);
        }
        return chapters;
    }

    private static List<TxtChapter> LoadCached(string path)
    {
        DateTime mtime;
        long size;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return new List<TxtChapter>();
            mtime = info.LastWriteTimeUtc;
            size = info.Length;
        }
        catch (IOException)
        {
            return new List<TxtChapter>();
        }
        lock (CacheGate)
        {
            if (Cache.TryGetValue(path, out var hit) && hit.Mtime == mtime && hit.Size == size)
            {
                return hit.Chapters;
            }
            var chapters = ParseTxt(path);
            Cache[path] = (mtime, size, chapters);
            if (Cache.Count > 50)
            {
                var oldest = Cache.MinBy(pair => pair.Value.Mtime).Key;
                Cache.Remove(oldest);
            }
            return chapters;
        }
    }

    public static (string Title, List<TxtChapter> Chapters) ReadMeta(string path)
    {
        return (Path.GetFileNameWithoutExtension(path), LoadCached(path));
    }

    public static TxtChapter? ReadChapter(string path, int idx)
    {
        foreach (var chapter in LoadCached(path))
        {
            if (chapter.Idx == idx) return chapter;
        }
        return null;
    }

    /// <summary>Python 文本模式读取：UTF-8 errors=replace + 通用换行（\r\n、\r → \n）。</summary>
    private static string ReadUniversal(string path)
    {
        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(path);
        }
        catch (IOException)
        {
            return "";
        }
        var text = DecodeUtf8Replace(raw);
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    public static string DecodeUtf8Replace(byte[] raw)
    {
        return Encoding.UTF8.GetString(raw);
    }
}
