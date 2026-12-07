using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend;

/// <summary>
/// 阅读书签与笔记存储，对齐 novel/notes.py。
/// <para>
/// 磁盘格式（每本书一条记录）：
/// <code>
/// { "书名": { "book": "展示用书名", "mode": "file|online|epub",
///             "bookmarks": [{ "ch":3, "scroll":0.42, "name":"", "chapter":"第三章", "ts":1700000000 }],
///             "notes": [{ "id":"...", "ch":3, "text":"", "quote":"", "ts":0 }] } }
/// </code>
/// 兼容旧数据：<c>bookmarks</c> 里如果是纯章节号（int），读取时自动升级成对象。
/// 响应同时给出 <c>bookmarks</c>（章节号数组，老前端仍读它）与 <c>marks</c>（完整书签对象）。
/// </para>
/// </summary>
public sealed class NotesStore
{
    private static readonly object Gate = new();
    private readonly BackendPaths _paths;

    public NotesStore(BackendPaths paths) => _paths = paths;

    public JsonObject GetBook(string key)
    {
        var data = Load();
        return NormalizeRecord(data[key] as JsonObject);
    }

    public JsonObject ToggleBookmark(
        string key,
        int ch,
        double scroll = 0,
        string name = "",
        string chapter = "",
        string book = "",
        string mode = "")
    {
        if (ch <= 0)
        {
            return new JsonObject
            {
                ["bookmarks"] = new JsonArray(),
                ["marks"] = new JsonArray(),
                ["bookmarked"] = false,
            };
        }
        lock (Gate)
        {
            var data = Load();
            var record = EnsureBook(data, key);
            var marks = NormalizeMarks(record["bookmarks"]);
            var exists = marks.Any(mark => JsonUtil.Int(mark["ch"]) == ch);
            bool bookmarked;
            if (exists)
            {
                marks.RemoveAll(mark => JsonUtil.Int(mark["ch"]) == ch);
                bookmarked = false;
            }
            else
            {
                marks.Add(new JsonObject
                {
                    ["ch"] = ch,
                    ["scroll"] = Math.Clamp(scroll, 0, 1),
                    ["name"] = Truncate(name.Trim(), 80),
                    ["chapter"] = Truncate(chapter.Trim(), 200),
                    ["ts"] = JsonUtil.NowSeconds(),
                });
                marks.Sort((a, b) => JsonUtil.Int(a["ch"]).CompareTo(JsonUtil.Int(b["ch"])));
                bookmarked = true;
            }
            record["bookmarks"] = ToArray(marks);
            if (book.Trim().Length > 0) record["book"] = Truncate(book.Trim(), 200);
            if (mode.Trim().Length > 0) record["mode"] = Truncate(mode.Trim(), 20);
            Save(data);
            return new JsonObject
            {
                ["bookmarks"] = Ints(marks),
                ["marks"] = ToArray(marks),
                ["bookmarked"] = bookmarked,
            };
        }
    }

    public JsonObject RenameBookmark(string key, int ch, string name)
    {
        lock (Gate)
        {
            var data = Load();
            var record = EnsureBook(data, key);
            var marks = NormalizeMarks(record["bookmarks"]);
            foreach (var mark in marks)
            {
                if (JsonUtil.Int(mark["ch"]) != ch) continue;
                mark["name"] = Truncate(name.Trim(), 80);
            }
            record["bookmarks"] = ToArray(marks);
            Save(data);
            return new JsonObject { ["bookmarks"] = Ints(marks), ["marks"] = ToArray(marks) };
        }
    }

    public JsonObject DeleteBookmark(string key, int ch)
    {
        lock (Gate)
        {
            var data = Load();
            var record = EnsureBook(data, key);
            var marks = NormalizeMarks(record["bookmarks"]);
            marks.RemoveAll(mark => JsonUtil.Int(mark["ch"]) == ch);
            record["bookmarks"] = ToArray(marks);
            Save(data);
            return new JsonObject { ["bookmarks"] = Ints(marks), ["marks"] = ToArray(marks) };
        }
    }

    /// <summary>全书架书签汇总，按加入时间倒序（同时间按章节倒序），供首页「最近书签」。</summary>
    public JsonArray AllBookmarks(int limit = 60)
    {
        limit = Math.Clamp(limit, 1, 500);
        var data = Load();
        var rows = new List<JsonObject>();
        foreach (var entry in data)
        {
            if (entry.Value is not JsonObject record) continue;
            var book = JsonUtil.Str(record["book"]);
            var mode = JsonUtil.Str(record["mode"]);
            foreach (var mark in NormalizeMarks(record["bookmarks"]))
            {
                rows.Add(new JsonObject
                {
                    ["key"] = entry.Key,
                    ["book"] = book,
                    ["mode"] = mode,
                    ["ch"] = JsonUtil.Int(mark["ch"]),
                    ["scroll"] = JsonUtil.Double(mark["scroll"]),
                    ["name"] = JsonUtil.Str(mark["name"]),
                    ["chapter"] = JsonUtil.Str(mark["chapter"]),
                    ["ts"] = JsonUtil.Int(mark["ts"]),
                });
            }
        }
        rows.Sort((a, b) =>
        {
            var byTime = JsonUtil.Int(b["ts"]).CompareTo(JsonUtil.Int(a["ts"]));
            return byTime != 0 ? byTime : JsonUtil.Int(b["ch"]).CompareTo(JsonUtil.Int(a["ch"]));
        });
        return new JsonArray(rows.Take(limit).Select(row => (JsonNode?)row.DeepClone()).ToArray());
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

    // ---------------- 内部：读写与规范化 ----------------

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
            if (existing["notes"] is not JsonArray) existing["notes"] = new JsonArray();
            return existing;
        }
        var record = new JsonObject { ["bookmarks"] = new JsonArray(), ["notes"] = new JsonArray() };
        data[key] = record;
        return record;
    }

    private static JsonObject NormalizeRecord(JsonObject? record)
    {
        record ??= new JsonObject();
        var marks = NormalizeMarks(record["bookmarks"]);
        return new JsonObject
        {
            ["book"] = JsonUtil.Str(record["book"]),
            ["mode"] = JsonUtil.Str(record["mode"]),
            ["bookmarks"] = Ints(marks),
            ["marks"] = ToArray(marks),
            ["notes"] = record["notes"] is JsonArray notes ? notes.DeepClone() : new JsonArray(),
        };
    }

    /// <summary>把旧版纯章节号数组 / 新版对象数组统一成对象列表，按章节升序去重。</summary>
    private static List<JsonObject> NormalizeMarks(JsonNode? node)
    {
        var marks = new List<JsonObject>();
        var seen = new HashSet<int>();
        if (node is not JsonArray array) return marks;
        foreach (var item in array)
        {
            int ch;
            double scroll = 0;
            string name = "";
            string chapter = "";
            long ts = 0;
            if (item is JsonObject obj)
            {
                ch = JsonUtil.Int(obj["ch"]);
                scroll = JsonUtil.Double(obj["scroll"]);
                name = JsonUtil.Str(obj["name"]);
                chapter = JsonUtil.Str(obj["chapter"]);
                ts = JsonUtil.Int(obj["ts"]);
            }
            else
            {
                ch = JsonUtil.Int(item);
            }
            if (ch <= 0 || !seen.Add(ch)) continue;
            marks.Add(new JsonObject
            {
                ["ch"] = ch,
                ["scroll"] = Math.Clamp(scroll, 0, 1),
                ["name"] = Truncate(name, 80),
                ["chapter"] = Truncate(chapter, 200),
                ["ts"] = ts,
            });
        }
        marks.Sort((a, b) => JsonUtil.Int(a["ch"]).CompareTo(JsonUtil.Int(b["ch"])));
        return marks;
    }

    private static JsonArray Ints(List<JsonObject> marks) =>
        new(marks.Select(mark => (JsonNode?)JsonValue.Create(JsonUtil.Int(mark["ch"]))).ToArray());

    private static JsonArray ToArray(List<JsonObject> marks) =>
        new(marks.Select(mark => (JsonNode?)mark.DeepClone()).ToArray());

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];
}
