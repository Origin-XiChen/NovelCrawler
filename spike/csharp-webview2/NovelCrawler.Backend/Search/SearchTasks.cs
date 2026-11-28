using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Search;

/// <summary>异步搜索任务表，对齐 gui_server.py 的 /api/search_async 系列处理器。</summary>
public sealed class SearchTasks
{
    private const long FailWindowSeconds = 1800;
    private const int FailMax = 3;
    private const long TaskTtlSeconds = 900;

    private readonly object _gate = new();
    private readonly Dictionary<string, SearchTaskState> _tasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<long>> _failCache = new(StringComparer.Ordinal);
    private readonly SearchService _service;

    public SearchTasks(SearchService service) => _service = service;

    public string Start(string keyword, List<string> srcs, JsonObject settings)
    {
        Prune();
        string tid;
        SearchTaskState state;
        HashSet<string> bad;
        lock (_gate)
        {
            var now = JsonUtil.NowSeconds();
            foreach (var name in _failCache.Keys.ToList())
            {
                var kept = _failCache[name].Where(ts => now - ts < FailWindowSeconds).ToList();
                _failCache[name] = kept;
            }
            bad = _failCache.Where(pair => pair.Value.Count >= FailMax)
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
            tid = Guid.NewGuid().ToString("N")[..12];
            state = new SearchTaskState
            {
                Tid = tid,
                Q = keyword,
                Src = srcs,
                Skipped = bad.Count,
                Added = now,
            };
            _tasks[tid] = state;
        }
        _ = Task.Run(() => RunAsync(state, settings, bad));
        return tid;
    }

    public JsonObject? Progress(string tid)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var state)) return null;
            var books = new JsonArray();
            foreach (var item in state.NewBooks) books.Add(item.DeepClone());
            state.NewBooks.Clear();
            var sources = new JsonArray();
            foreach (var item in state.Sources) sources.Add(item.DeepClone());
            return new JsonObject
            {
                ["state"] = state.State,
                ["done"] = state.Done,
                ["total"] = state.Total,
                ["sources"] = sources,
                ["error"] = state.Error,
                ["paused"] = state.Paused,
                ["books"] = books,
                ["skipped"] = state.Skipped,
                ["searchable"] = state.Searchable,
                ["enabled"] = state.Enabled,
                ["timed_out"] = state.TimedOut,
            };
        }
    }

    /// <summary>返回 null 表示任务不存在，否则返回写入后的 paused 值（对齐 {"ok":true,"paused":pause}）。</summary>
    public bool? Pause(string tid, bool pause)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var state)) return null;
            state.Paused = pause;
            return pause;
        }
    }

    /// <summary>取值结果：Found=false → 404；Pending=true → {"pending":true}；否则 Body 为响应体（任务已被取走）。</summary>
    public (bool Found, bool Pending, JsonObject? Body) TakeResult(string tid)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var state)) return (false, false, null);
            if (state.State != "done") return (true, true, null);
            var result = state.Result ?? new SearchResult();
            var items = new JsonArray();
            foreach (var book in result.Books)
            {
                items.Add(new JsonObject
                {
                    ["title"] = book.Title,
                    ["author"] = book.Author,
                    ["url"] = book.Url,
                    ["source"] = book.Source,
                    ["raw_title"] = book.RawTitle,
                    ["cover"] = book.Cover,
                    ["desc"] = book.Desc,
                });
            }
            var sources = new JsonArray();
            foreach (var meta in result.Sources) sources.Add(meta.DeepClone());
            var body = new JsonObject
            {
                ["keyword"] = state.Q,
                ["results"] = items,
                ["sources"] = sources,
            };
            _tasks.Remove(tid);
            return (true, false, body);
        }
    }

    public void Prune()
    {
        lock (_gate)
        {
            var now = JsonUtil.NowSeconds();
            var stale = _tasks
                .Where(pair => pair.Value.State is "done" or "error" or "paused" or "cancelled")
                .Where(pair => now - pair.Value.Added > TaskTtlSeconds)
                .Select(pair => pair.Key)
                .ToList();
            foreach (var tid in stale) _tasks.Remove(tid);
        }
    }

    private async Task RunAsync(SearchTaskState state, JsonObject settings, HashSet<string> bad)
    {
        try
        {
            var raw = JsonUtil.Double(settings["search_timeout"]);
            var budget = raw > 0 ? raw : double.PositiveInfinity;
            var result = await _service.SearchAllAsync(
                state.Q,
                state.Src.Count > 0 ? state.Src : null,
                (done, total, name, status, books) => OnProgress(state, done, total, name, status, books),
                bad.Count > 0 ? bad : null,
                () => state.Paused,
                budget,
                maxWorkers: 6);
            lock (_gate)
            {
                state.Result = result;
                state.Searchable = result.TotalSources;
                state.Enabled = result.TotalSources + result.SkippedUnsearchable;
                state.TimedOut = result.TimedOut;
                state.State = state.Paused ? "paused" : "done";
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                state.State = "error";
                state.Error = ex.Message;
            }
        }
    }

    private void OnProgress(SearchTaskState state, int done, int total, string name, string status, List<Book> books)
    {
        lock (_gate)
        {
            state.Done = done;
            state.Total = total;
            state.Sources.Add(new JsonObject { ["name"] = name, ["status"] = status });
            foreach (var book in books)
            {
                state.NewBooks.Add(new JsonObject
                {
                    ["title"] = book.Title,
                    ["author"] = book.Author,
                    ["url"] = book.Url,
                    ["source"] = book.Source,
                    ["raw_title"] = book.RawTitle,
                    ["cover"] = book.Cover,
                    ["desc"] = book.Desc,
                });
            }
            if (status == "error")
            {
                if (!_failCache.TryGetValue(name, out var timestamps))
                {
                    timestamps = new List<long>();
                    _failCache[name] = timestamps;
                }
                timestamps.Add(JsonUtil.NowSeconds());
            }
        }
    }

    private sealed class SearchTaskState
    {
        public string Tid = "";
        public string Q = "";
        public List<string> Src = new();
        public string State = "running";
        public int Done;
        public int Total;
        public List<JsonObject> Sources = new();
        public SearchResult? Result;
        public string Error = "";
        public int Skipped;
        public List<JsonObject> NewBooks = new();
        public bool Paused;
        public int Searchable;
        public int Enabled;
        public bool TimedOut;
        public long Added;
    }
}