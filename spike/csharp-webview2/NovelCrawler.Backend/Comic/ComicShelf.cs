using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Comic;

/// <summary>漫画收藏夹（comic_shelf.json），对齐 novel/shelf.py 的排序与去重语义。</summary>
public sealed class ComicShelf
{
    private readonly BackendPaths _paths;
    private readonly object _gate = new();

    public ComicShelf(BackendPaths paths) => _paths = paths;

    public List<JsonObject> Load()
    {
        lock (_gate)
        {
            var shelf = Read();
            return shelf
                .OrderByDescending(entry => JsonUtil.Double(entry["added"]))
                .ToList();
        }
    }

    public JsonObject Add(string title, string source, string comicId, string cover)
    {
        if (cover.StartsWith("//", StringComparison.Ordinal)) cover = "https:" + cover;
        lock (_gate)
        {
            var shelf = Read();
            foreach (var existing in shelf)
            {
                if (JsonUtil.Str(existing["source"]) == source &&
                    JsonUtil.Str(existing["comic_id"]) == comicId)
                {
                    return existing;
                }
            }
            var entry = new JsonObject
            {
                ["title"] = title,
                ["source"] = source,
                ["comic_id"] = comicId,
                ["cover"] = cover,
                ["added"] = NowSeconds(),
                ["checked_chapters"] = 0,
                ["have"] = 0,
            };
            shelf.Add(entry);
            Write(shelf);
            return entry;
        }
    }

    public bool Remove(string source, string comicId)
    {
        lock (_gate)
        {
            var shelf = Read();
            var rest = shelf
                .Where(entry => !(JsonUtil.Str(entry["source"]) == source &&
                                  JsonUtil.Str(entry["comic_id"]) == comicId))
                .ToList();
            if (rest.Count == shelf.Count) return false;
            Write(rest);
            return true;
        }
    }

    public JsonObject? UpdateEntry(string source, string comicId, int checkedChapters, int have)
    {
        return UpdateFields(source, comicId, new JsonObject
        {
            ["checked_chapters"] = checkedChapters,
            ["have"] = have,
        });
    }

    public JsonObject? Find(string source, string comicId)
    {
        lock (_gate)
        {
            foreach (var entry in Read())
            {
                if (JsonUtil.Str(entry["source"]) == source &&
                    JsonUtil.Str(entry["comic_id"]) == comicId)
                {
                    return entry;
                }
            }
            return null;
        }
    }

    public JsonObject? UpdateFields(string source, string comicId, JsonObject fields)
    {
        lock (_gate)
        {
            var shelf = Read();
            foreach (var entry in shelf)
            {
                if (JsonUtil.Str(entry["source"]) != source ||
                    JsonUtil.Str(entry["comic_id"]) != comicId)
                {
                    continue;
                }
                foreach (var (key, value) in fields)
                {
                    if (value is null)
                    {
                        entry.Remove(key);
                        continue;
                    }
                    entry[key] = value.DeepClone();
                }
                Write(shelf);
                return entry;
            }
            return null;
        }
    }

    public (int Added, int Total) Merge(JsonArray incoming)
    {
        lock (_gate)
        {
            var shelf = Read();
            var keys = new HashSet<(string, string)>(
                shelf.Select(entry => (JsonUtil.Str(entry["source"]), JsonUtil.Str(entry["comic_id"]))));
            var added = 0;
            foreach (var node in incoming)
            {
                if (node is not JsonObject source) continue;
                var comicId = JsonUtil.Str(source["comic_id"]);
                if (comicId.Length == 0) continue;
                var entry = (JsonObject)source.DeepClone();
                var key = (JsonUtil.Str(entry["source"]), comicId);
                if (keys.Contains(key)) continue;
                if (!entry.ContainsKey("added")) entry["added"] = NowSeconds();
                if (!entry.ContainsKey("title")) entry["title"] = "";
                if (!entry.ContainsKey("cover")) entry["cover"] = "";
                if (!entry.ContainsKey("checked_chapters")) entry["checked_chapters"] = 0;
                if (!entry.ContainsKey("have")) entry["have"] = 0;
                shelf.Add(entry);
                keys.Add(key);
                added++;
            }
            if (added > 0) Write(shelf);
            return (added, shelf.Count);
        }
    }

    private List<JsonObject> Read()
    {
        try
        {
            if (!File.Exists(_paths.ComicShelfPath)) return new List<JsonObject>();
            var node = JsonNode.Parse(File.ReadAllText(_paths.ComicShelfPath));
            if (node is JsonArray array) return array.OfType<JsonObject>().ToList();
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return new List<JsonObject>();
    }

    private void Write(List<JsonObject> shelf)
    {
        var array = new JsonArray();
        foreach (var entry in shelf) array.Add(entry.DeepClone());
        JsonFiles.Write(_paths.ComicShelfPath, array);
    }

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}