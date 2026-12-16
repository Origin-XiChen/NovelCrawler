using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Download;

/// <summary>
/// 下载任务状态持久化（DataDir/download_tasks.json）：
/// 记录进行中/已暂停的章节下载与漫画下载任务进度及恢复参数，
/// 应用退出或崩溃重启后恢复为「已暂停」，可点「继续」从断点接着下。
/// </summary>
public sealed class DownloadStateStore
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private readonly string _path;

    public DownloadStateStore(BackendPaths paths)
    {
        _path = Path.Combine(paths.DataDir, "download_tasks.json");
    }

    public string FilePath => _path;

    private JsonObject LoadTasksUnsafe()
    {
        try
        {
            if (!File.Exists(_path)) return new JsonObject();
            if (JsonNode.Parse(File.ReadAllText(_path, Encoding.UTF8)) is JsonObject data &&
                data["tasks"] is JsonObject tasks)
            {
                return (JsonObject)tasks.DeepClone();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new JsonObject();
    }

    private void SaveTasksUnsafe(JsonObject tasks)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var body = new JsonObject
            {
                ["version"] = 1,
                ["updated"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                ["tasks"] = tasks,
            };
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, body.ToJsonString(WriteOptions), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 持久化失败不影响下载主流程
        }
    }

    /// <summary>写入/覆盖单个任务记录（深拷贝保存，调用方后续修改变量不影响已落盘内容）。</summary>
    public void Upsert(string tid, JsonObject record)
    {
        if (tid.Length == 0) return;
        lock (_gate)
        {
            var tasks = LoadTasksUnsafe();
            tasks[tid] = record.DeepClone();
            SaveTasksUnsafe(tasks);
        }
    }

    /// <summary>仅更新已存在记录的若干字段（用于进度/暂停状态刷写）。</summary>
    public void Patch(string tid, JsonObject fields)
    {
        if (tid.Length == 0) return;
        lock (_gate)
        {
            var tasks = LoadTasksUnsafe();
            if (tasks[tid] is not JsonObject existing) return;
            foreach (var (key, value) in fields)
            {
                existing[key] = value?.DeepClone();
            }
            SaveTasksUnsafe(tasks);
        }
    }

    public void Remove(string tid)
    {
        if (tid.Length == 0) return;
        lock (_gate)
        {
            var tasks = LoadTasksUnsafe();
            if (tasks.Remove(tid)) SaveTasksUnsafe(tasks);
        }
    }

    /// <summary>返回 { taskId: record } 快照。</summary>
    public JsonObject LoadAll()
    {
        lock (_gate)
        {
            return LoadTasksUnsafe();
        }
    }
}
