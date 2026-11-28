using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Search;

/// <summary>书名清洗，对齐 novel/title_clean.py。</summary>
public static class TitleClean
{
    private static readonly string[] NoiseSuffix =
    {
        "txt全集下载", "txt小说下载", "txt全集阅读", "txt全文阅读", "txt电子书",
        "txt全集", "txt下载", "txt阅读",
        "全集下载", "全文阅读", "最新章节列表", "最新章节", "免费阅读",
        "无弹窗阅读", "无弹窗", "手机阅读", "在线阅读", "小说下载",
        "全集阅读", "全文免费阅读", "完本", "全本", "电子书下载",
    };

    private static readonly string[] NoiseByLengthDesc =
        NoiseSuffix.OrderByDescending(item => item.Length).ToArray();

    private static readonly Regex TailJunk =
        new(@"[\s_\-—·,，。.；;：:!！?？'""“”‘’()（）\[\]【】]+$", RegexOptions.Compiled);

    public static string Clean(string title)
    {
        var t = (title ?? "").Trim();
        if (t.Length == 0) return t;
        t = TailJunk.Replace(t, "").Trim();
        var low = t.ToLowerInvariant();
        if (low.EndsWith(".txt", StringComparison.Ordinal) && t.Length > 5)
        {
            t = t[..^4].Trim();
            low = t.ToLowerInvariant();
        }

        var changed = true;
        while (changed && t.Length > 2)
        {
            changed = false;
            foreach (var noise in NoiseByLengthDesc)
            {
                if (t.Length > noise.Length + 1 && low.EndsWith(noise, StringComparison.Ordinal))
                {
                    t = t[..^noise.Length].Trim();
                    low = t.ToLowerInvariant();
                    changed = true;
                    break;
                }
            }
        }

        return TailJunk.Replace(t, "").Trim();
    }
}