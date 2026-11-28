using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Search;

namespace NovelCrawler.Backend;

public sealed class ApiRouter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const double TocTtlSeconds = 600;

    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;
    private readonly ShelfStore _shelf;
    private readonly ReadingProgressStore _progress;
    private readonly NotesStore _notes;
    private readonly SearchService _search;
    private readonly SearchTasks _searchTasks;
    private readonly BookFiles _files;
    private readonly CoverStore _covers;
    private readonly BookDetailService _bookDetail;
    private readonly Downloader _downloader;
    private readonly DownloadTasks _downloadTasks;
    private readonly Converter _converter;
    private readonly TaskLogStore _taskLog;
    private readonly Dictionary<string, (double Time, JsonObject Info)> _tocCache = new(StringComparer.Ordinal);
    private readonly object _tocGate = new();
    private readonly bool _loopbackOnly;

    public ApiRouter(BackendPaths paths, bool loopbackOnly = true)
    {
        _paths = paths;
        _loopbackOnly = loopbackOnly;
        _config = new ConfigStore(paths);
        _shelf = new ShelfStore(paths);
        _progress = new ReadingProgressStore(paths);
        _notes = new NotesStore(paths);
        var fetcher = new HttpFetcher();
        _search = new SearchService(_config, fetcher);
        _searchTasks = new SearchTasks(_search);
        _files = new BookFiles(paths, _config);
        _covers = new CoverStore(paths, _files);
        _bookDetail = new BookDetailService(_config, fetcher);
        _downloader = new Downloader(_config, _files, _covers, fetcher);
        _taskLog = new TaskLogStore(paths);
        _downloadTasks = new DownloadTasks(_downloader, _shelf, _taskLog);
        _converter = new Converter(_files, _covers);
    }

    public async Task<bool> HandleAsync(HttpContext context)
    {
        if (_loopbackOnly && !IsLoopback(context.Connection.RemoteIpAddress))
        {
            return false;
        }

        var method = context.Request.Method.ToUpperInvariant();
        var path = context.Request.Path.Value ?? "";
        try
        {
            var handled = path switch
            {
                "/api/ping" when method == "GET" => await Ping(context),
                "/api/settings" when method == "GET" => await Settings(context),
                "/api/settings" when method == "POST" => await SaveSettingsAsync(context),
                "/api/sources" when method == "GET" => await Sources(context),
                "/api/sources" when method == "POST" => await AddSourceAsync(context),
                "/api/sources" when method == "PUT" => await UpdateSourceAsync(context),
                "/api/sources" when method == "DELETE" => await DeleteSource(context),
                "/api/source_toggle" when method == "POST" => await ToggleSourceAsync(context),
                "/api/source_rule" when method == "GET" => await SourceRule(context),
                "/api/search" when method == "GET" => await SearchAsync(context),
                "/api/search_async" when method == "GET" => await SearchStartAsync(context),
                "/api/search_progress" when method == "GET" => await SearchProgressAsync(context),
                "/api/search_pause" when method == "GET" => await SearchPauseAsync(context),
                "/api/search_result" when method == "GET" => await SearchResultAsync(context),
                "/api/shelf" when method == "GET" => await ShelfList(context),
                "/api/shelf" when method == "POST" => await AddShelfAsync(context),
                "/api/shelf" when method == "DELETE" => await DeleteShelf(context),
                "/api/shelf/update" when method == "POST" => await UpdateShelfAsync(context),
                "/api/shelf_import" when method == "POST" => await ImportShelfAsync(context),
                "/api/shelf_backup" when method == "GET" => await ShelfBackup(context),
                "/api/reading_progress" when method == "GET" => await GetProgress(context),
                "/api/reading_progress" when method == "POST" => await SaveProgressAsync(context),
                "/api/notes" when method == "GET" => await GetNotes(context),
                "/api/notes" when method == "POST" => await PostNotesAsync(context),
                "/api/book" when method == "GET" => await BookAsync(context),
                "/api/online_read" when method == "GET" => await OnlineReadAsync(context),
                "/api/download" when method == "POST" => await DownloadAsync(context),
                "/api/status" when method == "GET" => await StatusAsync(context),
                "/api/tasks_active" when method == "GET" => await TasksActiveAsync(context),
                "/api/tasks_all" when method == "GET" => await TasksAllAsync(context),
                "/api/task_control" when method == "POST" => await TaskControlAsync(context),
                "/api/task_history" when method == "GET" => await TaskHistoryAsync(context),
                "/api/task_history" when method == "DELETE" => await TaskHistoryClearAsync(context),
                "/api/convert" when method == "POST" => await ConvertAsync(context),
                _ => false,
            };
            return handled;
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        catch (Exception)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "服务端处理请求时出错,详情见电脑端日志",
                ["code"] = "internal_error",
            });
            return true;
        }
    }

    private async Task<bool> Ping(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = 1,
            ["t"] = JsonUtil.NowSeconds(),
        });
        return true;
    }

    private async Task<bool> Settings(HttpContext context)
    {
        var sources = _config.AllSources();
        foreach (var node in sources)
        {
            if (node is not JsonObject source) continue;
            if (!source.ContainsKey("custom")) source["custom"] = false;
            source["search_ok"] = ConfigStore.IsSearchable(source);
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["sources"] = sources,
            ["settings"] = _config.LoadSettings(),
            ["data_dir"] = _paths.DataDir,
            ["default_out"] = _paths.DefaultOut,
        });
        return true;
    }

    private async Task<bool> SaveSettingsAsync(HttpContext context)
    {
        var data = await ReadBodyAsync(context);
        var current = _config.LoadSettings();

        JsonNode delay;
        var rawDelay = data.ContainsKey("delay") ? data["delay"] : current["delay"];
        if (rawDelay is JsonValue delayValue && delayValue.TryGetValue<string>(out var delayText) &&
            delayText == "auto")
        {
            delay = "auto";
        }
        else
        {
            var parsed = ToDouble(rawDelay);
            delay = parsed is { } value && double.IsFinite(value) && value >= 0 ? value : "auto";
        }

        int searchTimeout;
        var rawTimeout = data.ContainsKey("search_timeout") ? data["search_timeout"] : current["search_timeout"];
        var timeoutValue = ToDouble(rawTimeout);
        if (timeoutValue is { } timeout && double.IsFinite(timeout) && timeout >= 0)
        {
            searchTimeout = (int)timeout;
        }
        else
        {
            searchTimeout = JsonUtil.Int(current["search_timeout"], 60);
        }

        var oldLan = JsonUtil.Truthy(current["lan_access"]);
        var newLan = data.ContainsKey("lan_access") ? JsonUtil.Truthy(data["lan_access"]) : oldLan;
        var oldHttps = JsonUtil.Truthy(current["https_enabled"]);
        var newHttps = data.ContainsKey("https_enabled") ? JsonUtil.Truthy(data["https_enabled"]) : oldHttps;
        var newOnly = data.ContainsKey("https_only") ? JsonUtil.Truthy(data["https_only"]) : JsonUtil.Truthy(current["https_only"]);
        if (!newHttps) newOnly = false;

        JsonNode cleanRules;
        if (!data.ContainsKey("clean_rules") || data["clean_rules"] is null)
        {
            cleanRules = current["clean_rules"]?.DeepClone() ?? new JsonArray();
        }
        else
        {
            cleanRules = data["clean_rules"]!.DeepClone();
        }

        JsonNode TaskNum(string key, int fallback, int low, int high)
        {
            if (!data.ContainsKey(key)) return current[key]?.DeepClone() ?? fallback;
            var value = ToDouble(data[key]);
            if (value is null || !double.IsFinite(value.Value)) return current[key]?.DeepClone() ?? fallback;
            return Math.Clamp((int)value.Value, low, high);
        }

        JsonNode TaskEnum(string key, string fallback, params string[] allowed)
        {
            var value = data.ContainsKey(key) ? JsonUtil.Str(data[key]) : JsonUtil.Str(current[key] ?? fallback);
            if (!allowed.Contains(value)) value = JsonUtil.Str(current[key] ?? fallback);
            return value;
        }

        JsonNode TaskBool(string key, bool fallback)
        {
            if (data.ContainsKey(key) && data[key] is JsonValue value && value.TryGetValue<bool>(out var parsed))
            {
                return parsed;
            }
            if (!data.ContainsKey(key) && current[key] is JsonValue cur && cur.TryGetValue<bool>(out var curBool))
            {
                return curBool;
            }
            return current[key] is JsonValue curValue && curValue.TryGetValue<bool>(out var curParsed)
                ? curParsed
                : fallback;
        }

        JsonArray NormalizeCdns(JsonNode? raw, JsonNode? currentValue)
        {
            if (raw is null)
            {
                return currentValue is JsonArray existing ? (JsonArray)existing.DeepClone() : new JsonArray();
            }
            var output = new JsonArray();
            if (raw is not JsonArray list) return output;
            foreach (var item in list)
            {
                var domain = NormalizeCdn(JsonUtil.Str(item));
                if (domain.Length == 0) continue;
                if (output.Any(node => JsonUtil.Str(node) == domain)) continue;
                if (output.Count >= 8) break;
                output.Add(domain);
            }
            return output;
        }

        var pdfQuality = data.ContainsKey("pdf_quality") ? JsonUtil.Str(data["pdf_quality"]) : JsonUtil.Str(current["pdf_quality"] ?? "hq");
        if (pdfQuality is not ("original" or "hq" or "eco"))
        {
            pdfQuality = JsonUtil.Str(current["pdf_quality"] ?? "hq");
        }

        var incoming = new JsonObject
        {
            ["proxy"] = (data.ContainsKey("proxy") ? data["proxy"] : current["proxy"] ?? "")?.DeepClone(),
            ["delay"] = delay,
            ["search_timeout"] = searchTimeout,
            ["out_dir"] = (data.ContainsKey("out_dir") ? data["out_dir"] : current["out_dir"] ?? "downloads")?.DeepClone(),
            ["verify_ssl"] = data.ContainsKey("verify_ssl") ? JsonUtil.Truthy(data["verify_ssl"]) : JsonUtil.Truthy(current["verify_ssl"]),
            ["lan_access"] = newLan,
            ["https_enabled"] = newHttps,
            ["https_only"] = newOnly,
            ["clean_rules"] = cleanRules,
            ["manga_cdn_custom"] = NormalizeCdns(
                data.ContainsKey("manga_cdn_custom") ? data["manga_cdn_custom"] : null,
                current["manga_cdn_custom"]),
            ["pdf_quality"] = pdfQuality,
            ["tunnel_cmd"] = (data.ContainsKey("tunnel_cmd") ? data["tunnel_cmd"] : current["tunnel_cmd"] ?? "")?.DeepClone(),
            ["tunnel_args"] = (data.ContainsKey("tunnel_args") ? data["tunnel_args"] : current["tunnel_args"] ?? "")?.DeepClone(),
            ["tunnel_url_regex"] = (data.ContainsKey("tunnel_url_regex") ? data["tunnel_url_regex"] : current["tunnel_url_regex"] ?? "")?.DeepClone(),
            ["tunnel_autostart"] = data.ContainsKey("tunnel_autostart") ? JsonUtil.Truthy(data["tunnel_autostart"]) : JsonUtil.Truthy(current["tunnel_autostart"]),
            ["webrtc_turn_url"] = (data.ContainsKey("webrtc_turn_url") ? data["webrtc_turn_url"] : current["webrtc_turn_url"] ?? "")?.DeepClone(),
            ["webrtc_turn_user"] = (data.ContainsKey("webrtc_turn_user") ? data["webrtc_turn_user"] : current["webrtc_turn_user"] ?? "")?.DeepClone(),
            ["webrtc_turn_pass"] = (data.ContainsKey("webrtc_turn_pass") ? data["webrtc_turn_pass"] : current["webrtc_turn_pass"] ?? "")?.DeepClone(),
            ["task_fab_pos"] = TaskEnum("task_fab_pos", "br", "br", "bl", "tr", "custom"),
            ["task_fab_mode"] = TaskEnum("task_fab_mode", "always", "always", "task", "never"),
            ["task_fab_pos_x"] = TaskNum("task_fab_pos_x", 6, 0, 100),
            ["task_fab_pos_y"] = TaskNum("task_fab_pos_y", 6, 0, 100),
            ["task_fab_auto_collapse"] = TaskBool("task_fab_auto_collapse", true),
            ["task_fab_finish_hold"] = TaskNum("task_fab_finish_hold", 0, 0, 60),
            ["task_notify_success"] = TaskBool("task_notify_success", true),
            ["task_notify_fail"] = TaskBool("task_notify_fail", true),
            ["task_panel_max"] = TaskNum("task_panel_max", 50, 10, 200),
            ["task_dl_concurrency"] = TaskNum("task_dl_concurrency", 3, 1, 8),
            ["task_fab_poll_ms"] = TaskNum("task_fab_poll_ms", 3000, 1000, 10000),
        };
        _config.SaveSettings(incoming);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["restart_required"] = oldLan != newLan,
            ["https_listening"] = false,
        });
        return true;
    }

    private async Task<bool> Sources(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject { ["sources"] = _config.AllSources() });
        return true;
    }

    private async Task<bool> AddSourceAsync(HttpContext context)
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
        try
        {
            var source = _config.AddCustomSource(data);
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["source"] = source });
            return true;
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
            return true;
        }
        catch (IOException ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"保存失败: {ex.Message}" });
            return true;
        }
    }

    private async Task<bool> UpdateSourceAsync(HttpContext context)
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
        var name = JsonUtil.Trimmed(data["name"]);
        var fields = new JsonObject();
        foreach (var (key, value) in data)
        {
            if (key != "name") fields[key] = value?.DeepClone();
        }
        var updated = _config.UpdateCustomSource(name, fields);
        if (updated is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该书源" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["source"] = updated });
        return true;
    }

    private async Task<bool> DeleteSource(HttpContext context)
    {
        var name = context.Request.Query["name"].ToString().Trim();
        var ok = _config.DeleteCustomSource(name);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该书源",
        });
        return true;
    }

    private async Task<bool> ToggleSourceAsync(HttpContext context)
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
        var name = JsonUtil.Trimmed(data["name"]);
        var enabled = JsonUtil.Truthy(data["enabled"]);
        var source = _config.AllSources()
            .OfType<JsonObject>()
            .FirstOrDefault(item => JsonUtil.Str(item["name"]) == name);
        if (source is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该书源" });
            return true;
        }
        if (JsonUtil.Truthy(source["custom"])) _config.UpdateCustomSource(name, new JsonObject { ["enabled"] = enabled });
        else _config.SetSourceState(name, enabled);
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true });
        return true;
    }

    private async Task<bool> SourceRule(HttpContext context)
    {
        var name = context.Request.Query["name"].ToString().Trim();
        var source = _config.AllSources()
            .OfType<JsonObject>()
            .FirstOrDefault(item => JsonUtil.Str(item["name"]) == name);
        if (source is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该书源" });
            return true;
        }
        var rule = ConfigStore.ExportSourceRule(source);
        var text = rule.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["name"] = name,
            ["text"] = text,
        });
        return true;
    }

    private async Task<bool> ShelfList(HttpContext context)
    {
        var shelf = _shelf.Load();
        foreach (var node in shelf)
        {
            if (node is not JsonObject entry) continue;
            var (chapters, file, epub) = _shelf.LocalFile(JsonUtil.Str(entry["title"]));
            entry["local_chapters"] = chapters;
            entry["local_file"] = file;
            entry["local_epub"] = epub;
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["shelf"] = shelf,
            ["out_dir"] = _shelf.ResolveOutDir(),
        });
        return true;
    }

    private async Task<bool> DeleteShelf(HttpContext context)
    {
        var url = context.Request.Query["url"].ToString().Trim();
        var ok = _shelf.Remove(url);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该收藏",
        });
        return true;
    }

    private async Task<bool> AddShelfAsync(HttpContext context)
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
        var url = JsonUtil.Trimmed(data["url"]);
        if (title.Length == 0 || url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书名或链接" });
            return true;
        }
        var entry = _shelf.Add(title, url, JsonUtil.Str(data["source"]), JsonUtil.Str(data["cover"]));
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["entry"] = entry });
        return true;
    }

    private async Task<bool> UpdateShelfAsync(HttpContext context)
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
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        var fields = new JsonObject();
        foreach (var key in new[] { "tags", "category", "rating" })
        {
            if (data.ContainsKey(key)) fields[key] = data[key]?.DeepClone();
        }
        var entry = _shelf.Update(url, fields);
        if (entry is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "书架中未找到该书" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["entry"] = entry });
        return true;
    }

    private async Task<bool> ImportShelfAsync(HttpContext context)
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
        var raw = data["shelf"];
        if (raw is not null && !JsonUtil.Truthy(raw) && raw is not JsonArray)
        {
            raw = null;
        }
        if (raw is not null && raw is not JsonArray)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "数据格式错误" });
            return true;
        }
        try
        {
            var (added, total) = _shelf.Merge(raw as JsonArray ?? new JsonArray());
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["added"] = added, ["total"] = total });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"导入失败: {ex.Message}" });
            return true;
        }
    }

    private async Task<bool> ShelfBackup(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["shelf"] = _shelf.Backup(),
            ["exported"] = true,
        });
        return true;
    }

    private async Task<bool> GetProgress(HttpContext context)
    {
        var books = context.Request.Query["book"]
            .Where(book => !string.IsNullOrEmpty(book))
            .Select(book => book!)
            .ToList();
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["records"] = _progress.GetMany(books.Count > 0 ? books : null),
        });
        return true;
    }

    private async Task<bool> SaveProgressAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var book = JsonUtil.Trimmed(body["book"]);
        if (book.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 book" });
            return true;
        }
        var record = _progress.Save(book, body, JsonUtil.Truthy(body["legacy"]));
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["record"] = record });
        return true;
    }

    private async Task<bool> GetNotes(HttpContext context)
    {
        var key = context.Request.Query["key"].ToString().Trim();
        if (key.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 key" });
            return true;
        }
        await WriteJsonAsync(context, 200, _notes.GetBook(key));
        return true;
    }

    private async Task<bool> PostNotesAsync(HttpContext context)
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
        var key = JsonUtil.Trimmed(data["key"]);
        var action = JsonUtil.Str(data["action"]);
        if (key.Length == 0 || action.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 key/action" });
            return true;
        }
        try
        {
            switch (action)
            {
                case "bookmark_toggle":
                    await WriteJsonAsync(context, 200, _notes.ToggleBookmark(key, JsonUtil.Int(data["ch"])));
                    return true;
                case "note_add":
                    await WriteJsonAsync(context, 200, new JsonObject
                    {
                        ["notes"] = _notes.AddNote(key, JsonUtil.Int(data["ch"]), JsonUtil.Str(data["text"]), JsonUtil.Str(data["quote"])),
                    });
                    return true;
                case "note_del":
                    await WriteJsonAsync(context, 200, new JsonObject
                    {
                        ["notes"] = _notes.DeleteNote(key, JsonUtil.Str(data["id"])),
                    });
                    return true;
                default:
                    await WriteJsonAsync(context, 400, new JsonObject { ["error"] = $"未知 action: {action}" });
                    return true;
            }
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
            return true;
        }
    }

    private async Task<bool> BookAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        JsonObject? cached = null;
        lock (_tocGate)
        {
            if (_tocCache.TryGetValue(url, out var hit) && NowSeconds() - hit.Time < TocTtlSeconds)
            {
                cached = (JsonObject)hit.Info.DeepClone();
            }
        }
        if (cached is not null)
        {
            await WriteJsonAsync(context, 200, cached);
            return true;
        }
        try
        {
            var book = _bookDetail.BookFromUrl(url);
            if (book is null)
            {
                await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "无法识别该 URL 的书源" });
                return true;
            }
            List<Chapter> chapters;
            try
            {
                chapters = _downloader.FetchToc(book);
            }
            catch (Exception)
            {
                chapters = new List<Chapter>();
            }
            var toc = new JsonArray();
            foreach (var chapter in chapters)
            {
                toc.Add(new JsonObject { ["title"] = chapter.Title, ["url"] = chapter.Url });
            }
            var info = new JsonObject
            {
                ["title"] = book.Title,
                ["source"] = book.Source,
                ["url"] = book.Url,
                ["chapters"] = chapters.Count,
                ["first"] = chapters.Count > 0 ? chapters[0].Title : "",
                ["last"] = chapters.Count > 0 ? chapters[^1].Title : "",
                ["cover"] = book.Cover,
                ["desc"] = book.Desc,
                ["toc"] = toc,
            };
            lock (_tocGate)
            {
                _tocCache[url] = (NowSeconds(), (JsonObject)info.DeepClone());
                if (_tocCache.Count > 200)
                {
                    var oldest = _tocCache.MinBy(pair => pair.Value.Time).Key;
                    _tocCache.Remove(oldest);
                }
            }
            await WriteJsonAsync(context, 200, info);
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
            return true;
        }
    }

    private async Task<bool> OnlineReadAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        var rawCh = FirstQuery(context, "ch");
        var chIdx = rawCh.Length > 0 && int.TryParse(rawCh, out var parsedCh) ? parsedCh : 1;
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        try
        {
            var book = _bookDetail.BookFromUrl(url);
            if (book is null)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "无法识别该 URL 的书源" });
                return true;
            }
            var source = _downloader.FindSource(book);
            if (source is null)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "找不到书源" });
                return true;
            }
            var chapters = _downloader.FetchToc(book);
            if (chIdx < 1 || chIdx > chapters.Count)
            {
                await WriteJsonAsync(context, 400, new JsonObject { ["error"] = $"章节范围 1-{chapters.Count}" });
                return true;
            }
            var chapter = chapters[chIdx - 1];
            var charset = source.ContainsKey("charset") ? JsonUtil.Str(source["charset"]) : "utf-8";
            var text = _downloader.FetchChapter(chapter, source, charset);
            if (string.IsNullOrEmpty(text))
            {
                await WriteJsonAsync(context, 502, new JsonObject { ["error"] = "在线章节抓取失败" });
                return true;
            }
            text = HtmlBookParser.CleanText(text, _config.LoadSettings()["clean_rules"] as JsonArray);
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["title"] = chapter.Title,
                ["idx"] = chIdx,
                ["total"] = chapters.Count,
                ["text"] = text,
                ["mode"] = "online",
            });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
            return true;
        }
    }

    private async Task<bool> DownloadAsync(HttpContext context)
    {
        JsonObject payload;
        try
        {
            payload = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var url = JsonUtil.Trimmed(payload["url"]);
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        DownloadBook? book;
        try
        {
            book = _bookDetail.BookFromUrl(url);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
            return true;
        }
        if (book is null)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "无法识别该 URL 的书源" });
            return true;
        }
        var tid = _downloadTasks.Start(book, payload);
        await WriteJsonAsync(context, 200, new JsonObject { ["task_id"] = tid });
        return true;
    }

    private async Task<bool> StatusAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var body = _downloadTasks.Status(tid);
        if (body is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "task not found" });
            return true;
        }
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> TasksActiveAsync(HttpContext context)
    {
        var (count, kinds) = _downloadTasks.CountActive();
        var runningSearch = _searchTasks.RunningCount();
        if (runningSearch > 0) kinds["search"] = runningSearch;
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["count"] = count + runningSearch,
            ["kinds"] = kinds,
        });
        return true;
    }

    private async Task<bool> TasksAllAsync(HttpContext context)
    {
        var rawLimit = JsonUtil.Int(_config.LoadSettings()["task_panel_max"], 0);
        var limit = rawLimit != 0 ? rawLimit : 50;
        limit = Math.Clamp(limit, 10, 200);
        _downloadTasks.Prune();
        _searchTasks.Prune();
        var items = _downloadTasks.PanelItems();
        items.AddRange(_searchTasks.PanelItems());
        items.Sort((left, right) =>
            JsonUtil.Double(right["added"]).CompareTo(JsonUtil.Double(left["added"])));
        var tasks = new JsonArray();
        foreach (var item in items.Take(limit)) tasks.Add(item);
        await WriteJsonAsync(context, 200, new JsonObject { ["tasks"] = tasks });
        return true;
    }

    private async Task<bool> TaskControlAsync(HttpContext context)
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
        var tid = JsonUtil.Trimmed(data["id"]);
        var action = JsonUtil.Trimmed(data["action"]).ToLowerInvariant();
        if (tid.Length == 0 || action is not ("stop" or "pause" or "resume" or "switch_local"))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "参数缺失(id/action)" });
            return true;
        }
        var searchResult = _searchTasks.Control(tid, action);
        if (searchResult is { } handled)
        {
            await WriteJsonAsync(context, handled.Status, handled.Body);
            return true;
        }
        var (status, body) = _downloadTasks.Control(tid, action);
        await WriteJsonAsync(context, status, body);
        return true;
    }

    private async Task<bool> TaskHistoryAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject { ["history"] = _taskLog.List() });
        return true;
    }

    private async Task<bool> TaskHistoryClearAsync(HttpContext context)
    {
        _taskLog.Clear();
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true });
        return true;
    }

    private async Task<bool> ConvertAsync(HttpContext context)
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
        var fname = JsonUtil.Trimmed(data["file"]);
        var (status, body) = _converter.Convert(fname);
        await WriteJsonAsync(context, status, body);
        return true;
    }

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private async Task<bool> SearchAsync(HttpContext context)
    {
        var keyword = FirstQuery(context, "q").Trim();
        var srcs = SplitSources(FirstQuery(context, "src"));
        if (keyword.Length == 0)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "缺少关键词 q" });
            return true;
        }
        _searchTasks.Prune();
        _search.Configure(_config.LoadSettings());
        try
        {
            var result = await _search.SearchAllAsync(
                keyword,
                srcs.Count > 0 ? srcs : null,
                onProgress: null,
                skipNames: null,
                cancelCheck: null,
                totalTimeout: null);
            var items = new JsonArray();
            foreach (var book in result.Books)
            {
                items.Add(new JsonObject
                {
                    ["title"] = book.Title,
                    ["author"] = book.Author,
                    ["url"] = book.Url,
                    ["source"] = book.Source,
                });
            }
            var sources = new JsonArray();
            foreach (var meta in result.Sources) sources.Add(meta.DeepClone());
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["keyword"] = keyword,
                ["results"] = items,
                ["sources"] = sources,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = ex.Message });
        }
        return true;
    }

    private async Task<bool> SearchStartAsync(HttpContext context)
    {
        var keyword = FirstQuery(context, "q").Trim();
        var srcs = SplitSources(FirstQuery(context, "src"));
        if (keyword.Length == 0)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "缺少关键词 q" });
            return true;
        }
        var settings = _config.LoadSettings();
        _search.Configure(settings);
        var tid = _searchTasks.Start(keyword, srcs, settings);
        await WriteJsonAsync(context, 200, new JsonObject { ["task_id"] = tid });
        return true;
    }

    private async Task<bool> SearchProgressAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var body = _searchTasks.Progress(tid);
        if (body is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "任务不存在" });
            return true;
        }
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    private async Task<bool> SearchPauseAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var raw = FirstQuery(context, "pause").Trim().ToLowerInvariant();
        var pause = raw is "1" or "true" or "yes";
        var applied = _searchTasks.Pause(tid, pause);
        if (applied is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "任务不存在" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true, ["paused"] = applied.Value });
        return true;
    }

    private async Task<bool> SearchResultAsync(HttpContext context)
    {
        var tid = FirstQuery(context, "id").Trim();
        var (found, pending, body) = _searchTasks.TakeResult(tid);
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

    private static string FirstQuery(HttpContext context, string name)
    {
        return context.Request.Query[name].FirstOrDefault() ?? "";
    }

    private static List<string> SplitSources(string raw)
    {
        return raw.Split(',').Where(item => item.Length > 0).ToList();
    }

    private static async Task<JsonObject> ReadBodyAsync(HttpContext context)
    {
        if (context.Request.ContentLength is null or <= 0) throw new BodyException();
        using var reader = new StreamReader(context.Request.Body);
        var text = await reader.ReadToEndAsync();
        try
        {
            var node = JsonNode.Parse(text);
            return node as JsonObject ?? throw new BodyException();
        }
        catch (JsonException)
        {
            throw new BodyException();
        }
    }

    private static async Task WriteJsonAsync(HttpContext context, int status, JsonNode payload)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(payload.ToJsonString(JsonOptions), context.RequestAborted);
    }

    private static bool IsLoopback(IPAddress? address)
    {
        if (address is null) return false;
        if (IPAddress.IsLoopback(address)) return true;
        return address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4());
    }

    private static double? ToDouble(JsonNode? node)
    {
        if (node is null) return null;
        try
        {
            return node.GetValue<double>();
        }
        catch
        {
            var text = JsonUtil.Str(node);
            return double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
        }
    }

    private static string NormalizeCdn(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0) return "";
        value = System.Text.RegularExpressions.Regex.Replace(value, "^https?://", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        value = value.Split('/', 2)[0].Split('?', 2)[0].Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(value, @"^[A-Za-z0-9.\-]+(?::\d+)?$") ? value : "";
    }

    private sealed class BodyException : Exception
    {
    }
}