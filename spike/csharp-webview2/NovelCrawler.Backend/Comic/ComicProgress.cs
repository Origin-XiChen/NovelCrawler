using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Comic;

/// <summary>漫画下载断点文件（.partial.json）与 meta.json 的只读解析，用于书架/已下载区展示断点进度。</summary>
public sealed record ComicPartialInfo(
    string Title,
    string Source,
    string ComicId,
    string Mode,
    int Total,
    int Done,
    double Updated,
    JsonArray? FailedItems);

public static class ComicProgress
{
    public static JsonObject? ReadMeta(string bookDir)
    {
        try
        {
            var path = Path.Combine(bookDir, "meta.json");
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static ComicPartialInfo? ReadPartial(string bookDir)
    {
        try
        {
            var path = Path.Combine(bookDir, ".partial.json");
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject node) return null;
            var done = node["done"] is JsonArray doneArr
                ? doneArr.Count
                : JsonUtil.Int(node["done_count"], 0);
            var total = JsonUtil.Int(node["total"], 0);
            if (total <= 0 && node["counts"] is JsonObject counts) total = counts.Count;
            return new ComicPartialInfo(
                JsonUtil.Str(node["title"]),
                JsonUtil.Str(node["source"]),
                JsonUtil.Str(node["comic_id"]),
                JsonUtil.Str(node["mode"]),
                total,
                done,
                JsonUtil.Double(node["updated"]),
                node["failed_items"] as JsonArray);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
