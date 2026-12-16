using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Download;

/// <summary>下载任务注册表，对齐 gui_server.py 的 /api/download、/api/status、任务面板与 task_control。</summary>
public sealed class DownloadTasks
{
    private const int LogCap = 300;
    private const double PruneAfterReadSeconds = 30;
    private const double PauseTimeoutSeconds = 3600;

    private readonly object _gate = new();
    private readonly Dictionary<string, DownloadTaskState> _tasks = new(StringComparer.Ordinal);
    private long _seq;
    private readonly Downloader _downloader;
    private readonly ShelfStore _shelf;
    private readonly TaskLogStore _taskLog;
    private readonly DownloadStateStore _stateStore;

    public DownloadTasks(Downloader downloader, ShelfStore shelf, TaskLogStore taskLog,
        DownloadStateStore stateStore)
    {
        _downloader = downloader;
        _shelf = shelf;
        _taskLog = taskLog;
        _stateStore = stateStore;
    }

    /// <summary>恢复任务沿用原任务号时，保证后续 NextId 不会与之冲突。</summary>
    public void EnsureSeqFor(string tid)
    {
        if (tid.Length < 2 || tid[0] != 't') return;
        if (!int.TryParse(tid[1..], out var n)) return;
        lock (_gate)
        {
            if (n > _seq) _seq = n;
        }
    }

    private static JsonObject BookPayload(DownloadBook book) => new()
    {
        ["title"] = book.Title,
        ["url"] = book.Url,
        ["source"] = book.Source,
        ["cover"] = book.Cover,
        ["desc"] = book.Desc,
    };

    private static DownloadBook BookFromPayload(JsonObject node) => new()
    {
        Title = JsonUtil.Str(node["title"]),
        Url = JsonUtil.Str(node["url"]),
        Source = JsonUtil.Str(node["source"]),
        Cover = JsonUtil.Str(node["cover"]),
        Desc = JsonUtil.Str(node["desc"]),
    };

    private JsonObject StateRecord(DownloadTaskState state) => new()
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
        ["payload"] = state.Payload?.DeepClone(),
    };

    /// <summary>启动时把上次退出遗留的进行中任务恢复为「已暂停」，点继续即可按断点续传。</summary>
    public int RestorePersisted()
    {
        var tasks = _stateStore.LoadAll();
        var restored = 0;
        var drop = new List<string>();
        var shelfUpdates = new List<(string Url, int Done, int Total)>();
        lock (_gate)
        {
            foreach (var (tid, node) in tasks)
            {
                if (node is not JsonObject rec) continue;
                if (JsonUtil.Str(rec["kind"]) != "chapter_download") continue;
                if (_tasks.ContainsKey(tid)) continue;
                var recordState = JsonUtil.Str(rec["state"]);
                if (recordState.Length > 0 && recordState is not ("running" or "downloading" or "paused"))
                {
                    drop.Add(tid);
                    continue;
                }
                if (rec["payload"] is not JsonObject payload ||
                    payload["book"] is not JsonObject bookNode ||
                    payload["opts"] is not JsonObject)
                {
                    drop.Add(tid);
                    continue;
                }
                var state = new DownloadTaskState
                {
                    Id = tid,
                    Title = JsonUtil.Str(rec["title"]),
                    State = "paused",
                    Done = JsonUtil.Int(rec["done"]),
                    Total = JsonUtil.Int(rec["total"]),
                    Current = "上次退出时下载中断，点「继续」接着下",
                    Error = "",
                    Added = JsonUtil.Double(rec["added"]),
                    Book = JsonUtil.Str(rec["title"]),
                    Url = JsonUtil.Str(bookNode["url"]),
                    Payload = (JsonObject)payload.DeepClone(),
                    NeedWorker = true,
                };
                if (state.Title.Length == 0) state.Title = state.Book;
                if (state.Added <= 0) state.Added = Now();
                _tasks[tid] = state;
                if (tid.Length > 1 && tid[0] == 't' && int.TryParse(tid[1..], out var seq) && seq > _seq)
                {
                    _seq = seq;
                }
                if (state.Url.Length > 0) shelfUpdates.Add((state.Url, state.Done, state.Total));
                restored++;
            }
        }
        foreach (var tid in drop) _stateStore.Remove(tid);
        foreach (var (url, done, total) in shelfUpdates)
        {
            try
            {
                _shelf.Update(url, new JsonObject
                {
                    ["dl_state"] = "paused",
                    ["dl_total"] = total,
                    ["dl_written"] = done,
                    ["dl_error"] = "上次退出时下载中断，可点「继续下载」接着下",
                    ["dl_updated"] = Now(),
                });
            }
            catch (Exception)
            {
                // 书架状态回填失败不影响任务恢复
            }
        }
        return restored;
    }

    /// <summary>与漫画任务共享的任务号序列（gui_server 的 _next_task_id 全局自增）。</summary>
    public string NextId()
    {
        lock (_gate)
        {
            _seq++;
            return $"t{_seq}";
        }
    }

    public string Start(DownloadBook book, JsonObject opts)
    {
        Prune();
        var tid = NextId();
        DownloadTaskState state;
        var stale = new List<string>();
        var oldWorkers = new List<Task>();
        lock (_gate)
        {
            var now = Now();
            // 同一本书若存在旧任务（暂停/恢复/仍在运行）先中止，避免重复下载互相覆盖
            foreach (var old in _tasks.Values
                         .Where(item => item.Url == book.Url &&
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
            state = new DownloadTaskState
            {
                Id = tid,
                Title = book.Title,
                Started = now,
                Added = now,
                Book = book.Title,
                Url = book.Url,
                Payload = new JsonObject
                {
                    ["book"] = BookPayload(book),
                    ["opts"] = opts.DeepClone(),
                },
            };
            _tasks[tid] = state;
        }
        foreach (var oldId in stale) _stateStore.Remove(oldId);
        // 给旧工作线程一点时间看到 cancelled 并释放文件句柄，再启动新任务
        WaitWorkers(oldWorkers, TimeSpan.FromSeconds(4));
        _stateStore.Upsert(tid, StateRecord(state));
        var worker = Task.Run(() => Run(state, book, opts));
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
                // 旧任务自身的异常不影响新任务
            }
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
        DownloadTaskState? resumeState = null;
        DownloadBook? resumeBook = null;
        JsonObject? resumeOpts = null;
        string? staleRemove = null;
        string? stopUrl = null;
        string? staleError = null;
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
                    stopUrl = state.Payload?["book"] is JsonObject bookNode
                        ? JsonUtil.Str(bookNode["url"]) : "";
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
                    if (state.Url.Length > 0)
                    {
                        try
                        {
                            _shelf.Update(state.Url, new JsonObject
                            {
                                ["dl_state"] = "paused",
                                ["dl_total"] = state.Total,
                                ["dl_written"] = state.Done,
                                ["dl_error"] = "下载已暂停，可继续下载接着下",
                                ["dl_updated"] = Now(),
                            });
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                result = (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
            }
            else if (action == "resume")
            {
                if (state.State == "paused")
                {
                    if (state.NeedWorker)
                    {
                        // 重启恢复的任务要凭持久化 payload 重建工作线程；缺字段时不能留下永远 running 的空壳
                        if (state.Payload?["book"] is JsonObject bookNode &&
                            state.Payload["opts"] is JsonObject optsNode &&
                            JsonUtil.Str(bookNode["url"]).Length > 0)
                        {
                            state.State = "running";
                            state.Current = "继续下载…";
                            state.NeedWorker = false;
                            resumeBook = BookFromPayload(bookNode);
                            resumeOpts = (JsonObject)optsNode.DeepClone();
                            resumeState = state;
                            _stateStore.Patch(tid, new JsonObject
                            {
                                ["state"] = "running",
                                ["current"] = state.Current,
                                ["done"] = state.Done,
                                ["total"] = state.Total,
                                ["updated"] = Now(),
                            });
                            MarkShelfDownloading(state);
                            result = (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
                        }
                        else
                        {
                            state.NeedWorker = false;
                            state.State = "error";
                            state.Error = "任务恢复信息缺失，请重新下载该书";
                            state.Current = state.Error;
                            _tasks.Remove(tid);
                            staleRemove = tid;
                            stopUrl = state.Url;
                            staleError = state.Error;
                            result = (409, new JsonObject { ["ok"] = false, ["error"] = state.Error });
                        }
                    }
                    else
                    {
                        state.State = "running";
                        state.Current = "继续下载…";
                        _stateStore.Patch(tid, new JsonObject
                        {
                            ["state"] = "running",
                            ["current"] = state.Current,
                            ["done"] = state.Done,
                            ["total"] = state.Total,
                            ["updated"] = Now(),
                        });
                        MarkShelfDownloading(state);
                        result = (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
                    }
                }
                else
                {
                    result = (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
                }
            }
            else
            {
                result = (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
            }
        }
        if (staleRemove is not null)
        {
            _stateStore.Remove(staleRemove);
            if (!string.IsNullOrEmpty(stopUrl))
            {
                try
                {
                    _shelf.Update(stopUrl, new JsonObject
                    {
                        ["dl_state"] = staleError is not null ? "error" : "cancelled",
                        ["dl_error"] = staleError ?? "下载已取消，可继续下载补齐",
                        ["dl_updated"] = Now(),
                    });
                }
                catch (Exception)
                {
                }
            }
        }
        if (resumeState is not null && resumeBook is not null && resumeOpts is not null)
        {
            var worker = Task.Run(() => Run(resumeState, resumeBook, resumeOpts));
            lock (_gate)
            {
                resumeState.Worker = worker;
            }
        }
        return result;
    }

    private void MarkShelfDownloading(DownloadTaskState state)
    {
        if (state.Url.Length == 0) return;
        try
        {
            _shelf.Update(state.Url, new JsonObject
            {
                ["dl_state"] = "downloading",
                ["dl_total"] = state.Total,
                ["dl_written"] = state.Done,
                ["dl_updated"] = Now(),
            });
        }
        catch (Exception)
        {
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
            foreach (var tid in stale)
            {
                _tasks.Remove(tid);
                _stateStore.Remove(tid);
            }
        }
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static JsonObject ToJson(DownloadTaskState state)
    {
        var logs = new JsonArray();
        foreach (var line in state.Logs) logs.Add(line);
        var body = new JsonObject
        {
            ["id"] = state.Id,
            ["kind"] = state.Kind,
            ["title"] = state.Title,
            ["state"] = state.State,
            ["done"] = state.Done,
            ["total"] = state.Total,
            ["current"] = state.Current,
            ["logs"] = logs,
            ["out_path"] = state.OutPath,
            ["error"] = state.Error,
            ["started"] = state.Started,
            ["added"] = state.Added,
            ["book"] = state.Book,
        };
        if (state.HasLastErr) body["last_err"] = state.LastErr;
        if (state.LastRead is not null) body["_last_read"] = state.LastRead.Value;
        return body;
    }

    private void Run(DownloadTaskState state, DownloadBook book, JsonObject opts)
    {
        void Log(string msg)
        {
            lock (_gate)
            {
                state.Logs.Add(msg);
                if (state.Logs.Count > LogCap) state.Logs.RemoveRange(0, state.Logs.Count - LogCap);
            }
        }

        void Progress(int idx, int total, string title, bool err)
        {
            lock (_gate)
            {
                state.Done = idx;
                state.Total = total;
                state.Current = title;
                state.LastErr = err;
                state.HasLastErr = true;
                var now = Now();
                if (now - state.LastPersist < 0.8) return;
                state.LastPersist = now;
                // 与 pause/resume/stop 共用同一把锁：已暂停/取消/终态后不再把状态盖回 downloading
                if (state.State is not ("running" or "downloading")) return;
                try
                {
                    _stateStore.Patch(state.Id, new JsonObject
                    {
                        ["state"] = "downloading",
                        ["done"] = idx,
                        ["total"] = total,
                        ["current"] = title,
                        ["updated"] = Now(),
                    });
                }
                catch (Exception)
                {
                    // 进度落盘失败不影响下载
                }
                try
                {
                    _shelf.Update(book.Url, new JsonObject
                    {
                        ["dl_state"] = "downloading",
                        ["dl_total"] = total,
                        ["dl_written"] = idx,
                        ["dl_error"] = "",
                        ["dl_updated"] = Now(),
                    });
                }
                catch (Exception)
                {
                    // 书架进度更新失败不影响下载
                }
            }
        }

        void CancelCheck()
        {
            string snapshot;
            lock (_gate) snapshot = state.State;
            if (snapshot == "cancelled") throw new DownloadCancelledException("用户已停止任务");
            if (snapshot == "paused") PauseWait(state);
        }

        try
        {
            lock (_gate)
            {
                // 任务在排队期间已被同书的新下载替换/取消：不再碰书架与文件
                if (state.Obsolete || state.State == "cancelled") return;
            }
            Log("▶ 开始下载任务");
            var formatRaw = JsonUtil.Str(opts["format"]);
            var fmt = (formatRaw.Length > 0 ? formatRaw : "txt").ToLowerInvariant();

            var delayRaw = JsonUtil.Str(opts["delay"]).Trim();
            var delayAuto = delayRaw.Length == 0 || delayRaw.Equals("auto", StringComparison.OrdinalIgnoreCase);
            double delay;
            if (delayAuto)
            {
                delay = 0.5;
            }
            else
            {
                var parsed = JsonUtil.Double(opts["delay"], double.NaN);
                delay = double.IsNaN(parsed) ? 1.2 : parsed;
            }
            if (!double.IsFinite(delay) || delay < 0) delay = 0.5;

            var endRaw = JsonUtil.Int(opts["end"], 0);
            var options = new DownloadOptions
            {
                OutDir = JsonUtil.Str(opts["out_dir"]) is { Length: > 0 } outDir ? outDir : "downloads",
                Start = JsonUtil.Int(opts["start"], 1),
                End = endRaw != 0 ? endRaw : null,
                Delay = delay,
                Format = fmt,
                Workers = Math.Max(1, JsonUtil.Int(opts["workers"], 1)),
                Adaptive = delayAuto,
            };

            // 开跑前先落书架条目：下载被中断/崩溃时也能在书架里找到并继续下载
            try
            {
                _shelf.Add(book.Title, book.Url, book.Source, book.Cover);
                _shelf.Update(book.Url, new JsonObject
                {
                    ["dl_state"] = "downloading",
                    ["dl_format"] = fmt,
                    ["dl_updated"] = Now(),
                    ["dl_failed"] = new JsonArray(),
                    ["dl_failed_count"] = 0,
                    ["dl_error"] = "",
                });
            }
            catch (Exception)
            {
                // 书架写入失败不影响下载
            }

            var result = _downloader.DownloadBook(book, options, Log, Progress, CancelCheck);
            var failedCount = result.Failed.Count;
            var missing = Math.Max(0, result.Total - result.Written);
            var partial = failedCount > 0 || result.Written < result.Total;
            lock (_gate)
            {
                if (state.Obsolete)
                {
                    // 已被同书新任务替换：结果交给新任务，别覆盖它的书架/任务状态
                    _stateStore.Remove(state.Id);
                    return;
                }
                if (state.State == "cancelled")
                {
                    // 用户停止时抓取刚好跑完：按取消收尾，别把书架留在 downloading
                    state.OutPath = result.OutPath;
                    state.Total = result.Total;
                    state.Done = result.Written;
                    state.Current = "已停止";
                    state.Error = "下载已取消，可继续下载补齐";
                    _stateStore.Remove(state.Id);
                    try
                    {
                        _shelf.Update(book.Url, new JsonObject
                        {
                            ["dl_state"] = "cancelled",
                            ["dl_written"] = result.Written,
                            ["dl_total"] = result.Total,
                            ["dl_error"] = "下载已取消，可继续下载补齐",
                            ["dl_updated"] = Now(),
                            ["have"] = result.Written,
                        });
                    }
                    catch (Exception)
                    {
                        // 忽略书架状态写入失败
                    }
                    Log("⏹ 用户已停止任务（抓取刚好完成）");
                    return;
                }
                state.State = partial ? "partial" : "done";
                state.OutPath = result.OutPath;
                state.Total = result.Total;
                state.Done = result.Written;
                state.Current = partial
                    ? $"完成 {result.Written}/{result.Total} 章(缺 {missing} 章)"
                    : "下载完成";
                state.Error = partial
                    ? $"完成 {result.Written}/{result.Total} 章,缺失 {missing} 章,可在书架继续下载补齐"
                    : "";
            }
            _stateStore.Remove(state.Id);
            if (partial)
            {
                Log($"⚠ 任务部分完成: {result.Written}/{result.Total} 章,缺失 {missing} 章,可在书架「继续下载」补齐");
            }
            else
            {
                Log($"任务完成 → {result.OutPath}");
            }
            var briefError = partial
                ? $"完成 {result.Written}/{result.Total} 章,缺失 {missing} 章"
                : "";
            try
            {
                var failedArray = new JsonArray();
                foreach (var idx in result.Failed.Take(300)) failedArray.Add(idx);
                var checkedBefore = 0;
                foreach (var node in _shelf.Load())
                {
                    if (node is JsonObject existing && JsonUtil.Str(existing["url"]) == book.Url)
                    {
                        checkedBefore = JsonUtil.Int(existing["checked_chapters"], 0);
                        break;
                    }
                }
                _shelf.Update(book.Url, new JsonObject
                {
                    ["dl_state"] = partial ? "partial" : "done",
                    ["dl_total"] = result.Total,
                    ["dl_written"] = result.Written,
                    ["dl_failed"] = failedArray,
                    ["dl_failed_count"] = failedCount,
                    ["dl_format"] = fmt,
                    ["dl_updated"] = Now(),
                    ["dl_error"] = briefError,
                    ["have"] = result.Written,
                    ["checked_chapters"] = Math.Max(checkedBefore, result.Total),
                });
            }
            catch (Exception)
            {
                // 书架状态写失败不影响任务结果
            }
            try
            {
                _taskLog.LogTask("章节下载", book.Title, partial ? "warn" : "ok",
                    partial ? briefError : $"共 {state.Total} 章",
                    file: Path.GetFileName(result.OutPath),
                    size: File.Exists(result.OutPath) ? new FileInfo(result.OutPath).Length : 0,
                    source: book.Source);
            }
            catch (Exception)
            {
                // 与 Python 一致：历史记录失败不影响任务结果
            }
        }
        catch (DownloadCancelledException exc)
        {
            int doneNow;
            int totalNow;
            lock (_gate)
            {
                state.State = "cancelled";
                state.Error = exc.Message;
                doneNow = state.Done;
                totalNow = state.Total;
            }
            Log($"⏹ {exc.Message}");
            _stateStore.Remove(state.Id);
            if (state.Obsolete) return;
            try
            {
                _shelf.Add(book.Title, book.Url, book.Source, book.Cover);
                _shelf.Update(book.Url, new JsonObject
                {
                    ["dl_state"] = "cancelled",
                    ["dl_written"] = doneNow,
                    ["dl_total"] = totalNow,
                    ["dl_error"] = "下载已中断,可继续下载补齐",
                    ["dl_updated"] = Now(),
                    ["have"] = doneNow,
                });
            }
            catch (Exception)
            {
                // 忽略书架状态写入失败
            }
            try
            {
                _taskLog.LogTask("章节下载", book.Title, "fail", $"已停止(下载到第 {state.Done} 章)",
                    source: book.Source);
            }
            catch (Exception)
            {
                // 忽略历史记录失败
            }
        }
        catch (Exception exc)
        {
            int doneNow;
            int totalNow;
            lock (_gate)
            {
                state.State = "error";
                state.Error = exc.Message;
                doneNow = state.Done;
                totalNow = state.Total;
            }
            Log($"任务失败: {exc.Message}");
            _stateStore.Remove(state.Id);
            if (state.Obsolete) return;
            try
            {
                _shelf.Add(book.Title, book.Url, book.Source, book.Cover);
                _shelf.Update(book.Url, new JsonObject
                {
                    ["dl_state"] = "error",
                    ["dl_written"] = doneNow,
                    ["dl_total"] = totalNow,
                    ["dl_error"] = exc.Message.Length > 200 ? exc.Message[..200] : exc.Message,
                    ["dl_updated"] = Now(),
                    ["have"] = doneNow,
                });
            }
            catch (Exception)
            {
                // 忽略书架状态写入失败
            }
            try
            {
                var detail = exc.Message.Length > 200 ? exc.Message[..200] : exc.Message;
                _taskLog.LogTask("章节下载", book.Title, "fail", detail, source: book.Source);
            }
            catch (Exception)
            {
                // 忽略历史记录失败
            }
        }
    }

    private void PauseWait(DownloadTaskState state)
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

    private sealed class DownloadTaskState
    {
        public string Id = "";
        public string Kind = "chapter_download";
        public string Title = "";
        public string State = "running";
        public int Done;
        public int Total;
        public string Current = "";
        public List<string> Logs = new();
        public string OutPath = "";
        public string Error = "";
        public double Started;
        public double Added;
        public string Book = "";
        public string Url = "";
        public JsonObject? Payload;
        public bool NeedWorker;
        public bool Obsolete;
        public Task? Worker;
        public double LastPersist;
        public bool? LastErr;
        public bool HasLastErr;
        public double? LastRead;
    }
}