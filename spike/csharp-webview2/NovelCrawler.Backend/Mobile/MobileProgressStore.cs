using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Mobile;

/// <summary>手机 App 阅读进度回传（与 novel/mobile_progress.py 同语义），按设备分片落盘。</summary>
public sealed class MobileProgressStore
{
    private const int MaxPerDevice = 800;
    private readonly object _gate = new();
    private readonly BackendPaths _paths;

    public MobileProgressStore(BackendPaths paths) => _paths = paths;

    private string ProgressPath => Path.Combine(_paths.DataDir, "mobile_progress.json");

    private JsonObject Load()
    {
        return JsonFiles.ReadObject(ProgressPath);
    }

    private void Save(JsonObject data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProgressPath) ?? ".");
        JsonFiles.Write(ProgressPath, data, indented: true);
    }

    private static string TrimKey(string? value, int length)
    {
        var text = (value ?? "").Trim();
        return text.Length > length ? text[..length] : text;
    }

    private static JsonObject Normalize(JsonObject rec)
    {
        var ch = JsonUtil.Int(rec["ch"]);
        var total = JsonUtil.Int(rec["total"]);
        var scroll = Math.Clamp(JsonUtil.Double(rec["scroll"]), 0.0, 1.0);
        var kind = JsonUtil.Str(rec["kind"]);
        if (kind.Length == 0) kind = "novel";
        if (kind.Length > 16) kind = kind[..16];
        var title = JsonUtil.Str(rec["title"]);
        if (title.Length > 200) title = title[..200];
        var chapter = JsonUtil.Str(rec["chapter"]);
        if (chapter.Length > 200) chapter = chapter[..200];
        return new JsonObject
        {
            ["kind"] = kind,
            ["title"] = title,
            ["chapter"] = chapter,
            ["ch"] = Math.Max(ch, 0),
            ["total"] = Math.Max(total, 0),
            ["scroll"] = scroll,
            ["ts"] = (long)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0),
        };
    }

    public JsonObject SaveEntry(string deviceId, string bookId, JsonObject rec)
    {
        deviceId = TrimKey(deviceId, 64);
        bookId = TrimKey(bookId, 200);
        if (deviceId.Length == 0 || bookId.Length == 0) return new JsonObject();
        var entry = Normalize(rec);
        lock (_gate)
        {
            var data = Load();
            var books = data[deviceId] as JsonObject;
            if (books is null)
            {
                books = new JsonObject();
                data[deviceId] = books;
            }
            books[bookId] = entry.DeepClone();
            if (books.Count > MaxPerDevice)
            {
                var oldest = books
                    .Select(pair => (pair.Key, Ts: JsonUtil.Double(pair.Value?["ts"])))
                    .OrderBy(pair => pair.Ts)
                    .Take(books.Count - MaxPerDevice)
                    .Select(pair => pair.Key)
                    .ToList();
                foreach (var key in oldest) books.Remove(key);
            }
            Save(data);
        }
        return entry;
    }

    public JsonObject GetMany(string deviceId, IReadOnlyList<string>? bookIds = null)
    {
        var data = Load();
        var books = data[TrimKey(deviceId, 64)] as JsonObject ?? new JsonObject();
        if (bookIds is null || bookIds.Count == 0) return (JsonObject)books.DeepClone();
        var wanted = new HashSet<string>(
            bookIds.Where(book => !string.IsNullOrEmpty(book)).Select(book => TrimKey(book, 200)),
            StringComparer.Ordinal);
        var result = new JsonObject();
        foreach (var (key, value) in books)
        {
            if (wanted.Contains(key)) result[key] = value?.DeepClone();
        }
        return result;
    }

    public int DropDevice(string deviceId)
    {
        lock (_gate)
        {
            var data = Load();
            var removed = data[TrimKey(deviceId, 64)] as JsonObject;
            data.Remove(TrimKey(deviceId, 64));
            Save(data);
            return removed?.Count ?? 0;
        }
    }
}