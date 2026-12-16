using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
    private static readonly Regex ChapterMark =
        new(@"^【章节】第(\d+|[一二三四五六七八九十百千零两]+)章$", RegexOptions.Compiled);
    private static readonly Regex BookId = new(@"/book/(\d+)/", RegexOptions.Compiled);
    private static readonly Regex ChapterId = new(@"/chapter/(\d+)/", RegexOptions.Compiled);
    private static readonly Regex NextPage = new(NextPagePattern, RegexOptions.Compiled);
    private static readonly Regex FirstChapter = new(@"^第\s*(1|[一二三四五六七八九十百千零两]+)\s*章", RegexOptions.Compiled);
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
        var workers = Math.Max(1, options.Workers);
        log($"  共 {total} 章,本次下载 {start}~{end} 章" + (workers > 1 ? $"(并发 {workers})" : ""));

        return string.Equals(options.Format, "epub", StringComparison.OrdinalIgnoreCase)
            ? DownloadEpub(book, source, chapters, start, end, charset, options, outDir, log, progress, cancelCheck)
            : DownloadTxt(book, source, chapters, start, end, charset, options, outDir, log, progress, cancelCheck);
    }

    private DownloadOutcome DownloadTxt(
        DownloadBook book,
        JsonObject source,
        List<Chapter> chapters,
        int start,
        int end,
        string charset,
        DownloadOptions options,
        string outDir,
        Action<string> log,
        Action<int, int, string, bool> progress,
        Action cancelCheck)
    {
        var outPath = Path.Combine(outDir,
            $"{SafeFileName(book.Title.Length > 0 ? book.Title : "novel")}[{SafeFileName(JsonUtil.Str(source["name"]))}].txt");

        HashSet<int> doneIdx;
        try
        {
            Directory.CreateDirectory(outDir);
            doneIdx = DoneIdxSet(outPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DownloadFailureException($"下载目录权限错误: {ex.Message}");
        }
        if (doneIdx.Count > 0) log($"  断点续传:已下载 {doneIdx.Count} 章,按序号补齐缺失章节");

        var isNew = !File.Exists(outPath) || new FileInfo(outPath).Length == 0;
        var failed = new List<(int Idx, string Title)>();

        try
        {
            using var stream = new FileStream(outPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
            if (isNew)
            {
                // 对齐 Python 文本模式写入（Windows 下 \n → \r\n）
                writer.Write($"《{book.Title}》\r\n来源: {JsonUtil.Str(source["name"])} | {book.Url}\r\n\r\n");
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            foreach (var (idx, text) in IterChapters(chapters, start, end, doneIdx, source, charset, options,
                         log, progress, cancelCheck, (idx, title) => failed.Add((idx, title))))
            {
                var chapter = chapters[idx - 1];
                writer.Write($"【章节】第{idx}章\r\n");
                writer.Write($"== {TitleLine(chapter, idx)} ==\r\n");
                writer.Write(text.Replace("\n", "\r\n"));
                writer.Write("\r\n\r\n");
                writer.Flush();
                stream.Flush(flushToDisk: true);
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

        var written = CountDone(outPath);
        if (written == 0 && failed.Count > 0)
        {
            throw new DownloadFailureException($"全部 {failed.Count} 章下载失败,请检查书源或网络后重试");
        }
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
        string outDir,
        Action<string> log,
        Action<int, int, string, bool> progress,
        Action cancelCheck)
    {
        var partialPath = Path.Combine(outDir, $"{SafeFileName(book.Title.Length > 0 ? book.Title : "novel")}.partial.json");
        var collected = new List<JsonObject>();
        if (File.Exists(partialPath))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(partialPath)) is JsonArray saved)
                {
                    collected.AddRange(saved.OfType<JsonObject>().Select(item => (JsonObject)item.DeepClone()));
                    log($"  断点续传:恢复 {collected.Count} 章已下载进度");
                }
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
            {
                collected.Clear();
            }
        }

        var doneIdx = new HashSet<int>();
        for (var i = 0; i < collected.Count; i++)
        {
            var idx = JsonUtil.Int(collected[i]["idx"], 0);
            doneIdx.Add(idx > 0 ? idx : i + 1);
        }

        void SavePartial()
        {
            try
            {
                File.WriteAllText(partialPath, new JsonArray(collected.Select(item => item.DeepClone()).ToArray())
                    .ToJsonString());
            }
            catch (IOException)
            {
                // 落盘失败不阻塞下载
            }
            catch (UnauthorizedAccessException)
            {
                // 落盘失败不阻塞下载
            }
        }

        var failed = new List<(int Idx, string Title)>();
        var lastSaved = 0;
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

        var outPath = Path.Combine(outDir,
            $"{SafeFileName(book.Title.Length > 0 ? book.Title : "novel")}[{SafeFileName(JsonUtil.Str(source["name"]))}].epub");
        var cover = Array.Empty<byte>();
        try
        {
            cover = _covers.CoverBytesFor(Path.GetFileName(outPath), book.Cover);
        }
        catch (Exception)
        {
            // 与 Python 一致：封面失败不影响导出
        }
        EpubWriter.Write(book.Title.Length > 0 ? book.Title : "小说", JsonUtil.Str(source["name"]),
            collected, outPath, cover.Length > 0 ? cover : null);
        var finalDone = new HashSet<int>(collected.Select(item => JsonUtil.Int(item["idx"], 0)));
        var complete = chapters.Count > 0 && Enumerable.Range(1, chapters.Count).All(finalDone.Contains);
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
                progress(currentIdx, total, chapter.Title, true);
                onFail(currentIdx, chapter.Title);
                continue;
            }
            log($"  ✓ {currentIdx}/{total} {chapter.Title}");
            var speedNotice = outcome.Throttled
                ? rate.OnThrottle(outcome.Reason.Length > 0 ? outcome.Reason : "限流")
                : rate.OnSuccess();
            if (speedNotice is not null) log("  " + speedNotice);
            progress(currentIdx, total, chapter.Title, false);
            yield return (currentIdx, outcome.Text);
        }

        ChapterFetchResult FetchOne(int idx)
        {
            var chapter = chapters[idx - 1];
            try
            {
                return FetchChapterEx(chapter, source, charset);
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

    private static HashSet<int> DoneIdxSet(string outPath)
    {
        var done = new HashSet<int>();
        if (!File.Exists(outPath)) return done;
        try
        {
            foreach (var line in File.ReadLines(outPath))
            {
                var match = ChapterMark.Match(line);
                if (match.Success && match.Groups[1].Value.All(char.IsAsciiDigit))
                {
                    done.Add(int.Parse(match.Groups[1].Value));
                }
            }
        }
        catch (IOException)
        {
            return new HashSet<int>();
        }
        return done;
    }

    private static int CountDone(string outPath) => DoneIdxSet(outPath).Count;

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