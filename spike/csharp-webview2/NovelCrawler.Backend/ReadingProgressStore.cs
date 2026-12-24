using System.Globalization;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend;

public sealed class ReadingProgressStore
{
    private const double CompleteAt = 0.98;
    private const int MaxBooks = 2000;
    private const int MaxChapters = 20000;
    private static readonly object Gate = new();
    private readonly BackendPaths _paths;

    public ReadingProgressStore(BackendPaths paths) => _paths = paths;

    public JsonObject GetMany(IReadOnlyList<string>? books)
    {
        var data = Load();
        var wanted = books is { Count: > 0 }
            ? books.Select(book => Truncate(book.Trim(), 200)).ToHashSet(StringComparer.Ordinal)
            : null;
        var result = new JsonObject();
        foreach (var (book, node) in data)
        {
            if (wanted is not null && !wanted.Contains(book)) continue;
            if (node is not JsonObject record) continue;
            var copy = (JsonObject)record.DeepClone();
            copy["book"] = book;
            result[book] = Public(Normalize(copy));
        }
        return result;
    }

    public JsonObject Save(string book, JsonObject incoming, bool legacy)
    {
        book = Truncate(book.Trim(), 200);
        if (book.Length == 0) return new JsonObject();
        incoming = (JsonObject)incoming.DeepClone();
        incoming["book"] = book;
        lock (Gate)
        {
            var data = Load();
            var merged = Merge(data[book] as JsonObject, incoming, legacy);
            data[book] = merged;
            if (data.Count > MaxBooks)
            {
                var stale = data
                    .Select(pair => (Key: pair.Key, Updated: JsonUtil.Double((pair.Value as JsonObject)?["updated"])))
                    .OrderBy(pair => pair.Updated)
                    .Take(data.Count - MaxBooks)
                    .Select(pair => pair.Key)
                    .ToList();
                foreach (var key in stale) data.Remove(key);
            }
            SaveData(data);
            return Public((JsonObject)merged.DeepClone());
        }
    }

    public static int ContinuousPercent(JsonObject record)
    {
        var total = Int(record["total"]);
        if (total <= 0) return 0;
        var chapters = record["chapters"] as JsonObject;
        double units;
        if (chapters is { Count: > 0 })
        {
            units = PrefixUnits(chapters, total);
        }
        else
        {
            units = Math.Max(0, Int(record["ch"]) - 1) + Ratio(record["scroll"]);
        }
        if (units >= total) return 100;
        return Math.Max(0, Math.Min(99, (int)Math.Round(units / total * 100, MidpointRounding.ToEven)));
    }

    public static JsonObject Public(JsonObject record)
    {
        var output = (JsonObject)record.DeepClone();
        output["percent"] = ContinuousPercent(record);
        return output;
    }

    public static JsonObject Normalize(JsonObject record)
    {
        var total = Int(record["total"]);
        var ch = Int(record["ch"]);
        if (total > 0 && ch > total) ch = total;
        var chapterTitle = JsonUtil.Str(record["chapterTitle"]);
        if (chapterTitle.Length == 0) chapterTitle = JsonUtil.Str(record["chapter"]);
        return new JsonObject
        {
            ["book"] = Truncate(JsonUtil.Str(record["book"]), 200),
            ["kind"] = Truncate(JsonUtil.Str(record["kind"]) is { Length: > 0 } kind ? kind : "novel", 16),
            ["title"] = Truncate(JsonUtil.Str(record["title"]), 200),
            ["total"] = total,
            ["ch"] = ch,
            ["chapterTitle"] = Truncate(chapterTitle, 200),
            ["scroll"] = Ratio(record["scroll"]),
            ["chapters"] = NormalizeChapters(record["chapters"], total),
            ["updated"] = Stamp(record["updated"]),
        };
    }

    private JsonObject Load()
    {
        try
        {
            if (!File.Exists(_paths.ProgressPath)) return new JsonObject();
            var node = JsonNode.Parse(File.ReadAllText(_paths.ProgressPath));
            return node as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private void SaveData(JsonObject data) => JsonFiles.Write(_paths.ProgressPath, data, indented: false);

    private static JsonObject Merge(JsonObject? current, JsonObject incoming, bool legacy)
    {
        var inc = Normalize(incoming);
        if (current is null || current.Count == 0)
        {
            return legacy ? SeedLegacy(inc) : inc;
        }
        var cur = Normalize(current);
        var output = (JsonObject)cur.DeepClone();
        if (JsonUtil.Truthy(incoming["kind"])) output["kind"] = inc["kind"]!.DeepClone();
        if (JsonUtil.Truthy(inc["title"]) && (!JsonUtil.Truthy(cur["title"]) || Stamp(inc["updated"]) >= Stamp(cur["updated"])))
            output["title"] = inc["title"]!.DeepClone();
        // 旧设备可能还持有更新前的短目录。位置、章内进度和标题必须作为一组前进。
        var curCh = Int(cur["ch"]);
        var incCh = Int(inc["ch"]);
        var total = Math.Max(Int(cur["total"]), Int(inc["total"]));
        if (total > 0) output["total"] = Math.Max(total, Math.Max(curCh, incCh));
        if (incCh > 0 && (incCh > curCh || (incCh == curCh && Ratio(inc["scroll"]) >= Ratio(cur["scroll"]))))
        {
            output["ch"] = incCh;
            output["scroll"] = inc["scroll"]!.DeepClone();
            if (incCh != curCh || JsonUtil.Truthy(inc["chapterTitle"]))
                output["chapterTitle"] = inc["chapterTitle"]!.DeepClone();
        }
        output["updated"] = Math.Max(Stamp(inc["updated"]), Stamp(cur["updated"]));

        var chapters = (JsonObject)((JsonObject)cur["chapters"]!).DeepClone();
        var additions = legacy ? LegacyAdvance(cur, inc) : (JsonObject)inc["chapters"]!;
        foreach (var (key, value) in additions)
        {
            var frac = Frac(value);
            var old = chapters[key] is null ? 0.0 : Frac(chapters[key]);
            chapters[key] = Math.Max(old, frac);
        }
        if (Int(output["total"]) > 0)
        {
            total = Int(output["total"]);
            var filtered = new JsonObject();
            foreach (var (key, value) in chapters)
            {
                if (int.TryParse(key, out var index) && index <= total) filtered[key] = value?.DeepClone();
            }
            chapters = filtered;
        }
        output["chapters"] = chapters;
        return output;
    }

    private static JsonObject SeedLegacy(JsonObject record)
    {
        if (record["chapters"] is JsonObject { Count: > 0 }) return record;
        var total = Int(record["total"]);
        var ch = Int(record["ch"]);
        if (ch <= 0) return record;
        if (total > 0 && ch > total) ch = total;
        var chapters = new JsonObject();
        for (var index = 1; index < ch && index <= MaxChapters; index++) chapters[index.ToString(CultureInfo.InvariantCulture)] = 1.0;
        var scroll = Frac(record["scroll"]);
        if (ch <= MaxChapters && scroll > 0) chapters[ch.ToString(CultureInfo.InvariantCulture)] = scroll;
        record["chapters"] = chapters;
        return record;
    }

    private static JsonObject LegacyAdvance(JsonObject current, JsonObject incoming)
    {
        var total = JsonUtil.Truthy(incoming["total"]) ? Int(incoming["total"]) : Int(current["total"]);
        var ch = Int(incoming["ch"]);
        if (ch <= 0 || total <= 0) return new JsonObject();
        var done = PrefixDone(current["chapters"] as JsonObject, total);
        if (ch > done + 1) return new JsonObject();
        var frac = Frac(incoming["scroll"]);
        return frac > 0
            ? new JsonObject { [ch.ToString(CultureInfo.InvariantCulture)] = frac }
            : new JsonObject();
    }

    private static JsonObject NormalizeChapters(JsonNode? raw, int total)
    {
        if (raw is JsonValue value && value.TryGetValue<string>(out var text))
        {
            try
            {
                raw = JsonNode.Parse(text);
            }
            catch
            {
                raw = null;
            }
        }
        if (raw is not JsonObject source) return new JsonObject();
        var output = new JsonObject();
        foreach (var (key, node) in source)
        {
            if (!int.TryParse(key.Trim(), out var index)) continue;
            if (index < 1 || index > MaxChapters) continue;
            if (total > 0 && index > total) continue;
            var frac = Frac(node);
            if (frac <= 0) continue;
            output[index.ToString(CultureInfo.InvariantCulture)] = frac;
        }
        return output;
    }

    private static double PrefixUnits(JsonObject chapters, int total)
    {
        if (chapters.Count == 0 || total <= 0) return 0;
        var units = 0.0;
        for (var index = 1; index <= total; index++)
        {
            var node = chapters[index.ToString(CultureInfo.InvariantCulture)];
            if (node is null) break;
            var frac = Frac(node);
            units += frac;
            if (frac < 1) break;
        }
        return units;
    }

    private static int PrefixDone(JsonObject? chapters, int total)
    {
        if (chapters is null || chapters.Count == 0 || total <= 0) return 0;
        var done = 0;
        for (var index = 1; index <= total; index++)
        {
            if (chapters[index.ToString(CultureInfo.InvariantCulture)] is null ||
                Math.Abs(Frac(chapters[index.ToString(CultureInfo.InvariantCulture)]) - 1.0) > 1e-9) break;
            done = index;
        }
        return done;
    }

    private static int Int(JsonNode? node)
    {
        if (node is null) return 0;
        try
        {
            if (node is JsonValue value && value.TryGetValue<int>(out var i)) return Math.Max(i, 0);
        }
        catch
        {
        }
        var text = JsonUtil.Str(node).Trim();
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return Math.Max(parsed, 0);
        return 0;
    }

    private static double Ratio(JsonNode? node)
    {
        double value;
        try
        {
            value = node is null ? 0 : node.GetValue<double>();
        }
        catch
        {
            if (!double.TryParse(JsonUtil.Str(node), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return 0;
            }
        }
        if (!double.IsFinite(value)) return 0;
        return Math.Round(Math.Clamp(value, 0, 1), 4, MidpointRounding.ToEven);
    }

    private static double Frac(JsonNode? node)
    {
        var value = Ratio(node);
        return value >= CompleteAt ? 1.0 : value;
    }

    private static long Stamp(JsonNode? node)
    {
        double value = 0;
        try
        {
            value = node is null ? 0 : node.GetValue<double>();
        }
        catch
        {
            double.TryParse(JsonUtil.Str(node), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
        if (value <= 0) return JsonUtil.NowMilliseconds();
        return value < 100_000_000_000 ? (long)(value * 1000) : (long)value;
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
