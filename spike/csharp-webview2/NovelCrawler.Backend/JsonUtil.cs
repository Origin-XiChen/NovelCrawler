using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend;

internal static class JsonUtil
{
    public static string Str(JsonNode? node)
    {
        if (node is null) return "";
        try
        {
            return node.GetValue<string>();
        }
        catch
        {
            return node.ToJsonString().Trim('"');
        }
    }

    public static string Trimmed(JsonNode? node) => Str(node).Trim();

    public static bool Bool(JsonNode? node, bool fallback = false)
    {
        try
        {
            return node!.GetValue<bool>();
        }
        catch
        {
            return fallback;
        }
    }

    public static bool Truthy(JsonNode? node)
    {
        if (node is null) return false;
        if (node is JsonObject obj) return obj.Count > 0;
        if (node is JsonArray arr) return arr.Count > 0;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var boolean)) return boolean;
            if (value.TryGetValue<string>(out var text)) return text.Length > 0;
            if (value.TryGetValue<double>(out var number)) return number != 0;
            if (value.TryGetValue<long>(out var integer)) return integer != 0;
            // CLR 装箱的 JsonValue<int> 对 TryGetValue<double/long> 一律 false，
            // GetValue<JsonElement>() 又会抛；用字面量解析，避免把 0 判成真值。
            return TruthyLiteral(value.ToJsonString());
        }
        try
        {
            var element = node.GetValue<JsonElement>();
            return element.ValueKind switch
            {
                JsonValueKind.Null => false,
                JsonValueKind.False => false,
                JsonValueKind.True => true,
                JsonValueKind.Number => element.GetDouble() != 0,
                JsonValueKind.String => element.GetString() is { Length: > 0 },
                JsonValueKind.Array => element.GetArrayLength() > 0,
                JsonValueKind.Object => element.EnumerateObject().Any(),
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    private static bool TruthyLiteral(string literal)
    {
        switch (literal)
        {
            case "null":
            case "false":
                return false;
            case "true":
                return true;
        }
        if (literal.Length >= 2 && literal[0] == '"')
        {
            return literal.Length > 2;
        }
        return double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
               parsed != 0;
    }

    public static int Int(JsonNode? node, int fallback = 0)
    {
        if (node is null) return fallback;
        try
        {
            return node.GetValue<int>();
        }
        catch
        {
            if (double.TryParse(Str(node), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
                double.IsFinite(d))
            {
                return (int)d;
            }
            return fallback;
        }
    }

    public static double Double(JsonNode? node, double fallback = 0)
    {
        if (node is null) return fallback;
        try
        {
            return node.GetValue<double>();
        }
        catch
        {
            if (double.TryParse(Str(node), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
                double.IsFinite(d))
            {
                return d;
            }
            return fallback;
        }
    }

    public static bool IsEmpty(JsonNode? node)
    {
        if (node is null) return true;
        if (node is JsonObject obj) return obj.Count == 0;
        if (node is JsonArray arr) return arr.Count == 0;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text.Length == 0;
            if (value.TryGetValue<bool>(out _)) return false;
            if (value.TryGetValue<double>(out _)) return false;
            if (value.TryGetValue<long>(out _)) return false;
        }
        try
        {
            var element = node.GetValue<JsonElement>();
            return element.ValueKind switch
            {
                JsonValueKind.Null => true,
                JsonValueKind.String => element.GetString() is { Length: 0 },
                JsonValueKind.Array => element.GetArrayLength() == 0,
                JsonValueKind.Object => !element.EnumerateObject().Any(),
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    public static long NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static long NowMilliseconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}