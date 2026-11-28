using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend;

public sealed class NotesStore
{
    private static readonly object Gate = new();
    private readonly BackendPaths _paths;

    public NotesStore(BackendPaths paths) => _paths = paths;

    public JsonObject GetBook(string key)
    {
        var data = Load();
        var record = data[key] as JsonObject ?? new JsonObject();
        return new JsonObject
        {
            ["bookmarks"] = record["bookmarks"] is JsonArray marks ? marks.DeepClone() : new JsonArray(),
            ["notes"] = record["notes"] is JsonArray notes ? notes.DeepClone() : new JsonArray(),
        };
    }

    public JsonObject ToggleBookmark(string key, int ch)
    {
        lock (Gate)
        {
            var data = Load();
            var record = EnsureBook(data, key);
            var marks = record["bookmarks"] as JsonArray ?? new JsonArray();
            var existed = marks.Any(node => JsonUtil.Int(node) == ch);
            if (existed)
            {
                for (var i = marks.Count - 1; i >= 0; i--)
                {
                    if (JsonUtil.Int(marks[i]) == ch) marks.RemoveAt(i);
                }
                record["bookmarks"] = marks;
                Save(data);
                return new JsonObject { ["bookmarks"] = marks.DeepClone(), ["bookmarked"] = false };
            }
            marks.Add(ch);
            var sorted = new JsonArray(marks
                .Select(node => (Value: JsonUtil.Int(node), Node: node?.DeepClone()))
                .OrderBy(pair => pair.Value)
                .Select(pair => pair.Node)
                .ToArray());
            record["bookmarks"] = sorted;
            Save(data);
            return new JsonObject { ["bookmarks"] = sorted.DeepClone(), ["bookmarked"] = true };
        }
    }

    public JsonArray AddNote(string key, int ch, string text, string quote)
    {
        lock (Gate)
        {
            var data = Load();
            var record = EnsureBook(data, key);
            var notes = record["notes"] as JsonArray ?? new JsonArray();
            notes.Add(new JsonObject
            {
                ["id"] = NewId(),
                ["ch"] = ch,
                ["text"] = Truncate(text.Trim(), 2000),
                ["quote"] = Truncate(quote.Trim(), 500),
                ["ts"] = JsonUtil.NowSeconds(),
            });
            record["notes"] = notes;
            Save(data);
            return (JsonArray)notes.DeepClone();
        }
    }

    public JsonArray DeleteNote(string key, string id)
    {
        lock (Gate)
        {
            var data = Load();
            var record = EnsureBook(data, key);
            var notes = record["notes"] as JsonArray ?? new JsonArray();
            var rest = new JsonArray();
            foreach (var node in notes)
            {
                if (node is JsonObject note && JsonUtil.Str(note["id"]) == id) continue;
                rest.Add(node?.DeepClone());
            }
            record["notes"] = rest;
            Save(data);
            return (JsonArray)rest.DeepClone();
        }
    }

    private JsonObject Load()
    {
        try
        {
            if (!File.Exists(_paths.NotesPath)) return new JsonObject();
            var node = JsonNode.Parse(File.ReadAllText(_paths.NotesPath));
            return node as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private void Save(JsonObject data) => JsonFiles.Write(_paths.NotesPath, data, indented: true);

    private static JsonObject EnsureBook(JsonObject data, string key)
    {
        if (data[key] is JsonObject existing)
        {
            if (existing["bookmarks"] is not JsonArray) existing["bookmarks"] = new JsonArray();
            if (existing["notes"] is not JsonArray) existing["notes"] = new JsonArray();
            return existing;
        }
        var record = new JsonObject { ["bookmarks"] = new JsonArray(), ["notes"] = new JsonArray() };
        data[key] = record;
        return record;
    }

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}