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

    public DownloadTasks(Downloader downloader, ShelfStore shelf, TaskLogStore taskLog)
    {
        _downloader = downloader;
        _shelf = shelf;
        _taskLog = taskLog;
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
        lock (_gate)
        {
            var now = Now();
            state = new DownloadTaskState
            {
                Id = tid,
                Title = book.Title,
                Started = now,
                Added = now,
                Book = book.Title,
            };
            _tasks[tid] = state;
        }
        _ = Task.Run(() => Run(state, book, opts));
        return tid;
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
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var state))
            {
                return (404, new JsonObject { ["error"] = "任务不存在或已结束" });
            }
            if (action == "stop")
            {
                state.State = "cancelled";
                state.Current = "已请求停止…";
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
                }
            }
            else if (action == "resume")
            {
                if (state.State == "paused")
                {
                    state.State = "running";
                    state.Current = "继续下载…";
                }
            }
            return (200, new JsonObject { ["ok"] = true, ["state"] = state.State });
        }
    }

    public void Prune()
    {
        lock (_gate)
        {
            var now = Now();
            var stale = _tasks
                .Where(pair => pair.Value.State is "done" or "error" or "cancelled")
                .Where(pair => now - (pair.Value.LastRead ?? 0) > PruneAfterReadSeconds)
                .Select(pair => pair.Key)
                .ToList();
            foreach (var tid in stale) _tasks.Remove(tid);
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
            Log("▶ 开始下载任务");
            var formatRaw = JsonUtil.Str(opts["format"]);
            var fmt = (formatRaw.Length > 0 ? formatRaw : "txt").ToLowerInvariant();

            double delay;
            if (JsonUtil.Str(opts["delay"]) == "auto")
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
                Workers = JsonUtil.Int(opts["workers"], 1),
            };

            var outPath = _downloader.DownloadBook(book, options, Log, Progress, CancelCheck);
            lock (_gate)
            {
                state.State = "done";
                state.OutPath = outPath;
            }
            Log($"任务完成 → {outPath}");
            try
            {
                _taskLog.LogTask("章节下载", book.Title, "ok", $"共 {state.Total} 章",
                    file: Path.GetFileName(outPath),
                    size: File.Exists(outPath) ? new FileInfo(outPath).Length : 0,
                    source: book.Source);
            }
            catch (Exception)
            {
                // 与 Python 一致：历史记录失败不影响任务结果
            }
            try
            {
                _shelf.Add(book.Title, book.Url, book.Source, book.Cover);
            }
            catch (Exception)
            {
                // 与 Python 一致：加入书架失败不影响任务结果
            }
        }
        catch (DownloadCancelledException exc)
        {
            lock (_gate)
            {
                state.State = "cancelled";
                state.Error = exc.Message;
            }
            Log($"⏹ {exc.Message}");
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
            lock (_gate)
            {
                state.State = "error";
                state.Error = exc.Message;
            }
            Log($"任务失败: {exc.Message}");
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
        public bool? LastErr;
        public bool HasLastErr;
        public double? LastRead;
    }
}