using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NovelCrawler.Backend.Search;

namespace NovelCrawler.Backend.Download;

/// <summary>
/// 章节抓取与 TXT/EPUB 写出，逐条对齐 novel/downloader.py。
/// </summary>
public sealed class Downloader
{
    private const string NextPagePattern = @"/book/\d+/ls\d+\.html";
    private static readonly string[] NextPageText = { "下一页", "下页", ">", "»" };
    private static readonly Regex Illegal = new(@"[\\/:*?""<>|\r\n\t]+", RegexOptions.Compiled);
    private static readonly Regex BookId = new(@"/book/(\d+)/", RegexOptions.Compiled);
    private static readonly Regex ChapterId = new(@"/chapter/(\d+)/", RegexOptions.Compiled);
    private static readonly Regex NextPage = new(NextPagePattern, RegexOptions.Compiled);
    private static readonly Regex FirstChapter = new(@"^第\s*(?:0*1|一)\s*章", RegexOptions.Compiled);
    private static readonly Regex ChapterPrefix = new(@"^第\s*(\d+|[一二三四五六七八九十百千零两]+)\s*章", RegexOptions.Compiled);
    private static readonly Regex LastDigits = new(@"(\d+)(?!.*\d)", RegexOptions.Compiled);

    private readonly ConfigStore _config;
    private readonly BookFiles _files;
    private readonly CoverStore _covers;
    private readonly HttpFetcher _fetcher;

    public Downloader(ConfigStore config, BookFiles files, CoverStore covers, HttpFetcher fetcher)
    {
        _config = config;
        _files = files;
        _covers = covers;
        _fetcher = fetcher;
    }

    public static string SafeFileName(string name)
    {
        var cleaned = Illegal.Replace(name, "_").Trim(' ', '.');
        return cleaned.Length > 0 ? cleaned : "novel";
    }

    public JsonObject? FindSource(DownloadBook book)
    {
        var sources = _config.EnabledSources();
        foreach (var source in sources)
        {
            if (JsonUtil.Str(source["name"]) == book.Source) return (JsonObject)source.DeepClone();
        }
        foreach (var source in sources)
        {
            var host = BookDetailService.NetLoc(book.Url);
            var baseHost = BookDetailService.NetLoc(JsonUtil.Str(source["base"]));
            if (host == baseHost || host.EndsWith("." + baseHost, StringComparison.Ordinal))
            {
                return (JsonObject)source.DeepClone();
            }
        }
        if (BookId.IsMatch(book.Url))
        {
            var uri = new Uri(book.Url);
            var host = BookDetailService.NetLoc(book.Url);
            return new JsonObject
            {
                ["name"] = book.Source.Length > 0 ? book.Source : "通用源",
                ["base"] = $"{uri.Scheme}://{host}",
                ["charset"] = "",
                ["chapter_href_pattern"] = @"/book/\d+/\d+\.html",
                ["verify_ssl"] = false,
                ["toc_reverse"] = false,
            };
        }
        return null;
    }

    public List<Chapter> FetchToc(DownloadBook book)
    {
        var source = FindSource(book) ?? throw new DownloadFailureException(
            $"找不到书源: {(book.Source.Length > 0 ? book.Source : book.Url)}");

        var api = source["api_rules"] as JsonObject;
        if (api is not null && JsonUtil.Truthy(api["toc"]) && api["toc"] is JsonObject)
        {
            return FetchTocApi(book, source, (JsonObject)api["toc"]!);
        }

        var charset = source.ContainsKey("charset") ? JsonUtil.Str(source["charset"]) : "utf-8";
        var candidates = new List<string> { book.Url };
        var tocUrl = ResolveTocUrl(book, source);
        if (!candidates.Contains(tocUrl)) candidates.Add(tocUrl);

        var best = new List<Chapter>();
        foreach (var url in candidates)
        {
            try
            {
                var chapters = FetchTocPageChain(url, source, charset);
                if (chapters.Count > best.Count) best = chapters;
            }
            catch (Exception)
            {
                // 单个候选目录失败不影响其他候选
            }
        }

        if (best.Count == 0)
        {
            throw new DownloadFailureException("未能解析到任何章节,请检查 URL 是否为小说详情页/目录页");
        }

        var first = HtmlBookParser.StripQuotes(best[0].Title);
        var last = HtmlBookParser.StripQuotes(best[^1].Title);
        var startsAt1 = FirstChapter.IsMatch(first) || first.Contains("序章", StringComparison.Ordinal);
        var endsAt1 = FirstChapter.IsMatch(last) || last.Contains("序章", StringComparison.Ordinal);
        if (endsAt1 && !startsAt1) best.Reverse();
        else if (!startsAt1 && !endsAt1 && JsonUtil.Truthy(source["toc_reverse"])) best.Reverse();
        return best;
    }

    public DownloadOutcome DownloadBook(
        DownloadBook book,
        DownloadOptions options,
        Action<string> log,
        Action<int, int, string, bool> progress,
        Action cancelCheck)
    {
        var source = FindSource(book) ?? throw new DownloadFailureException(
            $"找不到书源: {(book.Source.Length > 0 ? book.Source : book.Url)}");

        var outDir = options.OutDir;
        if (string.IsNullOrEmpty(outDir) || outDir == "downloads") outDir = _files.GetOutDir();

        var charset = source.ContainsKey("charset") ? JsonUtil.Str(source["charset"]) : "utf-8";
        Directory.CreateDirectory(outDir);

        log($"▶ 拉取《{(book.Title.Length > 0 ? book.Title : book.Url)}》目录 ...");
        cancelCheck();
        var chapters = FetchToc(book);
        if (chapters.Count == 0)
        {
            throw new DownloadFailureException("未能解析到任何章节,请检查 URL 是否为小说详情页/目录页");
        }

        var total = chapters.Count;
        var end = Math.Min(options.End ?? total, total);
        var start = Math.Max(1, options.Start);
        if (start > end) throw new DownloadFailureException($"下载范围无效：目录共 {total} 章，请检查起止章节");
        cancelCheck();
        var workers = Math.Max(1, options.Workers);
        log($"  共 {total} 章,本次下载 {start}~{end} 章" + (workers > 1 ? $"(并发 {workers})" : ""));

        var epub = string.Equals(options.Format, "epub", StringComparison.OrdinalIgnoreCase);
        using var target = new DownloadTarget(outDir, book.Title, JsonUtil.Str(source["name"]), book.Url, epub);
        return epub
            ? DownloadEpub(book, source, chapters, start, end, charset, options, target, log, progress, cancelCheck)
            : DownloadTxt(book, source, chapters, start, end, charset, options, target.FilePath, log, progress, cancelCheck);
    }

    private DownloadOutcome DownloadTxt(
        DownloadBook book,
        JsonObject source,
        List<Chapter> chapters,
        int start,
        int end,
        string charset,
        DownloadOptions options,
        string outPath,
        Action<string> log,
        Action<int, int, string, bool> progress,
        Action cancelCheck)
    {
        var header = $"《{book.Title}》\r\n来源: {JsonUtil.Str(source["name"])} | {book.Url}\r\n\r\n";
        TxtChapterStore store;
        try
        {
            store = new TxtChapterStore(outPath, header);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DownloadFailureException($"下载目录权限错误: {ex.Message}");
        }
        var doneIdx = store.DoneSet();
        if (doneIdx.Count > 0) log($"  断点续传:已下载 {doneIdx.Count} 章,按序号补齐缺失章节");

        var failed = new List<(int Idx, string Title)>();
        try
        {
            try
            {
                // 尾章（序号大于现有最大章）顺序追加，保持可断点续传；
                // 补洞的旧缺失章先暂存，结束时整文件按序号重排，避免章节顺序错乱。
                foreach (var (idx, text) in IterChapters(chapters, start, end, doneIdx, source, charset, options,
                             log, progress, cancelCheck, (idx, title) => failed.Add((idx, title))))
                {
                    if (text is null) continue;
                    var chapter = chapters[idx - 1];
                    var titleLine = TitleLine(chapter, idx);
                    if (store.IsTail(idx)) store.AppendTail(idx, titleLine, text);
                    else store.StageHole(idx, titleLine, text);
                }
            }
            finally
            {
                // 暂停/取消/异常也把已补到的洞章按序号重排落盘，不丢已抓内容
                store.FlushMerge();
            }
        }
        catch (DownloadCancelledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DownloadFailureException($"文件写入失败({outPath}): {ex.Message}");
        }

        var written = store.DoneSet().Count(i => i <= chapters.Count);
        if (written == 0 && failed.Count > 0)
        {
            throw new DownloadFailureException($"全部 {failed.Count} 章下载失败,请检查书源或网络后重试");
        }
        if (failed.Count == 0 && written >= chapters.Count) store.ClearSidecar();
        try
        {
            _covers.EnsureCover(outPath, book.Cover);
        }
        catch (Exception)
        {
            // 与 Python 一致：封面失败不影响下载结果
        }
        if (failed.Count > 0)
        {
            log($"⚠ 完成 {written}/{chapters.Count} 章,失败/缺失 {Math.Max(failed.Count, chapters.Count - written)} 章,可在书架「继续下载」补齐");
        }
        else
        {
            log($"完成!已保存 {written} 章 → {Path.GetFullPath(outPath)}");
        }
        return new DownloadOutcome
        {
            OutPath = outPath,
            Total = chapters.Count,
            Written = written,
            Start = start,
            End = end,
            Failed = failed.Select(item => item.Idx).ToList(),
            FailedTitles = failed.Select(item => item.Title).ToList(),
        };
    }

    private DownloadOutcome DownloadEpub(
        DownloadBook book,
        JsonObject source,
        List<Chapter> chapters,
        int start,
        int end,
        string charset,
        DownloadOptions options,
        DownloadTarget target,
        Action<string> log,
        Action<int, int, string, bool> progress,
        Action cancelCheck)
    {
        var stem = SafeFileName(book.Title.Length > 0 ? book.Title : "novel");
        var sourceName = JsonUtil.Str(source["name"]);
        var outPath = target.FilePath;
        var partialPath = outPath + ".partial.json";
        var legacyPath = Path.Combine(Path.GetDirectoryName(outPath)!, stem + ".partial.json");
        var collected = new List<JsonObject>();
        if (File.Exists(partialPath) || File.Exists(legacyPath))
        {
            var legacy = !File.Exists(partialPath);
            try
            {
                if (JsonNode.Parse(File.ReadAllText(legacy ? legacyPath : partialPath)) is JsonArray saved)
                {
                    collected.AddRange(saved.OfType<JsonObject>());
                    if (collected.FirstOrDefault()?["bookKey"] is { } owner && JsonUtil.Str(owner) != target.Key)
                    {
                        if (!legacy) throw new DownloadFailureException("EPUB 断点与当前书籍不符，已保留原件");
                        collected.Clear();
                    }
                    foreach (var chapter in collected) chapter.Remove("bookKey");
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                if (!legacy) throw new DownloadFailureException($"读取 EPUB 断点失败：{ex.Message}");
            }
            for (var i = 0; i < collected.Count; i++)
            {
                if (!collected[i].ContainsKey("idx")) collected[i]["idx"] = i + 1;
            }
            collected = OrderedChapters(collected);
            // 老版本只按书名保存，只有同来源已导出文件能证明断点归属。
            if (legacy && !MatchesLegacyExport(outPath, sourceName, collected))
            {
                collected.Clear();
                log("  旧版 EPUB 断点无法确认来源，已保留原件，本次重新下载");
            }
            collected.RemoveAll(item =>
            {
                var idx = JsonUtil.Int(item["idx"]);
                return idx > chapters.Count || string.IsNullOrWhiteSpace(JsonUtil.Str(item["text"])) ||
                       JsonUtil.Str(item["title"]) != TitleLine(chapters[idx - 1], idx);
            });
            if (collected.Count > 0) log($"  断点续传:恢复 {collected.Count} 章已下载进度");
        }
        var doneIdx = new HashSet<int>(collected.Select(item => JsonUtil.Int(item["idx"], 0)));

        void SavePartial()
        {
            var tmp = partialPath + ".tmp";
            try
            {
                // 断点会反复重写，直接流式输出，避免每次复制整本书及转义所有中文。
                if (!collected[0].ContainsKey("bookKey")) collected[0].Insert(0, "bookKey", target.Key);
                using (var stream = File.Create(tmp))
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                {
                    writer.WriteStartArray();
                    foreach (var item in collected) item.WriteTo(writer);
                    writer.WriteEndArray();
                }
                File.Move(tmp, partialPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new DownloadFailureException($"保存 EPUB 断点失败：{ex.Message}");
            }
        }

        var failed = new List<(int Idx, string Title)>();
        var lastSaved = collected.Count;
        if (lastSaved > 0 && !File.Exists(partialPath)) SavePartial();
        try
        {
            foreach (var (idx, text) in IterChapters(chapters, start, end, doneIdx, source, charset, options,
                         log, progress, cancelCheck, (idx, title) => failed.Add((idx, title))))
            {
                if (text is null) continue;
                var chapter = chapters[idx - 1];
                collected.Add(new JsonObject
                {
                    ["idx"] = idx,
                    ["title"] = TitleLine(chapter, idx),
                    ["text"] = text,
                });
                if (collected.Count - lastSaved >= 5)
                {
                    lastSaved = collected.Count;
                    SavePartial();
                }
            }
        }
        finally
        {
            // 取消/异常也保住已抓到的章节，下次「继续下载」按 idx 只补缺章
            if (collected.Count > lastSaved) SavePartial();
        }

        // 补齐的缺失章是后抓到的：写出前必须按章节序号重排，否则补章会跑到全书末尾
        collected = OrderedChapters(collected);
        if (collected.Count == 0) throw new DownloadFailureException("全部章节下载失败，未写入 EPUB，请检查书源或网络");
        cancelCheck();
        var cover = Array.Empty<byte>();
        try
        {
            cover = _covers.CoverBytesFor(Path.GetFileName(outPath), book.Cover);
        }
        catch (Exception)
        {
            // 与 Python 一致：封面失败不影响导出
        }
        var complete = collected.Count == chapters.Count;
        cancelCheck();
        if (complete || !File.Exists(outPath))
        {
            try
            {
                EpubWriter.Write(book.Title.Length > 0 ? book.Title : "小说", sourceName,
                    collected, outPath, cover.Length > 0 ? cover : null, bookKey: target.Key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new DownloadFailureException($"EPUB 写入失败，断点已保留，请检查文件占用和目录权限后继续下载：{ex.Message}");
            }
        }
        else
        {
            log("  仍有缺章，已保存断点，补齐前保留原 EPUB");
        }
        if (complete)
        {
            try
            {
                File.Delete(partialPath);
            }
            catch (IOException)
            {
                // 清理失败忽略
            }
            catch (UnauthorizedAccessException)
            {
                // 清理失败忽略
            }
        }
        if (failed.Count > 0 || !complete)
        {
            log($"⚠ 完成 {collected.Count}/{chapters.Count} 章,缺失 {Math.Max(0, chapters.Count - collected.Count)} 章,可在书架「继续下载」补齐");
        }
        else
        {
            log($"完成!已导出 {collected.Count} 章 → {Path.GetFullPath(outPath)}");
        }
        return new DownloadOutcome
        {
            OutPath = outPath,
            Total = chapters.Count,
            Written = collected.Count,
            Start = start,
            End = end,
            Failed = failed.Select(item => item.Idx).ToList(),
            FailedTitles = failed.Select(item => item.Title).ToList(),
        };
    }

    private static bool MatchesLegacyExport(string path, string source, List<JsonObject> chapters)
    {
        if (chapters.Count == 0 || !File.Exists(path)) return false;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            XDocument? Read(string name)
            {
                using var stream = zip.GetEntry("OEBPS/" + name)?.Open();
                return stream is null ? null : XDocument.Load(stream);
            }
            var opf = Read("content.opf");
            if (opf?.Descendants().FirstOrDefault(e => e.Name.LocalName == "source")?.Value != source ||
                opf.Descendants().Count(e => e.Name.LocalName == "itemref") != chapters.Count) return false;
            for (var i = 0; i < chapters.Count; i++)
            {
                var doc = Read($"chap{i + 1}.xhtml");
                if (doc is null || doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "h2")?.Value !=
                    JsonUtil.Str(chapters[i]["title"])) return false;
                var text = JsonUtil.Str(chapters[i]["text"]).ReplaceLineEndings("\n");
                if (!doc.Descendants().Where(e => e.Name.LocalName == "p").Select(e => e.Value)
                        .SequenceEqual(text.Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)))) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return false;
        }
    }

    /// <summary>按章节序号去重并升序排列（补章/续传后保证目录与正文顺序一致）。</summary>
    private static List<JsonObject> OrderedChapters(List<JsonObject> items)
    {
        var ordered = new SortedDictionary<int, JsonObject>();
        foreach (var item in items)
        {
            var idx = JsonUtil.Int(item["idx"], 0);
            if (idx > 0) ordered[idx] = item;
        }
        return ordered.Values.ToList();
    }

    private IEnumerable<(int Idx, string? Text)> IterChapters(
        List<Chapter> chapters,
        int start,
        int end,
        HashSet<int> doneIdx,
        JsonObject source,
        string charset,
        DownloadOptions options,
        Action<string> log,
        Action<int, int, string, bool> progress,
        Action cancelCheck,
        Action<int, string> onFail)
    {
        var total = chapters.Count;
        var written = doneIdx.Count(idx => idx <= total);
        var remaining = new List<int>();
        for (var idx = start; idx <= end; idx++)
        {
            if (!doneIdx.Contains(idx)) remaining.Add(idx);
        }
        if (remaining.Count == 0) yield break;

        var rate = new AdaptiveRate(options.Delay, options.Workers, options.Adaptive);
        if (options.Adaptive)
        {
            log($"  自适应抓取已开启：初始并发 {rate.Workers}，间隔 {rate.Delay:0.##}s" +
                "（连续成功自动提速，限流/失败自动降速）");
        }

        static double Ticks() => Environment.TickCount64 / 1000.0;
        var inFlight = new SortedDictionary<int, Task<ChapterFetchResult>>();
        var pointer = 0;
        var nextLaunch = 0.0;

        while (pointer < remaining.Count || inFlight.Count > 0)
        {
            cancelCheck();
            // 按当前自适应并发/间隔补充在途请求
            while (pointer < remaining.Count && inFlight.Count < rate.Workers)
            {
                var wait = nextLaunch - Ticks();
                if (wait > 0)
                {
                    SleepCancellable(wait, cancelCheck);
                    cancelCheck();
                }
                var idx = remaining[pointer++];
                inFlight[idx] = Task.Run(() => FetchOne(idx));
                nextLaunch = Ticks() + rate.Delay;
            }
            if (inFlight.Count == 0) continue;

            cancelCheck();
            var currentIdx = inFlight.Keys.First();
            var task = inFlight[currentIdx];
            inFlight.Remove(currentIdx);
            // 等待期间保持暂停/停止响应
            while (!task.IsCompleted)
            {
                cancelCheck();
                Thread.Sleep(40);
            }
            cancelCheck();
            var outcome = task.Result;
            var chapter = chapters[currentIdx - 1];
            if (outcome.Text is null)
            {
                log($"  ✗ 第 {currentIdx} 章下载失败: {chapter.Title}" +
                    (outcome.Reason.Length > 0 ? $"（{outcome.Reason}）" : ""));
                var notice = outcome.Throttled
                    ? rate.OnThrottle(outcome.Reason.Length > 0 ? outcome.Reason : "限流")
                    : rate.OnError(outcome.Reason.Length > 0 ? outcome.Reason : "失败");
                if (notice is not null) log("  " + notice);
                progress(written, total, chapter.Title, true);
                onFail(currentIdx, chapter.Title);
                continue;
            }
            log($"  ✓ {currentIdx}/{total} {chapter.Title}");
            var speedNotice = outcome.Throttled
                ? rate.OnThrottle(outcome.Reason.Length > 0 ? outcome.Reason : "限流")
                : rate.OnSuccess();
            if (speedNotice is not null) log("  " + speedNotice);
            yield return (currentIdx, outcome.Text);
            progress(++written, total, chapter.Title, false);
        }

        ChapterFetchResult FetchOne(int idx)
        {
            var chapter = chapters[idx - 1];
            try
            {
                var result = FetchChapterEx(chapter, source, charset);
                return result.Text is not null && string.IsNullOrWhiteSpace(result.Text)
                    ? new ChapterFetchResult(null, result.Throttled, "正文为空") : result;
            }
            catch (Exception ex)
            {
                log($"  ✗ 第 {idx} 章抓取异常: {ex.Message}");
                return new ChapterFetchResult(null, IsThrottleException(ex), ClassifyReason(ex));
            }
        }
    }

    private static void SleepCancellable(double seconds, Action cancelCheck)
    {
        var until = Environment.TickCount64 + (long)Math.Max(0, seconds * 1000);
        while (Environment.TickCount64 < until)
        {
            cancelCheck();
            var left = until - Environment.TickCount64;
            Thread.Sleep((int)Math.Clamp(left, 10, 80));
        }
        cancelCheck();
    }

    /// <summary>兼容接口：只取正文（在线预览/旧调用方使用，不做自适应调度）。</summary>
    public string? FetchChapter(Chapter chapter, JsonObject source, string charset) =>
        FetchChapterEx(chapter, source, charset).Text;

    private readonly record struct ChapterFetchResult(string? Text, bool Throttled, string Reason);

    private ChapterFetchResult FetchChapterEx(Chapter chapter, JsonObject source, string charset)
    {
        var throttled = false;
        var limitedReason = "";
        void OnRateLimited(string why)
        {
            throttled = true;
            limitedReason = why;
        }

        var apiRules = source["api_rules"] as JsonObject;
        var api = apiRules?["content"] as JsonObject;
        if (api is not null && JsonUtil.Truthy(api))
        {
            try
            {
                var html = _fetcher.Fetch(chapter.Url,
                    source: JsonUtil.Str(source["name"]),
                    encoding: charset,
                    verify: VerifyOf(source),
                    headers: HeaderOf(source),
                    pace: false,
                    onRateLimited: OnRateLimited);
                var data = JsonNode.Parse(html);
                var text = JsonPathLite.Extract(data, JsonUtil.Str(api["rule"]) is { Length: > 0 } rule ? rule : "$");
                if (text is JsonArray list)
                {
                    text = list.Count > 0 ? list[0] : null;
                }
                if (text is null)
                {
                    return new ChapterFetchResult(null, throttled, throttled ? limitedReason : "接口正文为空");
                }
                var cleaned = JsonPathLite.PyStr(text).Trim();
                var content = HtmlBookParser.CleanText(cleaned, _config.LoadSettings()["clean_rules"] as JsonArray);
                return throttled
                    ? new ChapterFetchResult(content, true, limitedReason.Length > 0 ? limitedReason : "限流")
                    : new ChapterFetchResult(content, false, "");
            }
            catch (Exception ex)
            {
                return new ChapterFetchResult(null, throttled || IsThrottleException(ex),
                    throttled && limitedReason.Length > 0 ? limitedReason : ClassifyReason(ex));
            }
        }

        var selector = JsonUtil.Str(source["content_selector"]);
        var shortTexts = new List<string>();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var html = _fetcher.Fetch(chapter.Url,
                    source: JsonUtil.Str(source["name"]),
                    encoding: charset,
                    verify: VerifyOf(source),
                    pace: false,
                    onRateLimited: OnRateLimited);
                var text = HtmlBookParser.ParseContent(html, selector.Length > 0 ? selector : null);
                if (text.Length >= 20)
                {
                    var cleaned = HtmlBookParser.CleanText(text, _config.LoadSettings()["clean_rules"] as JsonArray);
                    return throttled
                        ? new ChapterFetchResult(cleaned, true, limitedReason.Length > 0 ? limitedReason : "限流")
                        : new ChapterFetchResult(cleaned, false, "");
                }
                shortTexts.Add(text);
                if (!throttled && limitedReason.Length == 0) limitedReason = "正文过短/疑似被拦截";
                Thread.Sleep(TimeSpan.FromSeconds(1.5 * attempt));
            }
            catch (Exception ex)
            {
                if (IsThrottleException(ex) && limitedReason.Length == 0) limitedReason = ClassifyReason(ex);
                Thread.Sleep(TimeSpan.FromSeconds(2 * attempt));
            }
        }
        if (shortTexts.Count > 0 && shortTexts.All(item => item == shortTexts[0]))
        {
            return new ChapterFetchResult(
                HtmlBookParser.CleanText(shortTexts[0], _config.LoadSettings()["clean_rules"] as JsonArray),
                throttled, throttled ? limitedReason : "");
        }
        return new ChapterFetchResult(null, throttled,
            throttled && limitedReason.Length > 0 ? limitedReason
                : (limitedReason.Length > 0 ? limitedReason : "正文解析失败"));
    }

    private static bool IsThrottleException(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException
                {
                    StatusCode: System.Net.HttpStatusCode.TooManyRequests
                        or System.Net.HttpStatusCode.ServiceUnavailable
                        or System.Net.HttpStatusCode.Forbidden
                })
            {
                return true;
            }
            if (cur is TaskCanceledException or TimeoutException) return true;
        }
        return false;
    }

    private static string ClassifyReason(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException { StatusCode: { } code }) return $"HTTP {(int)code}";
            if (cur is TaskCanceledException or TimeoutException) return "请求超时";
        }
        return "请求失败";
    }

    private List<Chapter> FetchTocApi(DownloadBook book, JsonObject source, JsonObject toc)
    {
        var charset = source.ContainsKey("charset") ? JsonUtil.Str(source["charset"]) : "utf-8";
        var headers = HeaderOf(source);
        var baseUrl = JsonUtil.Str(source["base"]).TrimEnd('/');
        var bid = ApiIdFromUrl(book.Url, JsonUtil.Str(toc["id_from_url"]));
        var url = JsonPathLite.RenderTemplate(JsonUtil.Str(toc["url"]),
            new Dictionary<string, JsonNode?> { ["id"] = bid });
        var html = _fetcher.Fetch(url,
            source: JsonUtil.Str(source["name"]),
            encoding: charset,
            verify: VerifyOf(source),
            headers: headers);
        var data = JsonNode.Parse(html);
        var itemsNode = JsonPathLite.Extract(data, JsonUtil.Str(toc["list"]) is { Length: > 0 } listPath ? listPath : "$");
        var items = new List<JsonNode?>();
        if (itemsNode is JsonArray array) items.AddRange(array.Select(item => item));
        else if (itemsNode is not null) items.Add(itemsNode);

        var contentCfg = (source["api_rules"] as JsonObject)?["content"] as JsonObject ?? new JsonObject();
        var chapters = new List<Chapter>();
        foreach (var item in items)
        {
            var namePath = JsonUtil.Str(toc["name"]);
            var name = (namePath.Length > 0
                    ? JsonPathLite.PyStr(JsonPathLite.Extract(item, namePath))
                    : JsonPathLite.PyStr(item))
                .Trim();
            var idPath = JsonUtil.Str(toc["id"]);
            var cid = idPath.Length > 0 ? JsonPathLite.Extract(item, idPath) : null;
            var context = new Dictionary<string, JsonNode?>
            {
                ["node"] = item,
                ["id"] = bid,
                ["cid"] = cid,
            };
            var chapterUrl = JsonPathLite.RenderTemplate(JsonUtil.Str(toc["chapter_url"]), context);
            if (chapterUrl.Length == 0 && JsonUtil.Str(contentCfg["url"]).Length > 0)
            {
                chapterUrl = JsonPathLite.RenderTemplate(JsonUtil.Str(contentCfg["url"]), context);
            }
            if (chapterUrl.Length > 0 && !chapterUrl.StartsWith("http", StringComparison.Ordinal))
            {
                chapterUrl = baseUrl + chapterUrl;
            }
            chapters.Add(new Chapter
            {
                Title = name.Length > 0 ? name : $"第{chapters.Count + 1}章",
                Url = chapterUrl,
            });
        }
        return chapters;
    }

    private string ResolveTocUrl(DownloadBook book, JsonObject source)
    {
        var url = book.Url;
        var baseUrl = JsonUtil.Str(source["base"]).TrimEnd('/');
        var pattern = JsonUtil.Str(source["chapter_href_pattern"]);

        var template = JsonUtil.Str(source["toc_url_template"]);
        if (template.Length > 0)
        {
            string? bid = null;
            var match = BookId.Match(url);
            if (match.Success) bid = match.Groups[1].Value;
            match = ChapterId.Match(url);
            if (match.Success) bid = match.Groups[1].Value;
            if (bid is not null)
            {
                return template.StartsWith("http", StringComparison.Ordinal)
                    ? template.Replace("{bid}", bid)
                    : baseUrl + template.Replace("{bid}", bid);
            }
        }

        var chapterMatch = ChapterId.Match(url);
        if (chapterMatch.Success) return $"{baseUrl}/book/{chapterMatch.Groups[1].Value}/";

        var bookMatch = BookId.Match(url);
        if (bookMatch.Success)
        {
            var bid = bookMatch.Groups[1].Value;
            if (pattern.Contains("/chapter/", StringComparison.Ordinal)) return $"{baseUrl}/newbook/{bid}/";
            return $"{baseUrl}/book/{bid}/";
        }
        return url;
    }

    private List<Chapter> FetchTocPageChain(string startUrl, JsonObject source, string charset)
    {
        var baseUrl = JsonUtil.Str(source["base"]).TrimEnd('/');
        var pattern = JsonUtil.Str(source["chapter_href_pattern"]);
        var containerWords = JsonUtil.Str(source["toc_container"]);
        var collected = new List<Chapter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = startUrl;
        var guard = 0;

        while (current.Length > 0 && guard < 60)
        {
            guard++;
            string html;
            if (JsonUtil.Truthy(source["render"]))
            {
                // 渲染（Playwright）链路未移植：退回静态抓取，动态站点可能解析不到目录
                html = _fetcher.Fetch(current, source: JsonUtil.Str(source["name"]), encoding: charset,
                    verify: VerifyOf(source));
            }
            else
            {
                html = _fetcher.Fetch(current, source: JsonUtil.Str(source["name"]), encoding: charset,
                    verify: VerifyOf(source));
            }

            var chapters = HtmlBookParser.ParseToc(html, baseUrl,
                pattern.Length > 0 ? pattern : null,
                containerWords.Length > 0 ? containerWords : null);
            var added = 0;
            foreach (var chapter in chapters)
            {
                if (!seen.Add(chapter.Url)) continue;
                collected.Add(chapter);
                added++;
            }
            if (added == 0 && guard > 1) break;

            var nextUrl = FindNextPage(html, baseUrl);
            if (nextUrl is null || nextUrl == current) break;
            current = nextUrl;
        }
        return collected;
    }

    private static string? FindNextPage(string html, string baseUrl)
    {
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var text = HtmlBookParser.LinkText(anchor);
            var href = (anchor.GetAttribute("href") ?? "").Trim();
            if (!NextPageText.Any(word => text.Contains(word, StringComparison.Ordinal))) continue;
            if (!NextPage.IsMatch(href)) continue;
            return href.StartsWith("http", StringComparison.Ordinal) ? href : baseUrl + href;
        }
        return null;
    }

    private static string ApiIdFromUrl(string url, string pattern)
    {
        if (pattern.Length > 0)
        {
            var match = Regex.Match(url, pattern);
            if (match.Success) return match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;
        }
        var head = url.Split('?')[0];
        var last = LastDigits.Match(head);
        return last.Success ? last.Groups[1].Value : "";
    }

    /// <summary>
    /// TXT 章节文件读写：按 `【章节】第N章` 分块；尾部追加保证断点续传，补缺失的旧章先暂存，
    /// 结束时整文件按序号重排；旁路 .chapters.json 记录已落盘字节数，崩溃留下的半截章节会被截掉。
    /// </summary>
    private sealed class TxtChapterStore
    {
        private const string SidecarSuffix = ".chapters.json";
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private readonly string _path;
        private readonly string _sidecarPath;
        private readonly SortedDictionary<int, string> _blocks = new();
        private string _prefix = "";
        private int _maxKey;
        private bool _pendingMerge;
        private bool _hasCheckpoint;

        public TxtChapterStore(string outPath, string initialHeader)
        {
            _path = outPath;
            _sidecarPath = outPath + SidecarSuffix;
            byte[] raw = Array.Empty<byte>();
            if (File.Exists(_path)) raw = File.ReadAllBytes(_path);
            if (raw.Length == 0)
            {
                _prefix = initialHeader;
                var bytes = Utf8.GetBytes(_prefix);
                using (var fs = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                WriteSidecar(bytes.LongLength);
                return;
            }
            // 截断失败时中止，绝不能把半截章节当作已完成。
            if (TryReadSidecar(out var validLen) && validLen > 0 && validLen < raw.Length)
            {
                using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.Read);
                fs.SetLength(validLen);
                fs.Flush(flushToDisk: true);
                Array.Resize(ref raw, (int)validLen);
            }
            _hasCheckpoint = validLen == raw.Length;
            Parse(raw);
        }

        public HashSet<int> DoneSet() => new(_blocks.Keys);

        public bool IsTail(int idx) => _blocks.Count == 0 || idx > _maxKey;

        /// <summary>尾部按序追加（带 fsync + 更新旁路长度）。</summary>
        public void AppendTail(int idx, string titleLine, string text)
        {
            if (!IsTail(idx))
            {
                StageHole(idx, titleLine, text);
                return;
            }
            var block = ComposeBlock(idx, titleLine, text);
            var bytes = Utf8.GetBytes(block);
            if (!_hasCheckpoint) WriteSidecar(new FileInfo(_path).Length);
            long length;
            using (var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
                length = fs.Length;
            }
            _blocks[idx] = block;
            _maxKey = Math.Max(_maxKey, idx);
            WriteSidecar(length);
        }

        /// <summary>缺失的旧章先入内存，待整文件重排。</summary>
        public void StageHole(int idx, string titleLine, string text)
        {
            _blocks[idx] = ComposeBlock(idx, titleLine, text);
            _pendingMerge = true;
        }

        /// <summary>补洞时只用完整、有序的临时文件替换；失败保留原书，等待重试。</summary>
        public void FlushMerge()
        {
            if (!_pendingMerge) return;
            var tmp = _path + ".tmp";
            try
            {
                long length;
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    using var writer = new StreamWriter(fs, Utf8, leaveOpen: true);
                    writer.Write(_prefix);
                    foreach (var block in _blocks.Values) writer.Write(block);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                    length = fs.Length;
                }
                // 此时旧书和新书都是完整的。先移除旧长度，避免替换后崩溃导致下次按旧长度截断新书。
                File.Delete(_sidecarPath);
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(tmp, _path, overwrite: true);
                        break;
                    }
                    catch (Exception ex) when (attempt < 11 && ex is IOException or UnauthorizedAccessException)
                    {
                        Thread.Sleep(150);
                    }
                }
                WriteSidecar(length);
            }
            finally
            {
                TryDelete(tmp);
            }
        }

        /// <summary>整本完成时清掉旁路文件；下次仍需下载（更新补章）会自动重建。</summary>
        public void ClearSidecar() => TryDelete(_sidecarPath);

        private void Parse(byte[] raw)
        {
            var text = Utf8.GetString(raw);
            var lineStart = 0;
            var currentKey = -1;
            var currentStart = -1;
            while (lineStart < text.Length)
            {
                var nl = text.IndexOf('\n', lineStart);
                var lineEnd = nl >= 0 ? nl + 1 : text.Length;
                var line = text[lineStart..lineEnd].Trim();
                if (TryMarker(line, out var key))
                {
                    if (key <= currentKey) _pendingMerge = true;
                    if (currentKey >= 0) _blocks[currentKey] = text[currentStart..lineStart];
                    else _prefix = text[..lineStart];
                    currentKey = key;
                    currentStart = lineStart;
                }
                if (nl < 0) break;
                lineStart = lineEnd;
            }
            if (currentKey >= 0) _blocks[currentKey] = text[currentStart..];
            else _prefix = text;
            if (_blocks.Count > 0) _maxKey = _blocks.Keys.Max();
        }

        private static bool TryMarker(string line, out int key)
        {
            key = 0;
            if (!line.StartsWith("【章节】第", StringComparison.Ordinal) ||
                !line.EndsWith("章", StringComparison.Ordinal)) return false;
            var middle = line[5..^1];
            if (middle.Length == 0 || middle.Length > 9) return false;
            foreach (var ch in middle)
            {
                if (!char.IsAsciiDigit(ch)) return false;
            }
            return int.TryParse(middle, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out key) && key > 0;
        }

        private static string ComposeBlock(int idx, string titleLine, string text) =>
            $"【章节】第{idx}章\r\n== {titleLine} ==\r\n" + text.ReplaceLineEndings("\r\n") + "\r\n\r\n";

        private void WriteSidecar(long length)
        {
            JsonFiles.Write(_sidecarPath, new JsonObject { ["length"] = length }, indented: false);
            _hasCheckpoint = true;
        }

        private bool TryReadSidecar(out long length)
        {
            length = 0;
            try
            {
                if (!File.Exists(_sidecarPath)) return false;
                if (JsonNode.Parse(File.ReadAllText(_sidecarPath)) is JsonObject data &&
                    data["length"] is not null)
                {
                    length = (long)JsonUtil.Double(data["length"], 0);
                    return length > 0;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
            }
            return false;
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public static string TitleLine(Chapter chapter, int idx)
    {
        var probe = HtmlBookParser.StripQuotes(chapter.Title);
        if (!ChapterPrefix.IsMatch(probe)) return $"第{idx}章 {chapter.Title}";
        return chapter.Title;
    }

    private static bool? VerifyOf(JsonObject source)
    {
        return source["verify_ssl"] is null ? null : JsonUtil.Truthy(source["verify_ssl"]);
    }

    private static IReadOnlyDictionary<string, string>? HeaderOf(JsonObject source)
    {
        if (source["headers"] is not JsonObject headers) return null;
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in headers)
        {
            output[key] = JsonUtil.Str(value);
        }
        return output.Count > 0 ? output : null;
    }
}
