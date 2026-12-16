using System.Text.Json.Nodes;
using NovelCrawler.Backend.Download;

namespace NovelCrawler.Backend.Comic;

/// <summary>漫画任务表（订阅刷新 / 整本下载），与下载任务共享 t{n} 序号，对齐 gui_server 的 _tasks 语义。</summary>
public sealed class ComicTasks
{
    private const int LogCap = 200;
    private const double PruneAfterReadSeconds = 30;
    private const double PauseTimeoutSeconds = 3600;

    private readonly object _gate = new();
    private readonly Dictionary<string, ComicTaskState> _tasks = new(StringComparer.Ordinal);
    private readonly DownloadTasks _ids;
    private readonly ComicSubs _subs;
    private readonly ComicService _comic;
    private readonly ComicShelf _shelf;
    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;
    private readonly TaskLogStore _taskLog;
    private readonly DownloadStateStore _stateStore;

    public ComicTasks(
        DownloadTasks ids,
        ComicSubs subs,
        ComicService comic,
        ComicShelf shelf,
        BackendPaths paths,
        ConfigStore config,
        TaskLogStore taskLog,
        DownloadStateStore stateStore)
    {
        _ids = ids;
        _subs = subs;
        _comic = comic;
        _shelf = shelf;
        _paths = paths;
        _config = config;
        _taskLog = taskLog;
        _stateStore = stateStore;
    }

    private JsonObject StateRecord(ComicTaskState state) => new()
    {
        ["kind"] = state.Kind,
        ["title"] = state.Title,
        ["state"] = state.State,
        ["done"] = state.Done,
        ["total"] = state.Total,
        ["current"] = state.Current,
        ["error"] = state.Error,
        ["added"] = state.Added,
        ["updated"] = Now(),
        ["payload"] = new JsonObject
        {
            ["title"] = state.Title,
            ["source"] = state.Source,
            ["comic_id"] = state.ComicId,
            ["mode"] = state.Mode,
            ["cover"] = state.Cover,
            ["chapters"] = state.ChaptersCount,
        },
    };

    /// <summary>启动时恢复上次退出遗留的漫画下载任务为「已暂停」，点继续可找回缺话接着下。</summary>
    public int RestorePersisted()
    {
        var tasks = _stateStore.LoadAll();
        var restored = 0;
        var drop = new List<string>();
        lock (_gate)
        {
            foreach (var (tid, node) in tasks)
            {
                if (node is not JsonObject rec) continue;
                if (JsonUtil.Str(rec["kind"]) != "comic_download") continue;
                if (_tasks.ContainsKey(tid)) continue;
                var recordState = JsonUtil.Str(rec["state"]);
                if (recordState.Length > 0 && recordState is not ("running" or "downloading" or "paused"))
                {
                    drop.Add(tid);
                    continue;
                }
                if (rec["payload"] is not JsonObject payload)
                {
                    drop.Add(tid);
                    continue;
                }
                var state = new ComicTaskState
                {
                    Id = tid,
                    Kind = "comic_download",
                    Title = JsonUtil.Str(rec["title"]),
                    State = "paused",
                    Done = JsonUtil.Int(rec["done"]),
                    Total = JsonUtil.Int(rec["total"]),
                    ChaptersCount = JsonUtil.Int(payload["chapters"], JsonUtil.Int(rec["total"])),
                    Current = "上次退出时下载中断，点「继续」接着下",
                    Added = JsonUtil.Double(rec["added"]),
                    Source = JsonUtil.Str(payload["source"]),
                    ComicId = JsonUtil.Str(payload["comic_id"]),
                    Mode = JsonUtil.Str(payload["mode"]),
                    Cover = JsonUtil.Str(payload["cover"]),
                    NeedWorker = true,
                };
                if (state.Source.Length == 0) state.Source = "mangadex";
                if (state.Mode.Length == 0) state.Mode = "per_chapter";
                if (state.Added <= 0) state.Added = Now();
                _tasks[tid] = state;
                _ids.EnsureSeqFor(tid);
                UpdateShelfState(state, new JsonObject
                {
                    ["dl_state"] = "paused",
                    ["dl_done"] = state.Done,
                    ["dl_total"] = state.Total,
                    ["dl_error"] = "上次退出时下载中断，可继续下载补齐",
                    ["have"] = state.Done,
                });
                restored++;
            }
        }
        foreach (var tid in drop) _stateStore.Remove(tid);
        return restored;
    }

    public string StartRefresh(string url, string subName)
    {
        Prune();
        var tid = _ids.NextId();
        var now = Now();
        var state = new ComicTaskState
        {
            Id = tid,
            Kind = "comic_refresh",
            Title = "漫画订阅刷新 · " + subName,
            Total = 3,
            Current = "拉取订阅内容…",
            Added = now,
            Started = now,
            HasStarted = true,
        };
        lock (_gate) _tasks[tid] = state;
        _ = Task.Run(() => RunRefresh(state, url));
        return tid;
    }

    public string StartDownload(
        string title,
        List<JsonObject> chapters,
        int chaptersCount,
        string source,
        string comicId,
        string mode,
        string cover = "")
    {
        Prune();
        var tid = _ids.NextId();
        var state = new ComicTaskState
        {
            Id = tid,
            Kind = "comic_download",
            Title = title,
            ChaptersCount = chaptersCount,
            Source = source,
            ComicId = comicId,
            Mode = mode,
            Cover = cover,
            Done = 0,
            Total = chaptersCount,
            Current = "已加入下载队列…",
            Added = Now(),
        };
        var stale = new List<string>();
        var oldWorkers = new List<Task>();
        lock (_gate)
        {
            // 同一部漫画若还挂着旧任务（暂停/恢复/仍在运行）先中止，避免重复下载互相覆盖
            foreach (var old in _tasks.Values
                         .Where(item => item.Kind == "comic_download" &&
                                        item.Source == source && item.ComicId == comicId &&
                                        (item.State is "running" or "downloading" or "paused" || item.NeedWorker))
                         .ToList())
            {
                old.Obsolete = true;
                old.NeedWorker = false;
                if (old.Worker is { IsCompleted: false }) oldWorkers.Add(old.Worker);
                if (old.State is "running" or "downloading" or "paused") old.State = "cancelled";
                _tasks.Remove(old.Id);
                stale.Add(old.Id);
            }
            _tasks[tid] = state;
        }
        foreach (var oldId in stale) _stateStore.Remove(oldId);
        WaitWorkers(oldWorkers, TimeSpan.FromSeconds(4));
        _stateStore.Upsert(tid, StateRecord(state));
        // 先落书架与下载状态：任务中途失败/崩溃也能在漫画收藏里找到并继续下载
        try
        {
            _shelf.Add(title, source, comicId, cover);
            _shelf.UpdateFields(source, comicId, new JsonObject
            {
                ["dl_state"] = "downloading",
                ["dl_total"] = chaptersCount,
                ["dl_done"] = 0,
                ["dl_failed"] = 0,
                ["dl_mode"] = mode,
                ["dl_updated"] = Now(),
                ["dl_error"] = "",
            });
        }
        catch (Exception)
        {
            // 书架状态写入失败不影响下载
        }
        var quality = JsonUtil.Str(_config.LoadSettings()["pdf_quality"]).Trim();
        if (quality.Length == 0) quality = "hq";
        var worker = Task.Run(() => RunDownload(state, chapters, quality));
        lock (_gate)
        {
            state.Worker = worker;
        }
        return tid;
    }

    private static void WaitWorkers(List<Task> workers, TimeSpan budget)
    {
        if (workers.Count == 0) return;
        var deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        foreach (var worker in workers)
        {
            var left = deadline - Environment.TickCount64;
            if (left <= 0) break;
            try
            {
                worker.Wait((int)Math.Min(left, int.MaxValue));
            }
            catch (Exception)
            {
                // 旧任务异常不影响新任务
            }
        }
    }

    public bool IsActive(string source, string comicId)
    {
        lock (_gate)
        {
            return _tasks.Values.Any(state =>
                state.Kind == "comic_download" &&
                state.State is "running" or "downloading" or "paused" &&
                state.Source == source && state.ComicId == comicId);
        }
    }

    /// <summary>当前该漫画任务的状态（无任务返回空串）；用于书架区分下载中/已暂停。</summary>
    public string ActiveState(string source, string comicId)
    {
        lock (_gate)
        {
            var state = _tasks.Values.FirstOrDefault(item =>
                item.Kind == "comic_download" &&
                item.State is "running" or "downloading" or "paused" &&
                item.Source == source && item.ComicId == comicId);
            return state?.State ?? "";
        }
    }

    /// <summary>丢弃重启恢复的暂停任务（仅当用户改用书架/已下载「继续下载」另起任务时调用）。</summary>
    public void DropRestored(string source, string comicId)
    {
        lock (_gate)
        {
            var stale = _tasks.Values
                .Where(item => item.Kind == "comic_download" &&
                               item.NeedWorker && item.State == "paused" &&
                               item.Source == source && item.ComicId == comicId)
                .Select(item => item.Id)
                .ToList();
            foreach (var tid in stale)
            {
                _tasks.Remove(tid);
                _stateStore.Remove(tid);
            }
        }
    }

    private void UpdateShelfState(ComicTaskState state, JsonObject fields)
    {
        try
        {
            var entry = _shelf.Find(state.Source, state.ComicId);
            if (entry is null)
            {
                _shelf.Add(state.Title, state.Source, state.ComicId, state.Cover);
            }
            fields["dl_updated"] = Now();
            fields["dl_mode"] = state.Mode;
            _shelf.UpdateFields(state.Source, state.ComicId, fields);
        }
        catch (Exception)
        {
            // 忽略书架状态写入失败（不影响任务结果）
        }
    }

    private void UpdateShelfProgress(ComicTaskState state, int done, int total)
    {
        try
        {
            var entry = _shelf.Find(state.Source, state.ComicId);
            if (entry is null) return;
            var fields = new JsonObject
            {
                ["dl_done"] = done,
                ["dl_total"] = total,
                ["dl_updated"] = Now(),
            };
            _shelf.UpdateFields(state.Source, state.ComicId, fields);
        }
        catch (Exception)
        {
            // 忽略书架进度写入失败
        }
    }

    public ComicTaskState? Find(string tid)
    {
        lock (_gate)
        {
            return _tasks.TryGetValue(tid, out var state) ? state : null;
        }
    }

    public JsonObject? Status(string tid)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var state)) return null;
            state.LastRead = Now();
            return ToJson(state);
        }
    }

    public List<JsonObject> PanelItems()
    {
        lock (_gate)
        {
            return _tasks.Values.Select(ToJson).ToList();
        }
    }

    /// <summary>活跃任务数（running/downloading/paused），kinds 只含非零项。</summary>
    public (int Count, JsonObject Kinds) CountActive()
    {
        lock (_gate)
        {
            var active = _tasks.Values
                .Where(state => state.State is "running" or "downloading" or "paused")
                .ToList();
            var kinds = new JsonObject();
            foreach (var group in active.GroupBy(state => state.Kind, StringComparer.Ordinal))
            {
                kinds[group.Key] = group.Count();
            }
            return (active.Count, kinds);
        }
    }

    public (int Status, JsonObject Body) Control(string tid, string action)
    {
        ComicTaskState? resumeState = null;
        string? staleRemove = null;
        (int Status, JsonObject Body) result;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var state))
            {
                return (404, new JsonObject { ["error"] = "任务不存在或已结束" });
            }
            if (action == "stop")
            {
                var wasRestored = state.NeedWorker;
                state.NeedWorker = false;
                if (wasRestored)
                {
                    // 重启恢复的暂停任务没有工作线程：直接移除并清持久化
                    state.State = "cancelled";
                    state.Current = "已取消";
                    _tasks.Remove(tid);
                    staleRemove = tid;
                }
                else
                {
                    state.State = "cancelled";
                    state.Current = "已请求停止…";
                }
                result = (200, new JsonObject { ["ok"] = true, ["state"] = "cancelled" });
            }
            else if (action == "switch_local")
            {
                return (400, new JsonObject { ["error"] = "仅服务端轮询中的 OPDS 任务可切换" });
            }
            else if (action == "pause")
            {
                if (state.Kind != "comic_download")
                {
                    return (400, new JsonObject { ["error"] = "该任务不支持暂停" });
                }
                if (state.State is "running" or "downloading")
                {
                    state.State = "paused";
                    state.Current = "已暂停(可继续)";
                    _stateStore.Patch(tid, new JsonObject
                    {
                        ["state"] = "paused",
                        ["current"] = state.Current,
                        ["done"] = state.Done,
                        ["total"] = state.Total,
                        ["updated"] = Now(),
                    });
                    UpdateShelfState(state, new JsonObject
                    {
                        ["dl_state"] = "paused",
                        ["dl_done"] = state.Done,
                        ["dl_total"] = state.Total,
                        ["dl_error"] = "下载已暂停，可继续下载补齐",
                        ["have"] = state.Done,
                    });
                }
                result = (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
            }
            else if (action == "resume")
            {
                if (state.State == "paused")
                {
                    state.State = "running";
                    state.Current = "继续下载…";
                    if (state.Kind == "comic_download" && state.NeedWorker)
                    {
                        state.NeedWorker = false;
                        resumeState = state;
                    }
                    _stateStore.Patch(tid, new JsonObject
                    {
                        ["state"] = "running",
                        ["current"] = state.Current,
                        ["done"] = state.Done,
                        ["total"] = state.Total,
                        ["updated"] = Now(),
                    });
                    if (state.Kind == "comic_download")
                    {
                        UpdateShelfState(state, new JsonObject
                        {
                            ["dl_state"] = "downloading",
                            ["dl_done"] = state.Done,
                            ["dl_total"] = state.Total,
                            ["have"] = state.Done,
                        });
                    }
                }
                result = (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
            }
            else
            {
                result = (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
            }
        }
        if (staleRemove is not null)
        {
            _stateStore.Remove(staleRemove);
        }
        if (resumeState is not null)
        {
            var worker = Task.Run(() => ResumeRestored(resumeState));
            lock (_gate)
            {
                resumeState.Worker = worker;
            }
        }
        return result;
    }

    /// <summary>重启恢复的暂停任务：重新拉取目录后按已有产物/.partial.json 跳过已完成话继续补齐。</summary>
    private void ResumeRestored(ComicTaskState state)
    {
        lock (_gate)
        {
            if (state.Obsolete || state.State == "cancelled") return;
        }
        try
        {
            var hits = _comic.Chapters(state.ComicId, state.Source);
            var chapters = new List<JsonObject>();
            foreach (var chapter in hits)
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
            if (chapters.Count == 0) throw new ComicSourceException("该漫画暂无可下载的话");
            var quality = JsonUtil.Str(_config.LoadSettings()["pdf_quality"]).Trim();
            if (quality.Length == 0) quality = "hq";
            RunDownload(state, chapters, quality);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (state.Obsolete) return;
            }
            var full = ex.Message;
            var brief = Shorten(full.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() ?? full, 160);
            MarkDownloadError(state, brief, full);
            _stateStore.Remove(state.Id);
            UpdateShelfState(state, new JsonObject
            {
                ["dl_state"] = "error",
                ["dl_done"] = state.Done,
                ["dl_total"] = state.Total,
                ["dl_error"] = brief,
                ["have"] = state.Done,
            });
            LogCurrent(state, "✗ 恢复下载失败: " + full);
            try
            {
                _taskLog.LogTask("漫画下载", state.Title, "fail", brief);
            }
            catch (Exception)
            {
            }
        }
    }

    public void Prune()
    {
        lock (_gate)
        {
            var now = Now();
            var stale = _tasks
                .Where(pair => pair.Value.State is "done" or "partial" or "error" or "cancelled")
                .Where(pair => now - (pair.Value.LastRead ?? 0) > PruneAfterReadSeconds)
                .Select(pair => pair.Key)
                .ToList();
            foreach (var tid in stale) _tasks.Remove(tid);
        }
    }

    internal string StateOf(ComicTaskState state)
    {
        lock (_gate) return state.State;
    }

    internal void Log(ComicTaskState state, string message)
    {
        lock (_gate)
        {
            state.Logs.Add(message);
            if (state.Logs.Count > LogCap) state.Logs.RemoveRange(0, state.Logs.Count - LogCap);
        }
    }

    /// <summary>下载流水线的 log()：追加日志并把 current 同步为最新一条（对齐 _run_comic_download）。</summary>
    internal void LogCurrent(ComicTaskState state, string message)
    {
        lock (_gate)
        {
            state.Logs.Add(message);
            if (state.Logs.Count > LogCap) state.Logs.RemoveRange(0, state.Logs.Count - LogCap);
            state.Current = message;
        }
    }

    internal void PauseWait(ComicTaskState state)
    {
        var waited = 0.0;
        while (true)
        {
            lock (_gate)
            {
                if (state.State != "paused") break;
            }
            Thread.Sleep(500);
            waited += 0.5;
            if (waited >= PauseTimeoutSeconds) break;
        }
        lock (_gate)
        {
            if (state.State == "cancelled") throw new DownloadCancelledException("用户已停止任务");
            if (state.State == "paused")
            {
                state.State = "cancelled";
                state.Current = "暂停超过 1 小时,已自动停止";
                throw new DownloadCancelledException("暂停超时,任务已自动停止");
            }
        }
    }

    internal void MarkDone(ComicTaskState state, string outPath)
    {
        lock (_gate)
        {
            state.State = "done";
            state.OutPath = outPath;
        }
    }

    internal void MarkError(ComicTaskState state, string error)
    {
        lock (_gate)
        {
            state.State = "error";
            state.Error = error;
        }
    }

    internal void Progress(ComicTaskState state, int done, int total, string current, bool? lastErr = null)
    {
        lock (_gate)
        {
            state.Done = done;
            state.Total = total;
            state.Current = current;
            if (lastErr is not null) state.LastErr = lastErr;
        }
    }

    internal void ProgressDownload(ComicTaskState state, int done, int total, string label)
    {
        lock (_gate)
        {
            if (state.Obsolete) return;
            state.Done = done;
            state.Total = total;
            var shown = label.Length > 24 ? label[..24] : label;
            state.Current = $"第 {done}/{total} 话 {shown}";
            if (done >= total)
            {
                state.Done = total;
                state.Indeterminate = false;
            }
            var current = state.Current;
            var now = Now();
            var persist = now - state.LastPersist >= 0.8;
            if (persist) state.LastPersist = now;
            UpdateShelfProgress(state, done, total);
            if (!persist) return;
            // 与 pause/stop 同一把锁：暂停/取消后不再把进度状态盖回 downloading
            if (state.State is not ("running" or "downloading")) return;
            try
            {
                _stateStore.Patch(state.Id, new JsonObject
                {
                    ["state"] = "downloading",
                    ["done"] = done,
                    ["total"] = total,
                    ["current"] = current,
                    ["updated"] = Now(),
                });
            }
            catch (Exception)
            {
                // 进度落盘失败不影响下载
            }
        }
    }

    internal void MarkDownloadDone(ComicTaskState state, int done, int total, string outPath)
    {
        lock (_gate)
        {
            state.State = "done";
            state.Done = done;
            state.Total = total;
            state.OutPath = outPath;
            state.Indeterminate = false;
        }
    }

    internal void MarkDownloadPartial(ComicTaskState state, string error, int done, int total, string outPath)
    {
        lock (_gate)
        {
            state.Error = error;
            state.State = "partial";
            state.Indeterminate = false;
            state.Total = total;
            state.Done = done;
            state.OutPath = outPath;
        }
    }

    internal void MarkDownloadError(ComicTaskState state, string brief, string full)
    {
        lock (_gate)
        {
            state.Error = brief;
            state.ErrorFull = full;
            state.State = "error";
            state.Indeterminate = false;
        }
    }

    internal void MarkCancelled(ComicTaskState state)
    {
        lock (_gate)
        {
            state.State = "cancelled";
        }
    }

    private void RunRefresh(ComicTaskState state, string url)
    {
        try
        {
            var res = _subs.Refresh(url, _comic.Http);
            lock (_gate)
            {
                if (state.State == "cancelled")
                {
                    state.Logs.Add("⏹ 已停止");
                    return;
                }
                state.Done = 3;
                state.Current = "同步完成";
                if (!JsonUtil.Truthy(res["ok"]))
                {
                    state.State = "error";
                    state.Error = JsonUtil.Str(res["error"]) is { Length: > 0 } error ? error : "同步失败";
                    state.Logs.Add("✗ " + state.Error);
                }
                else
                {
                    state.State = "done";
                    if (JsonUtil.Truthy(res["pending"]))
                    {
                        state.Logs.Add(
                            $"扫描完成: {JsonUtil.Int(res["count"])} 个可修正,{JsonUtil.Int(res["unmatched"])} 个未收录,等待勾选应用");
                    }
                    else
                    {
                        state.Logs.Add($"同步完成: {JsonUtil.Int(res["count"])} 个规则");
                    }
                }
            }
            if (JsonUtil.Truthy(res["ok"]) && res.ContainsKey("errors")) _comic.InvalidateCimocCache();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (state.State == "cancelled")
                {
                    state.Logs.Add("⏹ 已停止");
                    return;
                }
                state.State = "error";
                state.Error = ex.Message;
                state.Logs.Add("✗ " + ex.Message);
            }
        }
    }

    private void RunDownload(ComicTaskState state, List<JsonObject> chapters, string quality)
    {
        lock (_gate)
        {
            // 排队期间已被同漫画的新任务替换：不再碰产物与书架
            if (state.Obsolete) return;
        }
        var srcName = state.Source != "copymanga" ? "MangaDex" : "拷贝漫画";
        try
        {
            var downloader = new ComicDownloader(_comic, this, state, _paths.ComicOutDir,
                state.Title, chapters, state.Source, state.ComicId, state.Mode, quality);
            var made = downloader.Run();
            var stats = downloader.Stats();
            var bookDir = Path.Combine(_paths.ComicOutDir, Downloader.SafeFileName(state.Title));
            var cancelled = false;
            int cancelledDone = 0;
            int cancelledTotal = 0;
            lock (_gate)
            {
                if (state.Obsolete)
                {
                    _stateStore.Remove(state.Id);
                    return;
                }
                if (state.State == "cancelled")
                {
                    cancelled = true;
                    cancelledDone = stats.Done;
                    cancelledTotal = stats.Total > 0 ? stats.Total : state.ChaptersCount;
                }
            }
            if (cancelled)
            {
                // 用户停止时下载刚好跑完：按取消收尾，别把书架留在 downloading
                _stateStore.Remove(state.Id);
                state.Error = "下载已中断,可继续下载补齐";
                UpdateShelfState(state, new JsonObject
                {
                    ["dl_state"] = "cancelled",
                    ["dl_done"] = cancelledDone,
                    ["dl_total"] = cancelledTotal,
                    ["dl_error"] = "下载已取消,可继续下载补齐",
                    ["have"] = cancelledDone,
                });
                LogCurrent(state, "已取消,可在漫画收藏/已下载里继续下载");
                return;
            }
            if (made.Count == 0 && stats.Done == 0)
            {
                MarkDownloadError(state, "全部话下载失败,未生成 PDF", "");
                _stateStore.Remove(state.Id);
                UpdateShelfState(state, new JsonObject
                {
                    ["dl_state"] = "error",
                    ["dl_done"] = stats.Done,
                    ["dl_total"] = stats.Total,
                    ["dl_failed"] = stats.Failed.Count,
                    ["dl_error"] = "全部话下载失败,未生成 PDF",
                    ["have"] = stats.Done,
                });
                LogCurrent(state, "✗ 全部话下载失败,未生成 PDF,可在漫画收藏/已下载里继续下载");
                _taskLog.LogTask("漫画下载", state.Title, "fail", "全部话下载失败,未生成 PDF");
                return;
            }
            if (stats.Failed.Count > 0)
            {
                var brief = string.Join("、", stats.Failed.Take(5).Select(item =>
                    $"第{JsonUtil.Int(item["idx"])}话({Shorten(JsonUtil.Str(item["reason"]), 24)})"));
                var more = stats.Failed.Count <= 5 ? "" : $" 等 {stats.Failed.Count} 话";
                var error = $"完成 {stats.Done}/{stats.Total} 话,缺失{brief}{more};"
                            + "产物已生成,重跑可断点续传补齐";
                var dir = bookDir;
                MarkDownloadPartial(state, error, stats.Done, stats.Total, dir);
                _stateStore.Remove(state.Id);
                LogCurrent(state, "⚠ " + error);
                var failedItems = new JsonArray();
                foreach (var item in stats.Failed.Take(30)) failedItems.Add(item.DeepClone());
                var checkedBefore = 0;
                try
                {
                    var existing = _shelf.Find(state.Source, state.ComicId);
                    if (existing is not null) checkedBefore = JsonUtil.Int(existing["checked_chapters"], 0);
                }
                catch (Exception)
                {
                    // 读取旧值失败按 0 处理
                }
                UpdateShelfState(state, new JsonObject
                {
                    ["dl_state"] = "partial",
                    ["dl_done"] = stats.Done,
                    ["dl_total"] = stats.Total,
                    ["dl_failed"] = stats.Failed.Count,
                    ["dl_failed_items"] = failedItems,
                    ["dl_error"] = brief,
                    ["dl_out_dir"] = dir,
                    ["have"] = stats.Done,
                    ["checked_chapters"] = Math.Max(checkedBefore, stats.Total),
                });
                long size = 0;
                foreach (var file in made)
                {
                    try
                    {
                        size += new FileInfo(file).Length;
                    }
                    catch (IOException)
                    {
                    }
                }
                _taskLog.LogTask("漫画下载", state.Title, "warn", error,
                    file: Path.GetFileName(dir), size: size, source: srcName,
                    extra: new JsonObject { ["task_id"] = state.Id });
                return;
            }
            // 续传时已完成的话不会重新产出文件：_made 为空但 Done==Total 视为已完成
            var outDir = made.Count > 0 ? Path.GetDirectoryName(made[0]) ?? bookDir : bookDir;
            long totalSize = 0;
            foreach (var file in made)
            {
                try
                {
                    totalSize += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                }
            }
            MarkDownloadDone(state, chapters.Count, chapters.Count, outDir);
            _stateStore.Remove(state.Id);
            LogCurrent(state, made.Count > 0
                ? $"✓ 漫画下载完成: {made.Count} 个 PDF → {outDir}"
                : $"✓ 漫画下载完成: {stats.Done} 话均已完成(续传无需重复下载) → {outDir}");
            _taskLog.LogTask("漫画下载", state.Title, "ok",
                made.Count > 0 ? $"{made.Count} 个 PDF" : $"{stats.Done} 话已完成", 
                file: Path.GetFileName(outDir), size: totalSize, source: srcName,
                extra: new JsonObject { ["task_id"] = state.Id });
            try
            {
                var shelfSource = state.Source.Length > 0 ? state.Source : "mangadex";
                _shelf.Add(state.Title, shelfSource, state.ComicId, state.Cover);
                var existing = _shelf.Find(shelfSource, state.ComicId);
                var checkedBefore = existing is null ? 0 : JsonUtil.Int(existing["checked_chapters"], 0);
                UpdateShelfState(state, new JsonObject
                {
                    ["dl_state"] = "done",
                    ["dl_done"] = stats.Done > 0 ? stats.Done : chapters.Count,
                    ["dl_total"] = stats.Total > 0 ? stats.Total : chapters.Count,
                    ["dl_failed"] = 0,
                    ["dl_failed_items"] = new JsonArray(),
                    ["dl_error"] = "",
                    ["dl_out_dir"] = outDir,
                    ["have"] = stats.Done > 0 ? stats.Done : chapters.Count,
                    ["checked_chapters"] = Math.Max(checkedBefore, stats.Total > 0 ? stats.Total : chapters.Count),
                });
            }
            catch (Exception)
            {
            }
        }
        catch (DownloadCancelledException)
        {
            int doneNow;
            int totalNow;
            lock (_gate)
            {
                state.State = "cancelled";
                doneNow = state.Done;
                totalNow = state.Total > 0 ? state.Total : state.ChaptersCount;
            }
            _stateStore.Remove(state.Id);
            if (state.Obsolete) return;
            UpdateShelfState(state, new JsonObject
            {
                ["dl_state"] = "cancelled",
                ["dl_done"] = doneNow,
                ["dl_total"] = totalNow,
                ["dl_error"] = "下载已中断,可继续下载补齐",
                ["have"] = doneNow,
            });
            LogCurrent(state, "已取消,可在漫画收藏/已下载里继续下载");
        }
        catch (Exception ex)
        {
            var full = ex.Message;
            var trimmed = full.Trim();
            var firstLine = trimmed.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var brief = firstLine.Length > 0
                ? Shorten(firstLine[0], 160)
                : ComicService.PyErrorName(ex);
            MarkDownloadError(state, brief, full);
            _stateStore.Remove(state.Id);
            if (state.Obsolete) return;
            int doneNow;
            int totalNow;
            lock (_gate)
            {
                doneNow = state.Done;
                totalNow = state.Total > 0 ? state.Total : state.ChaptersCount;
            }
            UpdateShelfState(state, new JsonObject
            {
                ["dl_state"] = "error",
                ["dl_done"] = doneNow,
                ["dl_total"] = totalNow,
                ["dl_error"] = brief,
                ["have"] = doneNow,
            });
            LogCurrent(state, "✗ 漫画下载失败: " + full);
            _taskLog.LogTask("漫画下载", state.Title, "fail", brief);
        }
    }

    private static string Shorten(string text, int length) =>
        text.Length > length ? text[..length] : text;

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static JsonObject ToJson(ComicTaskState state)
    {
        var logs = new JsonArray();
        foreach (var line in state.Logs) logs.Add(line);
        var body = new JsonObject
        {
            ["id"] = state.Id,
            ["kind"] = state.Kind,
            ["title"] = state.Title,
        };
        if (state.Kind == "comic_download")
        {
            body["chapters"] = state.ChaptersCount;
            body["source"] = state.Source;
            body["comic_id"] = state.ComicId;
            body["mode"] = state.Mode;
        }
        body["state"] = state.State;
        body["done"] = state.Done;
        body["total"] = state.Total;
        body["current"] = state.Current;
        body["logs"] = logs;
        body["error"] = state.Error;
        if (state.ErrorFull.Length > 0) body["error_full"] = state.ErrorFull;
        body["out_path"] = state.OutPath;
        body["added"] = state.Added;
        if (state.HasStarted) body["started"] = state.Started;
        if (state.Indeterminate is not null) body["indeterminate"] = state.Indeterminate;
        if (state.LastErr is not null) body["last_err"] = state.LastErr;
        if (state.LastRead is not null) body["_last_read"] = state.LastRead.Value;
        return body;
    }
}

/// <summary>漫画任务状态；下载流水线通过 ComicTasks 的 internal 方法读写，锁由任务表持有。</summary>
public sealed class ComicTaskState
{
    public string Id = "";
    public string Kind = "";
    public string Title = "";
    public int ChaptersCount;
    public string Source = "";
    public string ComicId = "";
    public string Mode = "";
    public string Cover = "";
    public string State = "running";
    public int Done;
    public int Total;
    public string Current = "";
    public List<string> Logs = new();
    public string Error = "";
    public string ErrorFull = "";
    public string OutPath = "";
    public double Added;
    public double Started;
    public bool HasStarted;
    public bool? Indeterminate;
    public bool? LastErr;
    public double? LastRead;
    public bool NeedWorker;
    public bool Obsolete;
    public Task? Worker;
    public double LastPersist;
}