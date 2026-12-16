using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Download;

/// <summary>任务历史，对齐 novel/tasklog.py（task_history.json，最多 200 条）。</summary>
public sealed class TaskLogStore
{
    private const int MaxRecords = 200;
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        IndentSize = 1,
    };

    private readonly string _path;

    public TaskLogStore(BackendPaths paths)
    {
        _path = Path.Combine(paths.DataDir, "task_history.json");
    }

    public void LogTask(
        string kind,
        string title,
        string state,
        string detail = "",
        string file = "",
        long size = 0,
        string source = "",
        JsonObject? extra = null)
    {
        var record = new JsonObject
        {
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            ["kind"] = kind,
            ["title"] = title,
            ["state"] = state,
            ["detail"] = detail,
            ["file"] = file,
            ["size"] = size,
            ["source"] = source,
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra) record[key] = value?.DeepClone();
        }

        lock (Gate)
        {
            try
            {
                var history = Load();
                history.Insert(0, record);
                while (history.Count > MaxRecords) history.RemoveAt(history.Count - 1);
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, history.ToJsonString(WriteOptions));
            }
            catch (IOException)
            {
                // 与 Python 一致：历史记录落盘失败不影响任务
            }
        }
    }

    public JsonArray List(int limit = 100)
    {
        lock (Gate)
        {
            var history = Load();
            var output = new JsonArray();
            foreach (var record in history.Take(limit))
            {
                // 历史文件被手改成含 null 项时跳过，别让列表接口 500
                if (record is null) continue;
                output.Add(record.DeepClone());
            }
            return output;
        }
    }

    public void Clear()
    {
        lock (Gate)
        {
            try
            {
                File.WriteAllText(_path, "[]");
            }
            catch (IOException)
            {
                // 忽略：与 Python 一致
            }
        }
    }

    private JsonArray Load()
    {
        try
        {
            var text = File.ReadAllText(_path);
            return JsonNode.Parse(text) as JsonArray ?? new JsonArray();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new JsonArray();
        }
    }
}