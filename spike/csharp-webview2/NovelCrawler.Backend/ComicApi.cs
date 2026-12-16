using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Comic;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Mobile;
using NovelCrawler.Backend.Reading;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private async Task<bool> ComicSourcesAsync(HttpContext context)
    {
        var sources = _comicSources.GetSources();
        var cooldown = _comic.CopyCooldownStatus();
        if (JsonUtil.Truthy(cooldown["blocked"]))
        {
            var remaining = JsonUtil.Int(cooldown["remaining_minutes"]);
            foreach (var node in sources)
            {
                if (node is not JsonObject item || JsonUtil.Str(item["key"]) != "copymanga") continue;
                var note = JsonUtil.Str(item["note"]);
                item["note"] = note + $" · IP 封禁冷却中(剩余 {remaining} 分钟)";
                break;
            }
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["sources"] = sources,
            ["copy_cooldown"] = cooldown,
        });
        return true;
    }

    /// <summary>POST /api/comic_clear_cooldown → 确认已更换代理/IP 后手动解除拷贝漫画封禁冷却。</summary>
    private async Task<bool> ComicClearCooldownAsync(HttpContext context)
    {
        _comic.ClearCopyCooldown();
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["copy_cooldown"] = _comic.CopyCooldownStatus(),
        });
        return true;
    }

    private async Task<bool> ComicToggleAsync(HttpContext context)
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
            await WriteJsonAsync(context, 200, _comicSources.SetState(name, JsonUtil.Truthy(data["enabled"])));
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
        }
        return true;
    }

    private async Task<bool> ComicImportAsync(HttpContext context)
    {
        var data = await ReadBodyAsync(context);
        var text = JsonUtil.Trimmed(data["json"]);
        if (text.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少规则 JSON" });
            return true;
        }
        JsonObject result;
        try
        {
            result = _comicSources.Import(text);
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
            return true;
        }
        if (JsonUtil.Int(result["added"]) > 0) _comic.InvalidateCimocCache();
        var body = new JsonObject { ["ok"] = true };
        foreach (var (key, value) in result) body[key] = value?.DeepClone();
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> ComicSubsListAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["subscriptions"] = ToJsonArray(_comicSubs.Load()),
        });
        return true;
    }

    private async Task<bool> ComicSubsAddAsync(HttpContext context)
    {
        var data = await ReadBodyAsync(context);
        var url = JsonUtil.Trimmed(data["url"]);
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400,
                new JsonObject { ["error"] = "缺少订阅地址(GitHub 仓库或规则直链)" });
            return true;
        }
        JsonObject sub;
        try
        {
            sub = _comicSubs.Add(
                JsonUtil.Str(data["name"]),
                url,
                data.TryGetPropertyValue("file", out var file) ? JsonUtil.Str(file).Trim() : "",
                data.TryGetPropertyValue("remark", out var remark) ? JsonUtil.Str(remark) : "");
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["subscription"] = sub.DeepClone(),
        });
        return true;
    }

    private async Task<bool> ComicSubsPendingAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        var sub = _comicSubs.Find(url);
        if (sub is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该订阅" });
            return true;
        }
        JsonNode? pending = sub.TryGetPropertyValue("pending", out var pendingNode)
            ? pendingNode?.DeepClone()
            : null;
        JsonNode? unmatched = sub.TryGetPropertyValue("unmatched", out var unmatchedNode)
            ? unmatchedNode?.DeepClone()
            : 0;
        JsonNode? status = sub.TryGetPropertyValue("status", out var statusNode)
            ? statusNode?.DeepClone()
            : "";
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["pending"] = pending,
            ["unmatched"] = unmatched,
            ["status"] = status,
        });
        return true;
    }

    private async Task<bool> ComicBaseApplyAsync(HttpContext context)
    {
        var data = await ReadBodyAsync(context);
        var url = JsonUtil.Trimmed(data["url"]);
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少订阅地址" });
            return true;
        }
        var keys = data["keys"] as JsonArray ?? new JsonArray();
        BaseApplyResult result;
        try
        {
            result = _comicSubs.ApplyBase(url, keys);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
            return true;
        }
        if (!result.Ok)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = result.Error });
            return true;
        }
        _comic.InvalidateCimocCache();
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["count"] = result.Count });
        return true;
    }

    private async Task<bool> ComicShelfGetAsync(HttpContext context)
    {
        var shelf = _comicShelf.Load();
        foreach (var entry in shelf) EnrichComicShelfEntry(entry);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["shelf"] = ToJsonArray(shelf),
        });
        return true;
    }

    /// <summary>回填断点进度：.partial.json 表示未完成下载；无活跃任务却停在 downloading 视为已中断。</summary>
    private void EnrichComicShelfEntry(JsonObject entry)
    {
        var title = JsonUtil.Str(entry["title"]);
        var source = JsonUtil.Str(entry["source"]);
        var comicId = JsonUtil.Str(entry["comic_id"]);
        var activeState = _comicTasks.ActiveState(source, comicId);
        var active = activeState.Length > 0;
        entry["dl_active"] = active;
        entry["dl_task_state"] = activeState;
        JsonObject? meta = null;
        ComicPartialInfo? partial = null;
        try
        {
            var dir = Path.Combine(_paths.ComicOutDir, Downloader.SafeFileName(title));
            partial = ComicProgress.ReadPartial(dir);
            meta = ComicProgress.ReadMeta(dir);
        }
        catch (Exception)
        {
            // 目录不可读时保持原字段
        }
        if (partial is not null)
        {
            var total = partial.Total;
            if (total <= 0 && meta?["chapters"] is JsonArray metaChapters) total = metaChapters.Count;
            entry["partial"] = true;
            entry["dl_done"] = partial.Done;
            entry["dl_total"] = total > 0 ? total : partial.Done;
            if (partial.Updated > 0) entry["dl_updated"] = partial.Updated;
            if (partial.FailedItems is { Count: > 0 }) entry["dl_failed_items"] = partial.FailedItems.DeepClone();
            if (partial.Mode.Length > 0) entry["dl_mode"] = partial.Mode;
            entry["dl_state"] = active ? (activeState == "paused" ? "paused" : "downloading") : "partial";
        }
        else
        {
            entry["partial"] = false;
            var dlState = JsonUtil.Str(entry["dl_state"]);
            var dlDone = JsonUtil.Int(entry["dl_done"], 0);
            var dlTotal = JsonUtil.Int(entry["dl_total"], 0);
            if (dlState == "downloading" && !active)
            {
                entry["dl_state"] = dlDone > 0 && dlDone < dlTotal ? "partial" : "cancelled";
            }
        }
        var doneNow = JsonUtil.Int(entry["dl_done"], 0);
        var totalNow = JsonUtil.Int(entry["dl_total"], 0);
        entry["dl_missing"] = totalNow > 0 ? Math.Max(0, totalNow - doneNow) : 0;
    }

    private async Task<bool> ComicShelfBackupAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["shelf"] = ToJsonArray(_comicShelf.Load()),
            ["exported"] = true,
        });
        return true;
    }

    private async Task<bool> ComicShelfAddAsync(HttpContext context)
    {
        var data = await ReadBodyAsync(context);
        var title = JsonUtil.Str(data["title"]).Trim();
        var source = JsonUtil.Truthy(data["source"])
            ? JsonUtil.Str(data["source"]).Trim()
            : "mangadex";
        var comicId = JsonUtil.Str(data["comic_id"]).Trim();
        if (title.Length == 0 || comicId.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书名或漫画 ID" });
            return true;
        }
        var entry = _comicShelf.Add(title, source, comicId, JsonUtil.Str(data["cover"]));
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["entry"] = entry.DeepClone(),
        });
        return true;
    }

    private async Task<bool> ComicShelfDelAsync(HttpContext context)
    {
        var data = await ReadBodyAsync(context);
        var source = JsonUtil.Truthy(data["source"])
            ? JsonUtil.Str(data["source"]).Trim()
            : "mangadex";
        var ok = _comicShelf.Remove(source, JsonUtil.Str(data["comic_id"]).Trim());
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = ok });
        return true;
    }

    private async Task<bool> ComicShelfImportAsync(HttpContext context)
    {
        var data = await ReadBodyAsync(context);
        var incomingNode = data["shelf"];
        JsonArray incoming;
        if (incomingNode is null || !JsonUtil.Truthy(incomingNode))
        {
            incoming = new JsonArray();
        }
        else if (incomingNode is JsonArray array)
        {
            incoming = array;
        }
        else
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "数据格式错误" });
            return true;
        }
        int added;
        int total;
        try
        {
            (added, total) = _comicShelf.Merge(incoming);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "导入失败: " + ex.Message });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["added"] = added,
            ["total"] = total,
        });
        return true;
    }

    private async Task<bool> ComicFilesAsync(HttpContext context)
    {
        var outDir = _paths.ComicOutDir;
        var items = new JsonArray();
        try
        {
            if (Directory.Exists(outDir))
            {
                foreach (var dir in Directory.GetDirectories(outDir)
                             .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(dir);
                    var pdfs = ListPdfs(dir);
                    if (pdfs.Count == 0) continue;
                    long totalSize = 0;
                    foreach (var pdf in pdfs)
                    {
                        totalSize += new FileInfo(Path.Combine(dir, pdf)).Length;
                    }
                    var pdfsOut = new JsonArray();
                    foreach (var pdf in pdfs.Take(200)) pdfsOut.Add(pdf);
                    var meta = ReadJsonAny(Path.Combine(dir, "meta.json")) as JsonObject;
                    var partial = ComicProgress.ReadPartial(dir);
                    var source = meta is null ? "" : JsonUtil.Str(meta["source"]);
                    var comicId = meta is null ? "" : JsonUtil.Str(meta["comic_id"]);
                    if (source.Length == 0) source = partial?.Source ?? "";
                    if (comicId.Length == 0) comicId = partial?.ComicId ?? "";
                    if (source.Length == 0 || comicId.Length == 0)
                    {
                        var matched = _comicShelf.Load()
                            .FirstOrDefault(entry => JsonUtil.Str(entry["title"]) == name);
                        if (matched is not null)
                        {
                            if (source.Length == 0) source = JsonUtil.Str(matched["source"]);
                            if (comicId.Length == 0) comicId = JsonUtil.Str(matched["comic_id"]);
                        }
                    }
                    var dlTotal = 0;
                    if (partial is not null)
                    {
                        dlTotal = partial.Total;
                        if (dlTotal <= 0 && meta?["chapters"] is JsonArray metaChapters) dlTotal = metaChapters.Count;
                        if (dlTotal <= 0) dlTotal = partial.Done;
                    }
                    var item = new JsonObject
                    {
                        ["title"] = name,
                        ["dir"] = name,
                        ["files"] = pdfs.Count,
                        ["size"] = totalSize,
                        ["pdfs"] = pdfsOut,
                        ["cover_url"] = "/api/comic_cover?title=" + PyPath.Quote(name) +
                                        "&file=" + PyPath.Quote(pdfs[0]),
                        ["meta"] = meta?.DeepClone(),
                        ["source"] = source,
                        ["comic_id"] = comicId,
                        ["partial"] = partial is not null,
                    };
                    if (partial is not null)
                    {
                        item["dl_done"] = partial.Done;
                        item["dl_total"] = dlTotal;
                        item["dl_updated"] = partial.Updated;
                        item["dl_mode"] = partial.Mode;
                        if (partial.FailedItems is { Count: > 0 })
                        {
                            item["dl_failed_items"] = partial.FailedItems.DeepClone();
                        }
                    }
                    items.Add(item);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["items"] = items,
            ["out_dir"] = outDir,
        });
        return true;
    }

    private async Task<bool> ComicPdfMetaAsync(HttpContext context)
    {
        var title = FirstQuery(context, "title").Trim();
        var fname = FirstQuery(context, "file").Trim();
        if (title.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书名" });
            return true;
        }
        var dir = Path.Combine(_paths.ComicOutDir, Path.GetFileName(title));
        var meta = ReadJsonAny(Path.Combine(dir, "meta.json"));
        var split = ReadJsonAny(Path.Combine(dir, "meta_split.json"));
        if (fname.Length > 0 && split is JsonObject splitObj &&
            JsonUtil.Str(splitObj["mode"]) == "per_chapter" &&
            splitObj["chapters"] is JsonArray splitChapters &&
            splitChapters.OfType<JsonObject>().Any(chapter => JsonUtil.Str(chapter["pdf"]) == fname))
        {
            meta = split;
        }
        var pdfs = new JsonArray();
        foreach (var pdf in ListPdfs(dir)) pdfs.Add(pdf);
        if (meta is null)
        {
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["meta"] = null,
                ["pdfs"] = pdfs,
            });
            return true;
        }
        if (fname.Length > 0 && meta is JsonObject metaObj &&
            JsonUtil.Str(metaObj["mode"]) == "per_chapter" && metaObj["volumes"] is JsonArray volumes)
        {
            foreach (var volume in volumes.OfType<JsonObject>())
            {
                if (volume["chapters"] is not JsonArray chapters) continue;
                foreach (var chapter in chapters.OfType<JsonObject>())
                {
                    if (JsonUtil.Str(chapter["pdf"]) != fname) continue;
                    await WriteJsonAsync(context, 200, new JsonObject
                    {
                        ["ok"] = true,
                        ["meta"] = meta.DeepClone(),
                        ["pdfs"] = pdfs,
                        ["current"] = chapter.DeepClone(),
                    });
                    return true;
                }
            }
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["meta"] = meta.DeepClone(),
            ["pdfs"] = pdfs,
        });
        return true;
    }

    private async Task<bool> ComicPageMetaAsync(HttpContext context)
    {
        var path = ResolveComicPdf(context);
        if (path is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        if (!PdfImages.TryReadPages(path, out var pages))
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "解析失败" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["num_pages"] = pages.Count });
        return true;
    }

    private async Task<bool> ComicPageImageAsync(HttpContext context)
    {
        var path = ResolveComicPdf(context);
        if (path is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        var page = QueryInt(context, "page", 1);
        await WriteBytesAsync(context, 200, "image/jpeg", PdfImages.PageJpeg(path, page), "max-age=3600");
        return true;
    }

    private async Task<bool> ComicCoverAsync(HttpContext context)
    {
        var title = FirstQuery(context, "title").Trim();
        var fname = FirstQuery(context, "file").Trim();
        if (title.Length == 0 || fname.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少参数" });
            return true;
        }
        if (!fname.ToLowerInvariant().EndsWith(".pdf", StringComparison.Ordinal))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法文件" });
            return true;
        }
        var path = Path.Combine(_paths.ComicOutDir, Path.GetFileName(title), Path.GetFileName(fname));
        byte[] data;
        try
        {
            data = await File.ReadAllBytesAsync(path, context.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "文件不存在" });
            return true;
        }
        var image = PdfImages.ExtractFirstImage(data);
        if (image is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "提取失败" });
            return true;
        }
        var (bytes, format) = image.Value;
        var ctype = format == "jpeg" ? "image/jpeg" : "image/png";
        await WriteBytesAsync(context, 200, ctype, bytes, "max-age=3600");
        return true;
    }

    private async Task<bool> ComicPackAsync(HttpContext context)
    {
        var title = FirstQuery(context, "title").Trim();
        if (title.Length == 0 || title.Contains("..") || title.Contains('/') || title.Contains('\\'))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "invalid title" });
            return true;
        }
        var bookDir = Path.Combine(_paths.ComicOutDir, title);
        if (!Directory.Exists(bookDir))
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "not found" });
            return true;
        }
        var pdfs = ListPdfs(bookDir);
        if (pdfs.Count == 0)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "no pdf" });
            return true;
        }
        // 系统临时目录在本机会被安全策略拒绝写入，打包临时文件放数据目录
        var tmp = Path.Combine(_paths.DataDir, "comic-pack-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            using (var archive = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                foreach (var pdf in pdfs)
                {
                    var entry = archive.CreateEntry(pdf, CompressionLevel.NoCompression);
                    using var output = entry.Open();
                    await using var input = new FileStream(Path.Combine(bookDir, pdf), FileMode.Open,
                        FileAccess.Read, FileShare.Read);
                    await input.CopyToAsync(output, context.RequestAborted);
                }
            }
            var sid = FirstQuery(context, "sid");
            var filename = title + ".zip";
            if (sid.Length > 0)
            {
                long size;
                try
                {
                    size = new FileInfo(tmp).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    size = 0;
                }
                _syncSessions.Touch(context, sid, filename, size, -1, "downloading");
                await SendAttachmentAsync(context, tmp, "application/zip", filename);
                _syncSessions.Touch(context, sid, filename, size, size, "done");
            }
            else
            {
                await SendAttachmentAsync(context, tmp, "application/zip", filename);
            }
        }
        finally
        {
            TryDelete(tmp);
        }
        return true;
    }

    private async Task<bool> ComicMobileBundleAsync(HttpContext context)
    {
        var sid = FirstQuery(context, "sid").Trim();
        if (sid.Length > 64) sid = sid[..64];
        var title = FirstQuery(context, "title").Trim();
        var wantAll = FirstQuery(context, "all").Trim() is "1" or "true" or "yes";
        string src;
        string bookDir;
        var pdfs = new List<string>();
        JsonNode? meta;
        var all = false;
        if (wantAll)
        {
            if (title.Length == 0 || title.Contains("..") || title.Contains('/') || title.Contains('\\'))
            {
                await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法漫画标题" });
                return true;
            }
            bookDir = Path.Combine(_paths.ComicOutDir, Path.GetFileName(title));
            pdfs = ListPdfs(bookDir);
            if (pdfs.Count == 0)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "这本漫画没有可打包的文件" });
                return true;
            }
            src = Path.Combine(bookDir, "__all__");
            meta = ReadJsonAny(Path.Combine(bookDir, "meta.json"));
            all = true;
        }
        else
        {
            var resolved = ResolveComicPdf(context);
            if (resolved is null)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "漫画文件不存在" });
                return true;
            }
            src = resolved;
            bookDir = Path.GetDirectoryName(src) ?? "";
            meta = ReadJsonAny(Path.Combine(bookDir, "meta.json"));
        }

        long mtimeNs;
        long statSize;
        if (File.Exists(src))
        {
            var info = new FileInfo(src);
            mtimeNs = (info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100;
            statSize = info.Length;
        }
        else
        {
            var newest = 0.0;
            foreach (var pdf in ListPdfs(bookDir))
            {
                try
                {
                    var mtime = new FileInfo(Path.Combine(bookDir, pdf)).LastWriteTimeUtc;
                    var seconds = (mtime - DateTime.UnixEpoch).TotalSeconds;
                    if (seconds > newest) newest = seconds;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            mtimeNs = (long)(newest * 1_000_000_000);
            statSize = bookDir.Length;
        }
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(src));
        var taskName = all && title.Length > 0 ? title : stem;
        var task = taskName + "(离线包)";
        var rules = _config.LoadSettings()["clean_rules"] as JsonArray ?? new JsonArray();
        var keyInput =
            $"comic|v{MobileBundle.BundleVersion}|{Path.GetFullPath(src)}|{mtimeNs}|{statSize}|{rules.ToJsonString()}";
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(keyInput))).ToLowerInvariant()[..24];
        var cacheDir = Path.Combine(_paths.DataDir, "mobile_bundles");
        try
        {
            Directory.CreateDirectory(cacheDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "无法创建离线包缓存目录" });
            return true;
        }
        var cache = Path.Combine(cacheDir, $"comic-{key}.zip");
        void Touch(long size = 0, long sent = -1, string status = "")
        {
            if (sid.Length > 0) _syncSessions.Touch(context, sid, task, size, sent, status);
        }

        string sendPath;
        string? deleteAfterSend = null;
        if (!File.Exists(cache))
        {
            Touch(status: "packing");
            var tmp = Path.Combine(cacheDir, "pack-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                if (all)
                {
                    ComicBundles.ComicBundleAll(bookDir, title, pdfs, tmp, meta,
                        (done, total) => Touch(status: $"packing {done}/{total}"));
                }
                else
                {
                    ComicBundles.ComicBundle(src, tmp, meta, title,
                        (done, total) => Touch(status: $"packing {done}/{total}"));
                }
            }
            catch (Exception ex)
            {
                Touch(status: "failed");
                TryDelete(tmp);
                await WriteJsonAsync(context, 500, new JsonObject
                {
                    ["error"] = "打包失败: " + Truncate(ex.Message, 200),
                });
                return true;
            }
            try
            {
                File.Move(tmp, cache, overwrite: true);
                sendPath = cache;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                sendPath = tmp;
                deleteAfterSend = tmp;
            }
        }
        else
        {
            sendPath = cache;
        }
        PruneBundles(cacheDir);
        long totalBytes;
        try
        {
            totalBytes = new FileInfo(sendPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "打包失败: 离线包不可读" });
            return true;
        }
        Touch(totalBytes, -1, "downloading");
        try
        {
            await SendAttachmentAsync(context, sendPath, "application/zip", $"{stem}-离线包.zip");
            Touch(totalBytes, totalBytes, "done");
        }
        finally
        {
            if (deleteAfterSend is not null) TryDelete(sendPath);
        }
        return true;
    }

    private string? ResolveComicPdf(HttpContext context)
    {
        var title = FirstQuery(context, "title").Trim();
        var fname = FirstQuery(context, "file").Trim();
        if (title.Length == 0 || fname.Length == 0 ||
            !fname.ToLowerInvariant().EndsWith(".pdf", StringComparison.Ordinal))
        {
            return null;
        }
        var path = Path.Combine(_paths.ComicOutDir, Path.GetFileName(title), Path.GetFileName(fname));
        return File.Exists(path) ? path : null;
    }

    private static List<string> ListPdfs(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return new List<string>();
            return Directory.GetFiles(dir)
                .Select(Path.GetFileName)
                .Where(name => name is not null && name.ToLowerInvariant().EndsWith(".pdf", StringComparison.Ordinal))
                .Select(name => name!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    private static JsonNode? ReadJsonAny(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            if (text.Length == 0) return null;
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static JsonArray ToJsonArray(IEnumerable<JsonObject> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add(item.DeepClone());
        return array;
    }
}