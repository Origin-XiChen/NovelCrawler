using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Download;

namespace NovelCrawler.Backend.Opds;

/// <summary>wenku8 主站抓取失败。</summary>
public sealed class Wenku8Exception : Exception
{
    public Wenku8Exception(string message) : base(message)
    {
    }
}

internal sealed class TocChapter
{
    public string Title = "";
    public string Url = "";
    public string? Volume;
}

/// <summary>wenku8 本地直抓，逐字对齐 novel/wenku8.py（目录解析 → 并发抓章 → 本地生成 EPUB）。</summary>
internal static class Wenku8
{
    private const string MainSite = "https://www.wenku8.net";

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
                                 DecompressionMethods.Brotli,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly Regex EpubIdRe = new("/epub/(\\d+)\\.epub", RegexOptions.Compiled);

    private static readonly Regex SiteRe = new(
        @"https?://(?:www\.)?wenku8\.(?:net|cc)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ChapterLinkRe = new("href=\"([^\"]*?(?:\\d{4,}|/\\d+/)\\.htm)\"[^>]*>([^<]{2,60})<",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TocLinkRe = new("href=\"(/novel/\\d+/\\d+/index\\.htm)\"", RegexOptions.Compiled);
    private static readonly Regex ContentRe = new("<div\\s+id=\"content\"[^>]*>([\\s\\S]*?)</div>", RegexOptions.Compiled);
    private static readonly Regex TrRe = new("<tr[^>]*>([\\s\\S]*?)</tr>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VcssRe = new("<td\\s+class=\"vcss\"[^>]*>([^<]*)</td>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CcssRe = new("<td\\s+class=\"ccss\"[^>]*>([\\s\\S]*?)</td>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AHrefRe = new("<a\\s+href=\"([^\"]+)\"[^>]*>([^<]+)</a>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ImgSrcRe = new("<img[^>]*\\bsrc\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DivImageRe = new("<div\\s+class=\"divimage\"[^>]*>([\\s\\S]*?)</div>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ImageExtRe = new("\\.(jpe?g|png|gif|webp)(?:[?#]|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ChapterTitleRe = new("^第\\s*(\\d+|[一二三四五六七八九十百千零两]+)\\s*章", RegexOptions.Compiled);
    private static readonly Regex TagRe = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex LineBreakRe = new("\\r\\n|\\r|\\n|\\v|\\f|\\u001c|\\u001d|\\u001e|\\u0085|\\u2028|\\u2029",
        RegexOptions.Compiled);

    private static readonly string[] FooterNoise =
    {
        "本文来自", "轻小说文库", "http://www.wenku8.com", "www.wenku8.com",
        "扫图", "录入", "修图", "校对", "转载", "轻之国度",
    };

    private static readonly string[] HeaderNoise =
    {
        "推一下!", "举报/报错", "文库分类", "小说作者", "文章状态", "最后更新",
        "全文长度", "加入文库", "Telegram", "查看全部吐槽",
    };

    public static string? ExtractBookId(string? epubUrl)
    {
        var match = EpubIdRe.Match(epubUrl ?? "");
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// 主站被 Cloudflare 挑战（403 Cf-Mitigated: challenge）时自动改用镜像站。
    /// 2026-12 实测 www.wenku8.net 全站 403，www.wenku8.cc 正常返回同一份内容。
    /// </summary>
    // .cc 是 2026-12 实测可用的镜像；.net 被 Cloudflare 挑战（403），
    // 放后面只作 CF 放行时的备选，别让每次冷启动先吃一次 403。
    private static readonly string[] Sites =
    {
        "https://www.wenku8.cc",
        "https://www.wenku8.net",
    };

    private static int _siteIndex;

    private static string RewriteSite(string url, string site)
    {
        if (url.Contains("wenku8.net", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("wenku8.cc", StringComparison.OrdinalIgnoreCase))
        {
            return SiteRe.Replace(url, site);
        }
        return url;
    }

    private static string Fetch(string url, int timeout = 30, int retries = 3)
    {
        Exception? last = null;
        var start = Volatile.Read(ref _siteIndex);
        for (var step = 0; step < Sites.Length; step++)
        {
            var index = (start + step) % Sites.Length;
            var target = RewriteSite(url, Sites[index]);
            try
            {
                var text = FetchFrom(target, timeout, retries);
                Volatile.Write(ref _siteIndex, index);
                return text;
            }
            catch (HttpRequestException ex)
            {
                // 403/解析失败都换下一个站点再试
                last = ex;
            }
        }
        throw last ?? new HttpRequestException($"请求失败: {url}");
    }

    private static string FetchFrom(string url, int timeout, int retries)
    {
        Exception? last = null;
        var origin = Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            ? parsed.GetLeftPart(UriPartial.Authority) + "/"
            : "https://www.wenku8.net/";
        for (var i = 0; i < retries; i++)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36");
                request.Headers.TryAddWithoutValidation("Referer", origin);
                using var response = Client.Send(request, cts.Token);
                var status = (int)response.StatusCode;
                if (status >= 500)
                {
                    last = new HttpRequestException($"HTTP {status}: {url}");
                    if (i < retries - 1) Thread.Sleep((int)(1500 * (i + 1)));
                    continue;
                }
                if (status >= 400) throw new HttpRequestException($"HTTP {status}: {url}");
                var bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(936,
                    EncoderFallback.ReplacementFallback,
                    new DecoderReplacementFallback("\uFFFD")).GetString(bytes);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or
                                           OperationCanceledException or IOException)
            {
                last = ex;
                if (i < retries - 1) Thread.Sleep((int)(1500 * (i + 1)));
            }
        }
        throw last ?? new HttpRequestException($"请求失败: {url}");
    }

    private static string FindTocUrl(string bookId)
    {
        var html = Fetch($"{MainSite}/book/{bookId}.htm");
        var match = TocLinkRe.Match(html);
        if (match.Success) return MainSite + match.Groups[1].Value;
        return $"{MainSite}/novel/1/{bookId}/index.htm";
    }

    private static string ResolveChapterUrl(string href, string baseUrl)
    {
        var url = href.StartsWith("http", StringComparison.Ordinal) ? href
            : href.StartsWith("/", StringComparison.Ordinal) ? href
            : baseUrl + "/" + href;
        if (!url.StartsWith("http", StringComparison.Ordinal)) url = MainSite + url;
        return url;
    }

    private static List<TocChapter> ParseTocByVolume(string html, string tocUrl)
    {
        var slash = tocUrl.LastIndexOf('/');
        var baseUrl = slash >= 0 ? tocUrl[..slash] : tocUrl;
        var chapters = new List<TocChapter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? volume = null;
        foreach (Match rowMatch in TrRe.Matches(html))
        {
            var row = rowMatch.Groups[1].Value;
            var vcss = VcssRe.Match(row);
            if (vcss.Success)
            {
                volume = vcss.Groups[1].Value.Trim() is { Length: > 0 } name ? name : null;
                continue;
            }
            foreach (Match cellMatch in CcssRe.Matches(row))
            {
                var anchor = AHrefRe.Match(cellMatch.Groups[1].Value);
                if (!anchor.Success) continue;
                var href = anchor.Groups[1].Value;
                var title = anchor.Groups[2].Value.Trim();
                if (title.Length == 0 || title.Contains("推一下") || title.Contains("举报")) continue;
                var url = ResolveChapterUrl(href, baseUrl);
                if (url.Contains("/book/") || !seen.Add(url)) continue;
                chapters.Add(new TocChapter { Title = title, Url = url, Volume = volume });
            }
        }
        return chapters;
    }

    public static List<TocChapter> FetchToc(string bookId)
    {
        var tocUrl = FindTocUrl(bookId);
        var html = Fetch(tocUrl);
        var chapters = ParseTocByVolume(html, tocUrl);
        if (chapters.Count > 0) return chapters;

        var links = ChapterLinkRe.Matches(html)
            .Select(match => (Href: match.Groups[1].Value, Title: match.Groups[2].Value))
            .ToList();
        if (links.Count == 0) throw new Wenku8Exception($"目录页未解析到章节链接: {tocUrl}");
        var slash = tocUrl.LastIndexOf('/');
        var baseUrl = slash >= 0 ? tocUrl[..slash] : tocUrl;
        chapters = new List<TocChapter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (href, rawTitle) in links)
        {
            var title = rawTitle.Trim();
            if (title.Length == 0) continue;
            var url = ResolveChapterUrl(href, baseUrl);
            if (url.Contains("/book/") || title.Contains("推一下") || title.Contains("举报")) continue;
            if (!seen.Add(url)) continue;
            chapters.Add(new TocChapter { Title = title, Url = url });
        }
        return chapters;
    }

    internal static string FetchChapterText(string url, bool allowEmpty = false)
    {
        var texts = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var html = Fetch(url);
            var match = ContentRe.Match(html);
            if (!match.Success)
            {
                if (i < 2)
                {
                    Thread.Sleep((int)(1500 * (i + 1)));
                    continue;
                }
                throw new Wenku8Exception($"正文容器未找到: {url}");
            }
            var body = TagRe.Replace(match.Groups[1].Value, "");
            body = body.Replace("\u3000", " ").Replace("&nbsp;", " ").Replace("&amp;", "&");
            var lines = new List<string>();
            foreach (var rawLine in LineBreakRe.Split(body))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (HeaderNoise.Any(noise => line.Contains(noise))) continue;
                if (FooterNoise.Any(noise => line.Contains(noise)) && line.Length < 60) continue;
                lines.Add(line);
            }
            var text = string.Join("\n", lines).Trim();
            if (text.Length >= 20 || allowEmpty) return text;
            texts.Add(text);
            if (i < 2) Thread.Sleep((int)(1500 * (i + 1)));
        }
        if (texts.Count > 0 && texts.All(item => item == texts[0])) return texts[0];
        throw new Wenku8Exception($"正文过短({(texts.Count > 0 ? texts[0].Length : 0)} 字)且不稳定: {url}");
    }

    private static void CollectImages(string fragment, List<string> images)
    {
        foreach (Match match in ImgSrcRe.Matches(fragment))
        {
            var src = (match.Groups[1].Value.Length > 0 ? match.Groups[1].Value
                : match.Groups[2].Value.Length > 0 ? match.Groups[2].Value
                : match.Groups[3].Value).Trim();
            if (src.Length == 0 || src.StartsWith("data:", StringComparison.Ordinal)) continue;
            if (src.StartsWith("//", StringComparison.Ordinal)) src = "https:" + src;
            if (!ImageExtRe.IsMatch(src)) continue;
            if (!src.StartsWith("http", StringComparison.Ordinal)) continue;
            if (!images.Contains(src)) images.Add(src);
        }
    }

    private static List<string> FetchChapterImages(string url)
    {
        var html = Fetch(url);
        var images = new List<string>();
        foreach (Match block in DivImageRe.Matches(html))
        {
            CollectImages(block.Groups[1].Value, images);
        }
        if (images.Count > 0) return images;

        var content = ContentRe.Match(html);
        if (content.Success) CollectImages(content.Groups[1].Value, images);
        if (images.Count > 0) return images;

        CollectImages(html, images);
        return images;
    }

    private static byte[] DownloadImage(string url, int timeout = 30, int retries = 2)
    {
        Exception? last = null;
        var site = Sites[Volatile.Read(ref _siteIndex)];
        var target = RewriteSite(url, site);
        var referer = site + "/";
        for (var i = 0; i <= retries; i++)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                request.Headers.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36");
                request.Headers.TryAddWithoutValidation("Referer", referer);
                using var response = Client.Send(request, cts.Token);
                var status = (int)response.StatusCode;
                if (status >= 400) throw new HttpRequestException($"HTTP {status}: {url}");
                return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                last = ex;
                if (i < retries) Thread.Sleep((int)(1000 * (1 + i)));
            }
        }
        throw last ?? new HttpRequestException($"图片下载失败: {url}");
    }

    private static byte[]? DownloadImageSafe(string url)
    {
        try
        {
            var data = DownloadImage(url);
            return data.Length > 5000 ? data : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string DownloadLocalEpub(
        string bookId,
        string title,
        string outDir,
        Action<string>? onLog = null,
        Action<int, int, string, bool>? onProgress = null,
        Action? cancelCheck = null,
        double delay = 0.1,
        bool withImages = true,
        int workers = 4,
        int imgWorkers = 4)
    {
        void Log(string message) => onLog?.Invoke(message);
        void CheckCancel() => cancelCheck?.Invoke();

        Log("▶ 本地直抓:解析 wenku8 目录…");
        CheckCancel();
        var chapters = FetchToc(bookId);
        if (chapters.Count == 0) throw new Wenku8Exception($"未能解析到任何章节(书 ID {bookId})");
        var total = chapters.Count;
        workers = Math.Max(1, workers);
        Log($"  共 {total} 章,开始抓取(并发 {workers})…");

        var safeName = ShelfStore.SafeFilename(string.IsNullOrEmpty(title) ? "novel" : title);
        var partialPath = Path.Combine(outDir, safeName + "[wenku8本地].partial.json");
        var collected = new List<JsonObject>();
        if (File.Exists(partialPath))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(partialPath, Encoding.UTF8)) is JsonObject data &&
                    data["chapters"] is JsonArray stored)
                {
                    collected = stored.OfType<JsonObject>().ToList();
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                collected = new List<JsonObject>();
            }
        }

        bool IsUsable(JsonObject chapter)
        {
            int idx;
            try
            {
                idx = chapter["idx"]!.GetValue<int>();
            }
            catch (Exception)
            {
                return false;
            }
            if (idx < 1 || idx > total) return false;
            if (chapters[idx - 1].Title.Contains("插图")) return false;
            if (chapter["images"] is JsonArray images && images.Count > 0) return true;
            return JsonUtil.Str(chapter["text"]).Trim().Length > 0;
        }

        var doneIdx = new HashSet<int>(collected.Where(IsUsable).Select(chapter => JsonUtil.Int(chapter["idx"])));
        if (collected.Count > 0)
        {
            var before = collected.Count;
            collected = collected.Where(IsUsable).ToList();
            var dropped = before - collected.Count;
            if (dropped > 0) Log($"  ⚠️ 清理 {dropped} 个无效/空白章节缓存,将重新抓取");
        }
        if (doneIdx.Count > 0) Log($"  ↻ 断点续传:跳过 {doneIdx.Count} 章正文(插图章将重抓图片)");

        void SavePartial()
        {
            try
            {
                var payload = new JsonObject { ["chapters"] = new JsonArray(collected.Select(c => (JsonNode)c.DeepClone()).ToArray()) };
                File.WriteAllText(partialPath, payload.ToJsonString(new JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }), Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 与 Python 一致：断点文件写失败不影响下载
            }
        }

        var failed = new List<int>();
        var imageStore = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();

        (JsonObject? Entry, int? ImgFail, string? Err) FetchOne(int idx, TocChapter chapter)
        {
            CheckCancel();
            var isIll = withImages && chapter.Title.Contains("插图");
            var text = "";
            try
            {
                text = FetchChapterText(chapter.Url, isIll);
            }
            catch (Wenku8Exception)
            {
                if (!withImages) throw;
                try
                {
                    text = FetchChapterText(chapter.Url, allowEmpty: true);
                }
                catch (Exception ex)
                {
                    return (null, null, ex.GetType().Name);
                }
                isIll = true;
            }
            catch (Exception ex)
            {
                return (null, null, ex.GetType().Name);
            }
            var chapterTitle = chapter.Title;
            if (!ChapterTitleRe.IsMatch(chapterTitle)) chapterTitle = $"第{idx}章 {chapterTitle}";
            var volume = (chapter.Volume ?? "").Trim();
            if (volume.Length > 0) chapterTitle = volume + " " + chapterTitle;
            var entry = new JsonObject { ["idx"] = idx, ["title"] = chapterTitle, ["text"] = text };
            if (!isIll) return (entry, null, null);

            var imgFail = 0;
            List<string> imgUrls;
            try
            {
                imgUrls = FetchChapterImages(chapter.Url);
            }
            catch (Exception)
            {
                return (entry, -1, null);
            }
            if (imgUrls.Count == 0) return (entry, 0, null);

            var datas = new byte[]?[imgUrls.Count];
            if (imgUrls.Count > 1 && imgWorkers > 1)
            {
                Parallel.For(0, imgUrls.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Min(imgWorkers, imgUrls.Count) },
                    j => datas[j] = DownloadImageSafe(imgUrls[j]));
            }
            else
            {
                for (var j = 0; j < imgUrls.Count; j++) datas[j] = DownloadImageSafe(imgUrls[j]);
            }
            var imgs = new JsonArray();
            for (var j = 0; j < datas.Length; j++)
            {
                var data = datas[j];
                if (data is { Length: > 0 })
                {
                    var fname = $"img{idx:0000}_{j + 1:000}.jpg";
                    imageStore[fname] = data;
                    imgs.Add(fname);
                }
                else
                {
                    imgFail += 1;
                }
            }
            if (imgs.Count > 0) entry["images"] = imgs;
            return (entry, imgFail, null);
        }

        var doneCount = doneIdx.Count;
        var queue = new Queue<int>(Enumerable.Range(1, total).Where(idx => !doneIdx.Contains(idx)));
        var window = new Dictionary<int, Task<(JsonObject? Entry, int? ImgFail, string? Err)>>();
        void FillWindow()
        {
            while (window.Count < workers && queue.Count > 0)
            {
                var idx = queue.Dequeue();
                window[idx] = Task.Run(() => FetchOne(idx, chapters[idx - 1]));
            }
        }

        FillWindow();
        try
        {
            while (window.Count > 0)
            {
                CheckCancel();
                var idx = window.Keys.Min();
                var task = window[idx];
                window.Remove(idx);
                var (entry, imgFail, err) = task.GetAwaiter().GetResult();
                var chapter = chapters[idx - 1];
                doneCount += 1;
                if (err is not null)
                {
                    failed.Add(idx);
                    var shortTitle = chapter.Title.Length > 20 ? chapter.Title[..20] : chapter.Title;
                    Log($"  ✗ 第 {idx} 章失败: {shortTitle}({err})");
                    onProgress?.Invoke(doneCount, total, chapter.Title, true);
                }
                else
                {
                    var pos = collected.FindIndex(item => JsonUtil.Int(item["idx"], -1) == idx);
                    if (pos >= 0)
                    {
                        collected[pos] = entry!;
                    }
                    else
                    {
                        var insert = 0;
                        while (insert < collected.Count && JsonUtil.Int(collected[insert]["idx"], 0) < idx) insert++;
                        collected.Insert(insert, entry!);
                    }
                    if (entry!["images"] is JsonArray imgs && imgs.Count > 0)
                    {
                        Log($"  🖼 第 {idx} 章插图 {imgs.Count} 张");
                    }
                    else if (imgFail is > 0)
                    {
                        Log($"  ⚠️ 第 {idx} 章插图 {imgFail} 张抓取失败");
                    }
                    var logTitle = chapter.Title.Length > 24 ? chapter.Title[..24] : chapter.Title;
                    Log($"  ✓ {idx}/{total} {logTitle}");
                    onProgress?.Invoke(doneCount, total, chapter.Title, false);
                }
                if (collected.Count % 10 == 0) SavePartial();
                FillWindow();
                if (delay > 0) Thread.Sleep((int)(delay * 1000));
            }
            SavePartial();
        }
        catch (Exception)
        {
            SavePartial();
            throw;
        }

        if (collected.Count == 0) throw new Wenku8Exception("全部章节抓取失败,无法生成 EPUB");

        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, safeName + "[wenku8本地].epub");
        EpubWriter.Write(string.IsNullOrEmpty(title) ? "小说" : title, "wenku8本地直抓", collected, outPath,
            images: imageStore.Count > 0 ? new Dictionary<string, byte[]>(imageStore) : null);
        var tail = failed.Count == 0
            ? ""
            : $"(失败 {failed.Count} 章: [{string.Join(", ", failed.Take(10))}]{(failed.Count > 10 ? "..." : "")})";
        Log($"✓ 本地直抓完成: {collected.Count}/{total} 章"
            + (imageStore.Count > 0 ? $", 插图 {imageStore.Count} 张" : "")
            + $" → {Path.GetFileName(outPath)}"
            + tail);
        if (failed.Count == 0)
        {
            try
            {
                File.Delete(partialPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 与 Python 一致：删除失败忽略
            }
        }
        return outPath;
    }
}