using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using NovelCrawler.Backend.Download;

namespace NovelCrawler.Backend.Comic;

public sealed record ComicDownloadStats(
    int Total,
    int Done,
    List<JsonObject> Failed,
    List<string> Made,
    string Mode);

/// <summary>漫画整本下载流水线，逐行对齐 novel/comic.py::download_comic 的产物与日志语义。</summary>
public sealed class ComicDownloader
{
    private const int ImgRetryRounds = 4;
    private const int ChPasses = 3;
    private const double ChRetryWait = 6.0;
    private const int ImgWorkers = 6;

    private sealed record Spec(int Index, JsonObject Chapter, string Label, string Dir, string Key);

    private readonly ComicService _comic;
    private readonly ComicTasks _tasks;
    private readonly ComicTaskState _state;
    private readonly string _title;
    private readonly List<JsonObject> _chapterList;
    private readonly string _source;
    private readonly string _mangaId;
    private readonly string _mode;
    private readonly string _quality;
    private readonly string _bookDir;
    private readonly string _partialPath;
    private readonly string _rawDir;
    private readonly string _metaPath;
    private readonly string _referer;
    private readonly HashSet<string> _doneIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _doneCounts = new(StringComparer.Ordinal);
    private readonly List<string> _made = new();
    private readonly Dictionary<string, string> _failReason = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _metaEntries = new(StringComparer.Ordinal);
    private readonly List<string> _metaOrder = new();
    private readonly List<Spec> _specs = new();
    private int _doneCnt;
    private int _total;

    public ComicDownloader(
        ComicService comic,
        ComicTasks tasks,
        ComicTaskState state,
        string outDir,
        string title,
        List<JsonObject> chapters,
        string source,
        string mangaId,
        string mode,
        string quality)
    {
        _comic = comic;
        _tasks = tasks;
        _state = state;
        _title = title;
        _chapterList = chapters;
        _source = source;
        _mangaId = mangaId;
        _mode = mode is "per_chapter" or "merged" or "zip" ? mode : "per_chapter";
        _quality = quality;
        _bookDir = Path.Combine(outDir, Downloader.SafeFileName(title.Length > 0 ? title : "manga"));
        _partialPath = Path.Combine(_bookDir, ".partial.json");
        _rawDir = Path.Combine(_bookDir, ".raw");
        _metaPath = Path.Combine(_bookDir, "meta.json");
        _referer = comic.ImgReferer(source);
    }

    public List<string> Run()
    {
        Directory.CreateDirectory(_bookDir);
        LoadPartial();
        var chapters = DedupeChapters();
        _total = chapters.Count;
        BuildSpecs(chapters);
        _doneCnt = _doneIds.Count;
        LoadMeta();
        ValidateDone();
        var todo = _specs.Where(spec => !_doneIds.Contains(spec.Key)).ToList();
        for (var passNo = 1; passNo <= ChPasses; passNo++)
        {
            if (todo.Count == 0) break;
            if (passNo > 1)
            {
                var wait = ChRetryWait * (passNo - 1);
                Log($"  ↻ 第 {passNo} 轮:重试 {todo.Count} 个失败话" +
                    $"(等 {wait.ToString("0", System.Globalization.CultureInfo.InvariantCulture)}s 让站点限流冷却)…");
                SleepCancellable(wait);
            }
            var next = new List<Spec>();
            foreach (var spec in todo)
            {
                CancelCheck();
                bool ok;
                string reason;
                try
                {
                    (ok, reason) = OneChapter(spec);
                }
                catch (Exception ex) when (ex is DownloadCancelledException or CopyBlockedException)
                {
                    SavePartial();
                    throw;
                }
                catch (Exception ex)
                {
                    ok = false;
                    reason = ComicService.FormatError(ex);
                    Log($"  ✗ 第 {spec.Index} 话异常: {reason}");
                }
                if (!ok)
                {
                    _failReason[spec.Key] = reason;
                    next.Add(spec);
                }
            }
            todo = next;
        }
        SavePartial();
        Package();
        if (_doneCnt >= _total && _failReason.Count == 0)
        {
            try
            {
                File.Delete(_partialPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        WriteMeta();
        LogFailures();
        return _made;
    }

    public ComicDownloadStats Stats()
    {
        var failed = new List<JsonObject>();
        foreach (var spec in _specs)
        {
            if (_failReason.TryGetValue(spec.Key, out var reason))
            {
                failed.Add(new JsonObject
                {
                    ["idx"] = spec.Index,
                    ["label"] = spec.Label,
                    ["reason"] = reason,
                });
            }
        }
        var done = _specs.Count(spec => _doneIds.Contains(spec.Key));
        return new ComicDownloadStats(_total, done, failed, _made, _mode);
    }

    private void LoadPartial()
    {
        var partial = JsonFiles.ReadObject(_partialPath);
        if (partial["done"] is not JsonArray doneArr) return;
        foreach (var node in doneArr) _doneIds.Add(JsonUtil.Str(node));
        if (partial["counts"] is JsonObject counts)
        {
            foreach (var (key, value) in counts) _doneCounts[key] = JsonUtil.Int(value);
        }
        if (_doneIds.Count > 0)
        {
            Log($"  ↻ 断点续传:跳过 {_doneIds.Count} 个已完成话");
        }
    }

    private void SavePartial()
    {
        try
        {
            var done = new JsonArray();
            foreach (var id in _doneIds.OrderBy(x => x, StringComparer.Ordinal)) done.Add(id);
            var counts = new JsonObject();
            foreach (var (key, value) in _doneCounts) counts[key] = value;
            var failed = new JsonArray();
            foreach (var spec in _specs)
            {
                if (_failReason.TryGetValue(spec.Key, out var reason))
                {
                    failed.Add(new JsonObject
                    {
                        ["idx"] = spec.Index,
                        ["label"] = spec.Label,
                        ["reason"] = reason,
                    });
                }
            }
            JsonFiles.Write(_partialPath,
                new JsonObject
                {
                    ["title"] = _title,
                    ["source"] = _source,
                    ["comic_id"] = _mangaId,
                    ["mode"] = _mode,
                    ["total"] = _total,
                    ["done_count"] = _doneIds.Count,
                    ["updated"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                    ["done"] = done,
                    ["counts"] = counts,
                    ["failed_items"] = failed,
                }, indented: false);
        }
        catch (Exception)
        {
        }
    }

    private List<JsonObject> DedupeChapters()
    {
        var chapters = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var dupItems = 0;
        foreach (var chapter in _chapterList)
        {
            var cid = ChapterId(chapter);
            if (cid.Length > 0 && !seen.Add(cid))
            {
                dupItems++;
                continue;
            }
            chapters.Add(chapter);
        }
        if (dupItems > 0)
        {
            Log($"  ⚠ 选中话里有 {dupItems} 个重复条目(同章节 id),已合并为一话");
        }
        return chapters;
    }

    private void BuildSpecs(List<JsonObject> chapters)
    {
        var usedLabels = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < chapters.Count; index++)
        {
            var chapter = chapters[index];
            var number = index + 1;
            var label = ChapterLabel(chapter, number);
            if (usedLabels.Contains(label))
            {
                var suffix = 2;
                while (usedLabels.Contains($"{label} ({suffix})")) suffix++;
                label = $"{label} ({suffix})";
            }
            usedLabels.Add(label);
            var dir = _mode != "per_chapter"
                ? Path.Combine(_rawDir, $"{number:000}_{Downloader.SafeFileName(label)}")
                : "";
            var key = ChapterId(chapter);
            if (key.Length == 0) key = label;
            _specs.Add(new Spec(number, chapter, label, dir, key));
        }
        if (usedLabels.Count != chapters.Count)
        {
            Log($"  ⚠ 选中话里有重名标签,已自动加序号区分({chapters.Count} 话)");
        }
    }

    private void LoadMeta()
    {
        if (_mode is not ("per_chapter" or "merged")) return;
        if (!File.Exists(_metaPath)) return;
        JsonObject? meta;
        try
        {
            meta = JsonNode.Parse(File.ReadAllText(_metaPath)) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            meta = null;
        }
        catch (UnauthorizedAccessException)
        {
            meta = null;
        }
        if (meta is null || JsonUtil.Str(meta["mode"]) != _mode) return;
        if (meta["chapters"] is not JsonArray previous) return;
        foreach (var node in previous)
        {
            if (node is not JsonObject entry) continue;
            var key = JsonUtil.Str(entry["cid"]);
            if (key.Length == 0) key = JsonUtil.Str(entry["id"]);
            if (key.Length == 0) key = JsonUtil.Str(entry["label"]);
            if (key.Length == 0) continue;
            _metaEntries[key] = entry;
            _metaOrder.Add(key);
        }
    }

    private void ValidateDone()
    {
        foreach (var spec in _specs)
        {
            if (!_doneIds.Contains(spec.Key)) continue;
            bool redo;
            if (_mode != "per_chapter")
            {
                var need = _doneCounts.TryGetValue(spec.Key, out var value) ? value : 0;
                var have = Directory.Exists(spec.Dir)
                    ? Directory.GetFileSystemEntries(spec.Dir).Length
                    : 0;
                redo = have < need;
            }
            else
            {
                redo = !File.Exists(Path.Combine(_bookDir, Downloader.SafeFileName(spec.Label) + ".pdf"));
            }
            if (redo)
            {
                _doneIds.Remove(spec.Key);
                _doneCnt = _doneIds.Count;
            }
            else
            {
                _tasks.ProgressDownload(_state, _doneCnt, _total, spec.Label);
            }
        }
    }

    private (bool Ok, string Reason) OneChapter(Spec spec)
    {
        var (i, chapter, label, chDir, key) = spec;
        Log($"  ▶ 第 {i}/{_total} 话 {label}:解析图片…");
        List<string> pageUrls;
        try
        {
            pageUrls = _comic.Pages(ChapterId(chapter), _source, _mangaId);
        }
        catch (Exception ex) when (ex is DownloadCancelledException or CopyBlockedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"  ✗ 第 {i} 话图片列表失败: {ComicService.FormatError(ex)}");
            _tasks.ProgressDownload(_state, _doneCnt, _total, label);
            return (false, $"图片列表失败({ComicService.FormatError(ex)})");
        }
        if (pageUrls.Count == 0)
        {
            Log($"  ⚠ 第 {i} 话无图片");
            _tasks.ProgressDownload(_state, _doneCnt, _total, label);
            return (false, "图片列表为空");
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var urls = new List<string>(pageUrls.Count);
        foreach (var url in pageUrls)
        {
            if (url.Length > 0 && seen.Add(url)) urls.Add(url);
        }
        if (urls.Count != pageUrls.Count)
        {
            Log($"  ⚠ 第 {i} 话图片列表含 {pageUrls.Count - urls.Count} 个重复地址,已去重");
        }
        var prevN = _doneCounts.TryGetValue(key, out var recorded) ? recorded : 0;
        if (prevN > 0 && prevN != urls.Count)
        {
            Log($"  ⚠ 第 {i} 话页数与此前记录不同({prevN} → {urls.Count}),以最新列表为准");
        }
        var fallback = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_source == "mangadex" && _comic.HasCustomCdns())
        {
            try
            {
                foreach (var url in _comic.MdPagesOfficial(ChapterId(chapter)))
                {
                    fallback[FileNameOf(url)] = url;
                }
            }
            catch (Exception)
            {
                fallback.Clear();
            }
        }
        var pending = new List<(int Index, string Url)>(urls.Count);
        for (var page = 0; page < urls.Count; page++) pending.Add((page, urls[page]));
        var imgMap = DownloadRound(pending, fallback, useFallback: false);
        if (imgMap.Count == 0 && fallback.Count > 0)
        {
            Log("  ↻ 自定义 CDN 全部失败,回退官方节点重试…");
            imgMap = DownloadRound(pending, fallback, useFallback: true);
        }
        for (var round = 1; round < ImgRetryRounds; round++)
        {
            var missing = pending.Where(item => !imgMap.ContainsKey(item.Index)).ToList();
            if (missing.Count == 0) break;
            Log($"  ↻ 第 {round} 轮补下失败图({missing.Count} 张)…");
            SleepCancellable(1.5 * round);
            foreach (var (index, data) in DownloadRound(missing, fallback, fallback.Count > 0))
            {
                imgMap[index] = data;
            }
        }
        if (imgMap.Count < urls.Count)
        {
            Log($"  ✗ 第 {i} 话图片不全({imgMap.Count}/{urls.Count})," +
                $"已补下 {ImgRetryRounds - 1} 轮,稍后整话自动重试(不落盘、不记完成)");
            _tasks.ProgressDownload(_state, _doneCnt, _total, label);
            return (false, $"图片不全({imgMap.Count}/{urls.Count})");
        }
        var valid = new List<byte[]>(imgMap.Count);
        foreach (var index in imgMap.Keys.OrderBy(k => k)) valid.Add(imgMap[index]);
        try
        {
            if (_mode == "per_chapter")
            {
                var images = valid.Select(data => ComicImages.Shrink(data, _quality)).ToList();
                var path = Path.Combine(_bookDir, Downloader.SafeFileName(label) + ".pdf");
                ComicPdfFile.Write(path, images);
                _made.Add(path);
                _metaEntries[key] = MetaEntry(key, label, Path.GetFileName(path), chapter, valid.Count);
                MarkMetaOrder(key);
                Log($"  ✓ 第 {i}/{_total} 话 {label}({valid.Count} 页)");
            }
            else
            {
                if (Directory.Exists(chDir))
                {
                    try
                    {
                        Directory.Delete(chDir, recursive: true);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
                Directory.CreateDirectory(chDir);
                for (var page = 0; page < valid.Count; page++)
                {
                    File.WriteAllBytes(Path.Combine(chDir, $"img{page + 1:0000}.jpg"),
                        ComicImages.Shrink(valid[page], _quality));
                }
                _metaEntries[key] = MetaEntry(key, label, "", chapter, valid.Count);
                MarkMetaOrder(key);
                Log($"  ✓ 第 {i}/{_total} 话 {label}({valid.Count} 页,已缓存)");
            }
        }
        catch (DownloadCancelledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"  ✗ 第 {i} 话处理失败: {ComicService.FormatError(ex)}");
            _tasks.ProgressDownload(_state, _doneCnt, _total, label);
            return (false, $"处理失败({ComicService.FormatError(ex)})");
        }
        _doneCounts[key] = valid.Count;
        _doneIds.Add(key);
        _doneCnt = _doneIds.Count;
        _tasks.ProgressDownload(_state, _doneCnt, _total, label);
        SavePartial();
        return (true, "");
    }

    private Dictionary<int, byte[]> DownloadRound(
        List<(int Index, string Url)> items,
        Dictionary<string, string> fallback,
        bool useFallback)
    {
        var result = new ConcurrentDictionary<int, byte[]>();
        if (items.Count == 0) return new Dictionary<int, byte[]>();
        var group = ComicService.ImgGroup(_source);
        var queue = new ConcurrentQueue<(int Index, string Url)>(items);
        Exception? fatal = null;
        var gate = new object();
        var workers = Math.Min(ImgWorkers, items.Count);
        var threads = new List<Thread>(workers);
        for (var worker = 0; worker < workers; worker++)
        {
            var thread = new Thread(() =>
            {
                while (true)
                {
                    lock (gate)
                    {
                        if (fatal is not null) return;
                    }
                    if (!queue.TryDequeue(out var item)) return;
                    try
                    {
                        var data = DownloadImage(item.Url, group);
                        if ((data is null || data.Length == 0) && useFallback &&
                            fallback.TryGetValue(FileNameOf(item.Url), out var alternate))
                        {
                            data = DownloadImage(alternate, ComicService.ImgGroup(_source));
                        }
                        if (data is not null && data.Length > 1000) result[item.Index] = data;
                    }
                    catch (Exception ex) when (ex is DownloadCancelledException or CopyBlockedException)
                    {
                        lock (gate)
                        {
                            fatal ??= ex;
                        }
                        return;
                    }
                }
            })
            {
                IsBackground = true,
            };
            threads.Add(thread);
            thread.Start();
        }
        foreach (var thread in threads) thread.Join();
        if (fatal is not null) ExceptionDispatchInfo.Capture(fatal).Throw();
        return result.ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    private byte[]? DownloadImage(string url, string? group)
    {
        try
        {
            return _comic.Http.FetchImage(url, _referer, timeout: 30, group: group,
                cancellation: () =>
                {
                    CancelCheck();
                    return CancellationToken.None;
                });
        }
        catch (DownloadCancelledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void Package()
    {
        if (_mode is not ("merged" or "zip")) return;
        var ordered = new List<(string Label, string Dir)>();
        foreach (var spec in _specs)
        {
            if (_failReason.ContainsKey(spec.Key)) continue;
            if (spec.Dir.Length > 0 && Directory.Exists(spec.Dir) &&
                Directory.GetFileSystemEntries(spec.Dir).Length > 0)
            {
                ordered.Add((spec.Label, spec.Dir));
            }
        }
        if (ordered.Count != _specs.Count)
        {
            Log($"  ⚠ 有 {_specs.Count - ordered.Count} 话未产出,打包仅包含成功的 {ordered.Count} 话");
        }
        if (ordered.Count == 0)
        {
            Log("  ⚠ 无成功下载的话,未生成融合/ZIP 包");
            return;
        }
        try
        {
            if (_mode == "merged")
            {
                var allImages = new List<byte[]>();
                foreach (var (_, dir) in ordered)
                {
                    foreach (var file in SortedFiles(dir))
                    {
                        try
                        {
                            allImages.Add(File.ReadAllBytes(file));
                        }
                        catch (IOException)
                        {
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }
                    }
                }
                if (allImages.Count > 0)
                {
                    var path = Path.Combine(_bookDir,
                        Downloader.SafeFileName(_title.Length > 0 ? _title : "manga") + "_合集.pdf");
                    ComicPdfFile.Write(path, allImages);
                    _made.Add(path);
                    var pdfName = Path.GetFileName(path);
                    foreach (var entry in _metaEntries.Values) entry["pdf"] = pdfName;
                    Log($"  ✓ 融合打包完成: {pdfName}(共 {allImages.Count} 页)");
                }
            }
            else
            {
                var path = Path.Combine(_bookDir,
                    Downloader.SafeFileName(_title.Length > 0 ? _title : "manga") + ".zip");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    foreach (var (label, dir) in ordered)
                    {
                        var prefix = Downloader.SafeFileName(label);
                        foreach (var file in SortedFiles(dir))
                        {
                            archive.CreateEntryFromFile(file,
                                prefix + "/" + Path.GetFileName(file));
                        }
                    }
                }
                _made.Add(path);
                Log($"  ✓ ZIP 打包完成: {Path.GetFileName(path)}({ordered.Count} 话)");
            }
        }
        catch (Exception ex)
        {
            Log($"  ✗ 融合/ZIP 打包失败: {ComicService.FormatError(ex)}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(_rawDir)) Directory.Delete(_rawDir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private void WriteMeta()
    {
        if (_mode is not ("per_chapter" or "merged")) return;
        if (_metaEntries.Count == 0) return;
        try
        {
            var chapters = new JsonArray();
            var placed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var spec in _specs)
            {
                if (!_metaEntries.TryGetValue(spec.Key, out var entry) || placed.Contains(spec.Key))
                {
                    continue;
                }
                if (_mode == "merged" && _failReason.ContainsKey(spec.Key)) continue;
                chapters.Add(entry.DeepClone());
                placed.Add(spec.Key);
            }
            if (_mode == "per_chapter")
            {
                foreach (var key in _metaOrder)
                {
                    if (placed.Contains(key)) continue;
                    if (_metaEntries.TryGetValue(key, out var entry))
                    {
                        chapters.Add(entry.DeepClone());
                        placed.Add(key);
                    }
                }
            }
            var volumes = new JsonArray();
            if (_mode == "merged")
            {
                var acc = 0;
                var grouped = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                var order = new List<string>();
                foreach (var node in chapters)
                {
                    if (node is not JsonObject entry) continue;
                    var volume = JsonUtil.Str(entry["volume"]);
                    if (!grouped.TryGetValue(volume, out var group))
                    {
                        group = new JsonObject
                        {
                            ["volume"] = volume,
                            ["first_page"] = acc + 1,
                            ["chapters"] = new JsonArray(),
                        };
                        grouped[volume] = group;
                        order.Add(volume);
                    }
                    var pages = JsonUtil.Int(entry["pages"]);
                    ((JsonArray)group["chapters"]!).Add(new JsonObject
                    {
                        ["chapter"] = entry["chapter"]?.DeepClone(),
                        ["title"] = entry["title"]?.DeepClone(),
                        ["label"] = entry["label"]?.DeepClone(),
                        ["first_page"] = acc + 1,
                        ["last_page"] = acc + pages,
                    });
                    acc += pages;
                }
                foreach (var volume in order)
                {
                    var group = grouped[volume];
                    var groupChapters = (JsonArray)group["chapters"]!;
                    if (groupChapters.Count > 0)
                    {
                        group["last_page"] = JsonUtil.Int(
                            ((JsonObject)groupChapters[groupChapters.Count - 1]!)["last_page"]);
                    }
                }
                var meta = new JsonObject
                {
                    ["mode"] = "merged",
                    ["title"] = _title,
                    ["source"] = _source,
                    ["comic_id"] = _mangaId,
                    ["pdf"] = chapters.Count > 0 ? JsonUtil.Str(((JsonObject)chapters[0]!)["pdf"]) : "",
                    ["total_pages"] = acc,
                    ["chapters"] = chapters,
                    ["volumes"] = volumes,
                };
                foreach (var volume in order) volumes.Add(grouped[volume]);
                JsonFiles.Write(_metaPath, meta);
                Log($"  ✓ 已生成分卷元数据 meta.json({volumes.Count} 卷)");
            }
            else
            {
                var grouped = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                var order = new List<string>();
                foreach (var node in chapters)
                {
                    if (node is not JsonObject entry) continue;
                    var volume = JsonUtil.Str(entry["volume"]);
                    if (!grouped.TryGetValue(volume, out var group))
                    {
                        group = new JsonObject
                        {
                            ["volume"] = volume,
                            ["chapters"] = new JsonArray(),
                        };
                        grouped[volume] = group;
                        order.Add(volume);
                    }
                    ((JsonArray)group["chapters"]!).Add(new JsonObject
                    {
                        ["chapter"] = entry["chapter"]?.DeepClone(),
                        ["title"] = entry["title"]?.DeepClone(),
                        ["label"] = entry["label"]?.DeepClone(),
                        ["pdf"] = entry["pdf"]?.DeepClone(),
                        ["pages"] = JsonUtil.Int(entry["pages"]),
                    });
                }
                var meta = new JsonObject
                {
                    ["mode"] = "per_chapter",
                    ["title"] = _title,
                    ["source"] = _source,
                    ["comic_id"] = _mangaId,
                    ["chapters"] = chapters,
                    ["volumes"] = volumes,
                };
                foreach (var volume in order) volumes.Add(grouped[volume]);
                JsonFiles.Write(_metaPath, meta);
                Log($"  ✓ 已生成分卷元数据 meta.json({volumes.Count} 卷)");
            }
        }
        catch (Exception ex)
        {
            Log($"  ⚠ meta.json 写入失败: {ex.Message}");
        }
    }

    private void LogFailures()
    {
        var failed = _specs.Where(spec => _failReason.ContainsKey(spec.Key)).ToList();
        if (failed.Count == 0) return;
        var shown = "[" + string.Join(", ", failed.Take(10).Select(spec => spec.Index)) + "]";
        var ellipsis = failed.Count > 10 ? "…" : "";
        Log($"  ⚠ 失败 {failed.Count} 话: {shown}{ellipsis}(已自动重试 {ChPasses} 轮,可重新下载续传)");
        var reasons = string.Join("、", failed.Select(spec =>
            $"第{spec.Index}话({Truncate(_failReason[spec.Key], 28)})"));
        Log($"  ⚠ 失败原因: {reasons}");
    }

    private static JsonObject MetaEntry(
        string key, string label, string pdf, JsonObject chapter, int pages) => new()
    {
        ["cid"] = key,
        ["label"] = label,
        ["pdf"] = pdf,
        ["volume"] = JsonUtil.Trimmed(chapter["volume"]),
        ["chapter"] = JsonUtil.Trimmed(chapter["chapter"]),
        ["title"] = JsonUtil.Trimmed(chapter["title"]),
        ["pages"] = pages,
    };

    private void MarkMetaOrder(string key)
    {
        if (!_metaOrder.Contains(key)) _metaOrder.Add(key);
    }

    internal void CancelCheck()
    {
        while (true)
        {
            if (_tasks.StateOf(_state) == "cancelled")
            {
                throw new DownloadCancelledException("用户已停止任务");
            }
            if (_tasks.StateOf(_state) != "paused") return;
            _tasks.PauseWait(_state);
        }
    }

    private void SleepCancellable(double seconds)
    {
        if (seconds <= 0)
        {
            CancelCheck();
            return;
        }
        var end = Environment.TickCount64 + (long)(seconds * 1000);
        while (true)
        {
            CancelCheck();
            var remain = end - Environment.TickCount64;
            if (remain <= 0) return;
            Thread.Sleep((int)Math.Min(100, remain));
        }
    }

    private void Log(string message) => _tasks.LogCurrent(_state, message);

    private static List<string> SortedFiles(string dir)
    {
        try
        {
            return Directory.GetFiles(dir)
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToList();
        }
        catch (IOException)
        {
            return new List<string>();
        }
        catch (UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    private static string FileNameOf(string url)
    {
        var slash = url.LastIndexOf('/');
        return slash >= 0 ? url[(slash + 1)..] : url;
    }

    private static string ChapterId(JsonObject chapter)
    {
        var node = chapter["id"];
        return JsonUtil.Truthy(node) ? JsonUtil.Str(node) : "";
    }

    private static string ChapterLabel(JsonObject chapter, int index)
    {
        var volume = JsonUtil.Trimmed(chapter["volume"]);
        var chapterNumber = JsonUtil.Trimmed(chapter["chapter"]);
        var title = JsonUtil.Trimmed(chapter["title"]);
        string label;
        if (chapterNumber.Length > 0)
        {
            label = $"第{chapterNumber}话";
            if (title.Length > 0) label += $" {title}";
        }
        else if (title.Length > 0)
        {
            label = title;
        }
        else
        {
            label = $"第{index}话";
        }
        if (volume.Length > 0) label = $"第{volume}卷 {label}";
        return label;
    }

    private static string Truncate(string text, int length) =>
        text.Length > length ? text[..length] : text;
}
