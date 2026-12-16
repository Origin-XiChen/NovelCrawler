using System.Text;
using System.Text.Json;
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

        var header = $"《{book.Title}》\r\n来源: {JsonUtil.Str(source["name"])} | {book.Url}\r\n\r\n";
        TxtChapterStore store;
        try
        {
            Directory.CreateDirectory(outDir);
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
                if (!store.FlushMerge()) log("  ⚠ 缺失章节重排落盘失败，下次「继续下载」会重新补齐");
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

        var written = store.Count;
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

        for (var i = 0; i < collected.Count; i++)
        {
            if (JsonUtil.Int(collected[i]["idx"], 0) <= 0) collected[i]["idx"] = i + 1;
        }
        collected = OrderedChapters(collected);
        var doneIdx = new HashSet<int>(collected.Select(item => JsonUtil.Int(item["idx"], 0)));

        void SavePartial()
        {
            try
            {
                var tmp = partialPath + ".tmp";
                File.WriteAllText(tmp, new JsonArray(collected.Select(item => item.DeepClone()).ToArray())
                    .ToJsonString());
                File.Move(tmp, partialPath, overwrite: true);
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

        // 补齐的缺失章是后抓到的：写出前必须按章节序号重排，否则补章会跑到全书末尾
        collected = OrderedChapters(collected);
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
        private readonly HashSet<int> _staged = new();
        private string _prefix = "";
        private int _maxKey;
        private bool _pendingMerge;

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
            // 上次写到一半被杀：截回最后一次确认完整的长度（丢掉半截章节）
            if (TryReadSidecar(out var validLen) && validLen > 0 && validLen < raw.Length)
            {
                try
                {
                    using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.Read);
                    fs.SetLength(validLen);
                    fs.Flush(flushToDisk: true);
                    raw = raw.AsSpan(0, (int)validLen).ToArray();
                }
                catch (IOException)
                {
                    // 截断失败（文件被占用等）：退回按现有内容解析
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
            Parse(raw);
        }

        public int Count => _blocks.Count;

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
            _staged.Add(idx);
            _pendingMerge = true;
        }

        /// <summary>把暂存的缺失章按序号合并进整个文件；失败时退化为追加，保证内容不丢。</summary>
        public bool FlushMerge()
        {
            if (!_pendingMerge || _staged.Count == 0)
            {
                _pendingMerge = false;
                return true;
            }
            var sb = new StringBuilder(_prefix);
            foreach (var pair in _blocks) sb.Append(pair.Value);
            var bytes = Utf8.GetBytes(sb.ToString());
            var tmp = _path + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                for (var attempt = 0; attempt < 12; attempt++)
                {
                    try
                    {
                        if (File.Exists(_path))
                        {
                            File.Replace(tmp, _path, null, ignoreMetadataErrors: true);
                        }
                        else
                        {
                            File.Move(tmp, _path);
                        }
                        _staged.Clear();
                        _pendingMerge = false;
                        WriteSidecar(bytes.LongLength);
                        return true;
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(150);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Thread.Sleep(150);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            TryDelete(tmp);
            // 重排失败（文件被占用等）：至少把洞章追加到末尾，内容不丢
            try
            {
                foreach (var idx in _staged.OrderBy(value => value))
                {
                    if (!_blocks.TryGetValue(idx, out var block)) continue;
                    var blockBytes = Utf8.GetBytes(block);
                    using var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    fs.Write(blockBytes, 0, blockBytes.Length);
                    fs.Flush(flushToDisk: true);
                    WriteSidecar(fs.Length);
                }
                _staged.Clear();
                _pendingMerge = false;
                return false;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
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
            $"【章节】第{idx}章\r\n== {titleLine} ==\r\n" + text.Replace("\n", "\r\n") + "\r\n\r\n";

        private void WriteSidecar(long length)
        {
            try
            {
                var tmp = _sidecarPath + ".tmp";
                File.WriteAllText(tmp, new JsonObject { ["length"] = length }.ToJsonString());
                File.Move(tmp, _sidecarPath, overwrite: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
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