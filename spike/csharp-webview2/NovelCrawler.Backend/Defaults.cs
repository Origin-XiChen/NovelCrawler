using System.Reflection;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend;

internal static class Defaults
{
    private static readonly Lazy<JsonObject> Payload = new(Load);

    public static JsonArray Sources => (JsonArray)Payload.Value["sources"]!.DeepClone();

    public static JsonObject Settings => (JsonObject)Payload.Value["settings"]!.DeepClone();

    private static JsonObject Load()
    {
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("NovelCrawler.Backend.Resources.defaults.json")
            ?? throw new InvalidOperationException("缺少内置 defaults.json");
        using var reader = new StreamReader(stream);
        return JsonNode.Parse(reader.ReadToEnd()) as JsonObject
               ?? throw new InvalidOperationException("defaults.json 不是 JSON 对象");
    }
}