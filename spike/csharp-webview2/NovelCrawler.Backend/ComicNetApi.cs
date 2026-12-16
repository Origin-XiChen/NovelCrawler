using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Comic;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private const string ComicImgUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36";

    private async Task<bool> ComicSearchAsync(HttpContext context)
    {
        var keyword = FirstQuery(context, "q").Trim();
        if (keyword.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少关键词" });
            return true;
        }
        var srcs = FilterComicSrcs(FirstQuery(context, "source"));
        if (srcs.Count == 0)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["error"] = "所选漫画源均已停用" });
            return true;
        }
        var items = new JsonArray();
        var errors = new JsonArray();
        if (srcs.Count == 1)
        {
            List<ComicSearchHit> result;
            try
            {
                result = _comic.Search(keyword, source: srcs[0]);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, 502,
                    new JsonObject { ["error"] = $"漫画搜索失败: {ComicService.FormatError(ex)}" });
                return true;
            }
            foreach (var hit in result) items.Add(ComicSearchHitJson(hit));
        }
        else
        {
            var jobs = srcs.Select(src => Task.Run(() => SearchOneComic(keyword, src))).ToList();
            for (var index = 0; index < jobs.Count; index++)
            {
                var (src, result, error) = await jobs[index];
                if (error.Length > 0)
                {
                    errors.Add($"{src}: {error}");
                    continue;
                }
                foreach (var hit in result)
                {
                    var item = ComicSearchHitJson(hit);
                    item["source_key"] = src;
                    items.Add(item);
                }
            }
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["items"] = items,
            ["errors"] = errors,
        });
        return true;
    }

    private async Task<bool> ComicSearchStartAsync(HttpContext context)
    {
        var keyword = FirstQuery(context, "q").Trim();
        if (keyword.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少关键词" });
            return true;
        }
        var srcs = FilterComicSrcs(FirstQuery(context, "source"));
        if (srcs.Count == 0)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["error"] = "所选漫画源均已停用" });
            return true;
        }
        var tid = _comicSearchTasks.Start(keyword, srcs);
        await WriteJsonAsync(context, 200, new JsonObject { ["task_id"] = tid });
        return true;
    }

    private async Task<bool> ComicSearchProgressAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var body = _comicSearchTasks.Progress(tid);
        if (body is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "任务不存在" });
            return true;
        }
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> ComicSearchResultAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var (found, pending, body) = _comicSearchTasks.TakeResult(tid);
        if (!found)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "任务不存在" });
            return true;
        }
        if (pending)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["pending"] = true });
            return true;
        }
        await WriteJsonAsync(context, 200, body!);
        return true;
    }

    private async Task<bool> ComicTocAsync(HttpContext context)
    {
        var mangaId = FirstQuery(context, "id").Trim();
        if (mangaId.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少漫画 ID" });
            return true;
        }
        var source = FirstQuery(context, "source").Trim();
        if (source.Length == 0) source = "mangadex";
        Exception? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var chapters = _comic.Chapters(mangaId, source);
                var items = new JsonArray();
                foreach (var chapter in chapters)
                {
                    items.Add(new JsonObject
                    {
                        ["id"] = chapter.Id,
                        ["title"] = chapter.Title,
                        ["volume"] = chapter.Volume,
                        ["chapter"] = chapter.Chapter,
                        ["lang"] = chapter.Lang,
                    });
                }
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["chapters"] = items,
                });
                return true;
            }
            catch (CopyBlockedException ex)
            {
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["error"] = ex.Message,
                    ["blocked"] = true,
                    ["hint"] = "换用其它源或配置代理后可继续",
                });
                return true;
            }
            catch (Exception ex)
            {
                last = ex;
                var message = ex.Message;
                if (attempt == 0 &&
                    (message.Contains("210", StringComparison.Ordinal) ||
                     message.Contains("429", StringComparison.Ordinal) ||
                     message.Contains("过频", StringComparison.Ordinal) ||
                     message.Contains("拦截", StringComparison.Ordinal)))
                {
                    Thread.Sleep(5000);
                    continue;
                }
                break;
            }
        }
        await WriteJsonAsync(context, 502,
            new JsonObject { ["error"] = $"话列表获取失败: {last?.Message}" });
        return true;
    }

    private async Task<bool> ComicPagesAsync(HttpContext context)
    {
        var source = FirstQuery(context, "source").Trim();
        if (source.Length == 0) source = "mangadex";
        var comicId = FirstQuery(context, "comic_id").Trim();
        var epId = FirstQuery(context, "ep_id").Trim();
        if (epId.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少话 ID" });
            return true;
        }
        List<string> urls;
        try
        {
            urls = _comic.Pages(epId, source, comicId);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 502,
                new JsonObject { ["error"] = $"图片列表获取失败: {ex.Message}" });
            return true;
        }
        var items = new JsonArray();
        foreach (var url in urls) items.Add(url);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["urls"] = items,
            ["source"] = source,
        });
        return true;
    }

    private async Task<bool> ComicImgAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        if (!url.StartsWith("http", StringComparison.Ordinal))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法图片地址" });
            return true;
        }
        var denied = RemoteUrlError(url, "图片地址");
        if (denied is not null)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = denied });
            return true;
        }
        var source = FirstQuery(context, "source").Trim();
        if (source.Length == 0) source = "mangadex";
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = ComicImgUserAgent,
            ["Referer"] = _comic.ImgReferer(source),
        };
        try
        {
            var response = _comic.Http.SendRaw(url, headers: headers, timeout: 30);
            if (response.Status == 200)
            {
                var ctype = response.ContentType.Length > 0 ? response.ContentType : "image/jpeg";
                await WriteBytesAsync(context, 200, ctype, response.Body, null);
                return true;
            }
            throw new ComicSourceException($"HTTP {response.Status}");
        }
        catch (Exception ex)
        {
            if (source == "mangadex" && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri.AbsolutePath.StartsWith("/data/", StringComparison.Ordinal) &&
                !string.Equals(uri.Host, "uploads.mangadex.org", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var fallback = _comic.Http.SendRaw("https://uploads.mangadex.org" + uri.AbsolutePath,
                        headers: headers, timeout: 30);
                    if (fallback.Status == 200)
                    {
                        var ctype = fallback.ContentType.Length > 0 ? fallback.ContentType : "image/jpeg";
                        await WriteBytesAsync(context, 200, ctype, fallback.Body, null);
                        return true;
                    }
                }
                catch (Exception)
                {
                }
            }
            await WriteJsonAsync(context, 502,
                new JsonObject { ["error"] = $"图片加载失败: {ex.Message}" });
            return true;
        }
    }

    private async Task<bool> ComicSourceTestAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            data = new JsonObject();
        }
        var name = JsonUtil.Trimmed(data["name"]);
        if (name.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少源名" });
            return true;
        }
        try
        {
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["result"] = _comic.TestSource(name),
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
        }
        return true;
    }

    private async Task<bool> ComicSubsRefreshAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var url = JsonUtil.Trimmed(data["url"]);
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少订阅地址" });
            return true;
        }
        var sub = _comicSubs.Find(url);
        if (sub is null)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "未找到该订阅" });
            return true;
        }
        var subName = JsonUtil.Str(sub["name"]);
        if (subName.Length == 0) subName = "订阅";
        var tid = _comicTasks.StartRefresh(url, subName);
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["task_id"] = tid });
        return true;
    }

    private async Task<bool> ComicShelfRefreshAsync(HttpContext context)
    {
        var shelf = _comicShelf.Load();
        var results = new JsonObject?[shelf.Count];
        using (var gate = new SemaphoreSlim(3, 3))
        {
            var jobs = new List<Task>(shelf.Count);
            for (var index = 0; index < shelf.Count; index++)
            {
                var slot = index;
                var entry = shelf[index];
                jobs.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        results[slot] = CheckComicEntry(entry);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }));
            }
            await Task.WhenAll(jobs);
        }
        var output = new JsonArray();
        foreach (var item in results)
        {
            if (item is not null) output.Add(item);
        }
        var updated = results.Count(item =>
            item is not null && JsonUtil.Int(item["new"]) > 0);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["results"] = output,
            ["updated"] = updated,
        });
        return true;
    }

    private JsonObject CheckComicEntry(JsonObject entry)
    {
        var title = JsonUtil.Str(entry["title"]);
        var source = JsonUtil.Str(entry["source"]);
        var comicId = JsonUtil.Str(entry["comic_id"]);
        var result = _comic.CheckUpdates(comicId, source, title);
        var total = JsonUtil.Int(result["total"]);
        var have = JsonUtil.Int(result["have"]);
        _comicShelf.UpdateEntry(source, comicId, total, have);
        return new JsonObject
        {
            ["title"] = title,
            ["ok"] = JsonUtil.Truthy(result["ok"]),
            ["total"] = total,
            ["have"] = have,
            ["new"] = JsonUtil.Int(result["new"]),
            ["error"] = JsonUtil.Str(result["error"]),
        };
    }

    private async Task<bool> ComicSubsDeleteAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        var ok = _comicSubs.Remove(url);
        if (ok) _comic.InvalidateCimocCache();
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该订阅",
        });
        return true;
    }

    private async Task<bool> ComicSourceDeleteAsync(HttpContext context)
    {
        var key = FirstQuery(context, "key").Trim();
        var ok = _comicSources.Remove(key);
        if (ok) _comic.InvalidateCimocCache();
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该源",
        });
        return true;
    }

    private async Task<bool> ComicDownloadAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var title = JsonUtil.Trimmed(data["title"]);
        var source = JsonUtil.Trimmed(data["source"]);
        if (source.Length == 0) source = "mangadex";
        var comicId = JsonUtil.Trimmed(data["comic_id"]);
        var mode = JsonUtil.Trimmed(data["mode"]);
        if (mode.Length == 0) mode = "per_chapter";
        if (mode is not ("per_chapter" or "merged" or "zip")) mode = "per_chapter";
        var chaptersNode = data["chapters"];
        if (title.Length == 0 || !JsonUtil.Truthy(chaptersNode))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书名或章节" });
            return true;
        }
        if (chaptersNode is not JsonArray chaptersArray)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "章节格式错误" });
            return true;
        }
        var total = chaptersArray.Count;
        var chapters = chaptersArray.OfType<JsonObject>()
            .Select(node => (JsonObject)node.DeepClone())
            .ToList();
        var cover = data["cover"] is null ? "" : JsonUtil.Trimmed(data["cover"]);
        var tid = _comicTasks.StartDownload(title, chapters, total, source, comicId, mode, cover);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["task_id"] = tid,
            ["total"] = total,
        });
        return true;
    }

    /// <summary>POST /api/comic_resume → 按收藏/已下载目录记录的断点信息补齐缺话（下载器按 .partial.json 跳过已完成话）。</summary>
    private async Task<bool> ComicResumeAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var title = JsonUtil.Trimmed(data["title"]);
        var comicId = JsonUtil.Trimmed(data["comic_id"]);
        var source = JsonUtil.Trimmed(data["source"]);
        if (source.Length == 0) source = "mangadex";
        if (title.Length == 0 || comicId.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书名或漫画 ID" });
            return true;
        }
        var shelfEntry = _comicShelf.Find(source, comicId);
        // 若只是重启恢复出来的暂停任务，用户从书架/已下载点继续时直接丢弃旧占位任务另起
        _comicTasks.DropRestored(source, comicId);
        if (_comicTasks.IsActive(source, comicId))
        {
            await WriteJsonAsync(context, 409,
                new JsonObject { ["error"] = "该漫画已有下载任务在进行中,可到「下载任务」查看进度" });
            return true;
        }
        var mode = JsonUtil.Trimmed(data["mode"]);
        if (mode.Length == 0 && shelfEntry is not null) mode = JsonUtil.Str(shelfEntry["dl_mode"]);
        if (mode is not ("per_chapter" or "merged" or "zip"))
        {
            mode = "per_chapter";
        }
        var cover = data["cover"] is null ? "" : JsonUtil.Trimmed(data["cover"]);
        if (cover.Length == 0 && shelfEntry is not null) cover = JsonUtil.Str(shelfEntry["cover"]);
        List<ComicChapterHit> chapterHits;
        try
        {
            chapterHits = _comic.Chapters(comicId, source);
        }
        catch (CopyBlockedException ex)
        {
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["error"] = ex.Message,
                ["blocked"] = true,
                ["hint"] = "换用其它源或配置代理后可继续",
            });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 502,
                new JsonObject { ["error"] = $"话列表获取失败: {ex.Message}" });
            return true;
        }
        if (chapterHits.Count == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "该漫画暂无可下载的话" });
            return true;
        }
        var chapters = new List<JsonObject>();
        foreach (var chapter in chapterHits)
        {
            chapters.Add(new JsonObject
            {
                ["id"] = chapter.Id,
                ["title"] = chapter.Title,
                ["volume"] = chapter.Volume,
                ["chapter"] = chapter.Chapter,
                ["lang"] = chapter.Lang,
            });
        }
        var tid = _comicTasks.StartDownload(title, chapters, chapters.Count, source, comicId, mode, cover);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["task_id"] = tid,
            ["total"] = chapters.Count,
            ["mode"] = mode,
        });
        return true;
    }

    private async Task<bool> ComicCompressAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = await ReadBodyAllowEmptyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var title = JsonUtil.Trimmed(body["title"]);
        if (title.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书名" });
            return true;
        }
        var quality = JsonUtil.Str(_config.LoadSettings()["pdf_quality"]).Trim();
        if (quality.Length == 0) quality = "hq";
        if (quality is not ("hq" or "eco"))
        {
            await WriteJsonAsync(context, 400,
                new JsonObject { ["error"] = "请先在设置中把「PDF 图片质量」改为 高清 或 省流" });
            return true;
        }
        var bookDir = Path.Combine(_paths.ComicOutDir, Path.GetFileName(title));
        if (!Directory.Exists(bookDir))
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "目录不存在" });
            return true;
        }
        var names = ListPdfFiles(bookDir, "_压缩");
        if (names.Count == 0)
        {
            await WriteJsonAsync(context, 404,
                new JsonObject { ["error"] = "没有可压缩的 PDF(可能均已压缩过)" });
            return true;
        }
        long before = 0;
        long after = 0;
        try
        {
            foreach (var name in names)
            {
                var path = Path.Combine(bookDir, name);
                var destination = path[..^4] + "_压缩.pdf";
                ComicPdfFile.Compress(path, destination, quality);
                before += new FileInfo(path).Length;
                after += new FileInfo(destination).Length;
            }
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500,
                new JsonObject { ["error"] = "压缩失败: " + Shorten(ex.Message, 200) });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["files"] = names.Count,
            ["before"] = before,
            ["after"] = after,
        });
        return true;
    }

    private async Task<bool> ComicSplitAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = await ReadBodyAllowEmptyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var title = JsonUtil.Trimmed(body["title"]);
        if (title.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书名" });
            return true;
        }
        var bookDir = Path.Combine(_paths.ComicOutDir, Path.GetFileName(title));
        if (!Directory.Exists(bookDir))
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "目录不存在" });
            return true;
        }
        JsonObject? meta = null;
        try
        {
            var metaPath = Path.Combine(bookDir, "meta.json");
            if (File.Exists(metaPath))
            {
                meta = JsonNode.Parse(File.ReadAllText(metaPath)) as JsonObject;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            meta = null;
        }
        if (meta is not null && JsonUtil.Str(meta["mode"]) == "merged")
        {
            var allChapters = new List<JsonObject>();
            foreach (var volumeNode in meta["volumes"] as JsonArray ?? new JsonArray())
            {
                if (volumeNode is not JsonObject volume) continue;
                foreach (var chapterNode in volume["chapters"] as JsonArray ?? new JsonArray())
                {
                    if (chapterNode is JsonObject chapter) allChapters.Add(chapter);
                }
            }
            var valid = allChapters.Where(chapter =>
            {
                var first = JsonUtil.Int(chapter["first_page"]);
                var last = JsonUtil.Int(chapter["last_page"]);
                return first >= 1 && last >= first;
            }).ToList();
            var srcName = JsonUtil.Str(meta["pdf"]).Trim();
            var src = srcName.Length > 0 ? Path.Combine(bookDir, Path.GetFileName(srcName)) : "";
            if (srcName.Length > 0 && File.Exists(src) && valid.Count > 0)
            {
                List<JsonObject> made;
                int skipped;
                try
                {
                    (made, skipped) = ComicPdfFile.SplitChapters(src, valid, bookDir);
                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(context, 500,
                        new JsonObject { ["error"] = "拆分失败: " + Shorten(ex.Message, 200) });
                    return true;
                }
                if (made.Count > 0)
                {
                    try
                    {
                        JsonFiles.Write(Path.Combine(bookDir, "meta_split.json"),
                            ComicPdfFile.BuildSplitMeta(meta, made));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["mode"] = "chapter",
                    ["files"] = made.Count,
                    ["skipped"] = skipped,
                    ["total"] = allChapters.Count,
                });
                return true;
            }
        }
        var per = 50;
        var perNode = body["pages_per_part"];
        if (JsonUtil.Truthy(perNode)) per = ParseIntLike(perNode, 50);
        if (per < 5 || per > 500)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "每卷页数需在 5~500 之间" });
            return true;
        }
        var names = ListPdfFiles(bookDir, "_拆");
        if (names.Count == 0)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "目录下没有 PDF" });
            return true;
        }
        var parts = 0;
        var done = 0;
        try
        {
            foreach (var name in names)
            {
                var path = Path.Combine(bookDir, name);
                if (!PdfImages.TryReadPages(path, out var pages)) continue;
                if (pages.Count <= per) continue;
                parts += ComicPdfFile.Split(path, per, bookDir).Count;
                done++;
            }
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500,
                new JsonObject { ["error"] = "拆分失败: " + Shorten(ex.Message, 200) });
            return true;
        }
        if (done == 0)
        {
            await WriteJsonAsync(context, 404,
                new JsonObject { ["error"] = $"没有超过 {per} 页的大 PDF,无需拆分" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["mode"] = "pages",
            ["files"] = done,
            ["parts"] = parts,
            ["pages"] = per,
        });
        return true;
    }

    private static List<string> ListPdfFiles(string dir, string excludedMarker)
    {
        try
        {
            return Directory.GetFiles(dir)
                .Select(Path.GetFileName)
                .Where(name => name is { Length: > 0 })
                .Select(name => name!)
                .Where(name => name.ToLowerInvariant().EndsWith(".pdf", StringComparison.Ordinal) &&
                               !name.Contains(excludedMarker, StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    private static int ParseIntLike(JsonNode? node, int fallback)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var integer)) return integer;
            if (value.TryGetValue<double>(out var number) && double.IsFinite(number)) return (int)number;
            if (value.TryGetValue<string>(out var text) &&
                int.TryParse(text.Trim(), out var parsed))
            {
                return parsed;
            }
        }
        return fallback;
    }

    private static string Shorten(string text, int length) =>
        text.Length > length ? text[..length] : text;

    private List<string> FilterComicSrcs(string raw)
    {
        var srcs = raw.Split(',')
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
        if (srcs.Count == 0) srcs = new List<string> { "mangadex" };
        try
        {
            var states = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var node in _comicSources.GetSources())
            {
                if (node is JsonObject source)
                {
                    states[JsonUtil.Str(source["key"])] = JsonUtil.Truthy(source["enabled"]);
                }
            }
            srcs = srcs.Where(src => !states.TryGetValue(src, out var enabled) || enabled).ToList();
        }
        catch (Exception)
        {
        }
        return srcs;
    }

    private (string Src, List<ComicSearchHit> Result, string Error) SearchOneComic(
        string keyword, string src)
    {
        try
        {
            return (src, _comic.Search(keyword, source: src), "");
        }
        catch (Exception ex)
        {
            return (src, new List<ComicSearchHit>(), ComicService.FormatError(ex));
        }
    }

    private static JsonObject ComicSearchHitJson(ComicSearchHit hit) => new()
    {
        ["id"] = hit.Id,
        ["title"] = hit.Title,
        ["cover"] = hit.Cover,
        ["lang"] = hit.Lang,
        ["desc"] = hit.Desc,
    };
}