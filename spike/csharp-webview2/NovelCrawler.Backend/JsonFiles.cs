using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend;

internal static class JsonFiles
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static JsonObject ReadObject(string path)
    {
        try
        {
            if (!File.Exists(path)) return new JsonObject();
            var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: ReadOptions);
            return node as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    public static JsonArray ReadArray(string path)
    {
        try
        {
            if (!File.Exists(path)) return new JsonArray();
            var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: ReadOptions);
            return node as JsonArray ?? new JsonArray();
        }
        catch
        {
            return new JsonArray();
        }
    }

    public static void Write(string path, JsonNode node, bool indented = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        var options = indented
            ? WriteOptions
            : new JsonSerializerOptions(WriteOptions) { WriteIndented = false };
        var text = node.ToJsonString(options);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }
}