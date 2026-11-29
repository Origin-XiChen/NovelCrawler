using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Comic;

/// <summary>漫画异步搜索任务（独立容器，hex12 任务号，不参与任务面板与活跃统计），对齐 gui_server 的 _comic_search_tasks。</summary>
public sealed class ComicSearchTasks
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ComicSearchTask> _tasks = new(StringComparer.Ordinal);
    private readonly ComicService _comic;

    public ComicSearchTasks(ComicService comic) => _comic = comic;

    public string Start(string keyword, List<string> srcs)
    {
        var task = new ComicSearchTask
        {
            Tid = Guid.NewGuid().ToString("N")[..12],
            Q = keyword,
            Src = srcs,
            Total = srcs.Count,
            Added = JsonUtil.NowSeconds(),
            Started = JsonUtil.NowSeconds(),
        };
        lock (_gate) _tasks[task.Tid] = task;
        _ = Task.Run(() => Run(task));
        return task.Tid;
    }

    public JsonObject? Progress(string tid)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var task)) return null;
            var sources = new JsonArray();
            foreach (var item in task.Sources) sources.Add(item.DeepClone());
            var errors = new JsonArray();
            foreach (var item in task.Errors) errors.Add(item);
            var batches = new JsonArray();
            foreach (var item in task.Batches) batches.Add(item.DeepClone());
            task.Batches.Clear();
            return new JsonObject
            {
                ["state"] = task.State,
                ["done"] = task.Done,
                ["total"] = task.Total,
                ["sources"] = sources,
                ["errors"] = errors,
                ["batches"] = batches,
            };
        }
    }

    /// <summary>Found=false → 404；Pending=true → {"pending":true}；否则 Body 为响应体（任务已被取走）。</summary>
    public (bool Found, bool Pending, JsonObject? Body) TakeResult(string tid)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var task)) return (false, false, null);
            if (task.State != "done") return (true, true, null);
            var items = new JsonArray();
            foreach (var item in task.ResultItems) items.Add(item.DeepClone());
            var errors = new JsonArray();
            foreach (var item in task.Errors) errors.Add(item);
            var body = new JsonObject
            {
                ["ok"] = true,
                ["items"] = items,
                ["errors"] = errors,
                ["keyword"] = task.Q,
            };
            _tasks.Remove(tid);
            return (true, false, body);
        }
    }

    private async Task Run(ComicSearchTask task)
    {
        try
        {
            var jobs = task.Src
                .Select(src => Task.Run(() => SearchOne(task.Q, src)))
                .ToList();
            for (var index = 0; index < jobs.Count; index++)
            {
                var (src, result, error) = await jobs[index];
                lock (_gate)
                {
                    task.Done++;
                    if (error.Length > 0)
                    {
                        task.Errors.Add($"{src}: {error}");
                        task.Sources.Add(new JsonObject { ["name"] = src, ["status"] = "error" });
                        task.Batches.Add(new JsonObject
                        {
                            ["source_key"] = src,
                            ["items"] = new JsonArray(),
                        });
                    }
                    else
                    {
                        task.Sources.Add(new JsonObject { ["name"] = src, ["status"] = "done" });
                        var items = new JsonArray();
                        foreach (var hit in result)
                        {
                            var item = HitJson(hit);
                            item["source_key"] = src;
                            items.Add(item);
                            task.ResultItems.Add((JsonObject)item.DeepClone());
                        }
                        task.Batches.Add(new JsonObject
                        {
                            ["source_key"] = src,
                            ["items"] = items,
                        });
                    }
                }
            }
            lock (_gate) task.State = "done";
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                task.State = "error";
                task.Errors.Add(ex.Message);
            }
        }
    }

    private (string Src, List<ComicSearchHit> Result, string Error) SearchOne(string keyword, string src)
    {
        try
        {
            return (src, _comic.Search(keyword, source: src), "");
        }
        catch (Exception ex)
        {
            return (src, new List<ComicSearchHit>(), $"{ComicService.PyErrorName(ex)}: {ex.Message}");
        }
    }

    private static JsonObject HitJson(ComicSearchHit hit) => new()
    {
        ["id"] = hit.Id,
        ["title"] = hit.Title,
        ["cover"] = hit.Cover,
        ["lang"] = hit.Lang,
        ["desc"] = hit.Desc,
    };

    private sealed class ComicSearchTask
    {
        public string Tid = "";
        public string Q = "";
        public List<string> Src = new();
        public string State = "running";
        public int Done;
        public int Total;
        public List<JsonObject> Sources = new();
        public List<JsonObject> Batches = new();
        public List<string> Errors = new();
        public List<JsonObject> ResultItems = new();
        public double Added;
        public double Started;
    }
}