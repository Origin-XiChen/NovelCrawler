using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Search;

/// <summary>legado 风格 JSONPath 子集，对齐 novel/jsonpath.py 的 extract / render_template。</summary>
public static class JsonPathLite
{
    private static readonly Regex IndexRe = new(@"\[([^\]]*)\]", RegexOptions.Compiled);
    private static readonly Regex KeyRe = new(@"[^\[.]+", RegexOptions.Compiled);
    private static readonly Regex DoubleBrace = new(@"\{\{\s*([^}]+?)\s*\}\}", RegexOptions.Compiled);
    private static readonly Regex SingleBrace = new(
        @"\{\s*(kw|key|id|cid|novelid|chapid)\s*\}", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static JsonNode? Extract(JsonNode? data, string? path)
    {
        if (string.IsNullOrEmpty(path)) return data;
        var p = path.Trim();
        if (p.StartsWith('$')) p = p[1..];
        p = p.TrimStart('.');
        if (p.Length == 0) return data;
        var hits = Walk(new List<JsonNode?> { data }, p);
        if (hits.Count == 0) return null;
        if (hits.Count == 1) return hits[0];
        var output = new JsonArray();
        foreach (var hit in hits) output.Add(hit?.DeepClone());
        return output;
    }

    public static string RenderTemplate(string template, IReadOnlyDictionary<string, JsonNode?> context)
    {
        var output = DoubleBrace.Replace(template, match =>
        {
            var token = match.Groups[1].Value;
            JsonNode? value;
            if (token.StartsWith("$."))
            {
                value = context.TryGetValue("node", out var node) && node is not null
                    ? Extract(node, token)
                    : null;
            }
            else
            {
                context.TryGetValue(token, out value);
            }
            return value is null ? "" : PyStr(value);
        });
        output = SingleBrace.Replace(output, match =>
        {
            context.TryGetValue(match.Groups[1].Value, out var value);
            return value is null || !PyTruthy(value) ? "" : PyStr(value);
        });
        return output;
    }

    /// <summary>Python str() 的近似：null→"None"，bool→"True"/"False"，字符串原样，其余取 JSON 字面量。</summary>
    public static string PyStr(JsonNode? node)
    {
        if (node is null) return "None";
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text;
            if (value.TryGetValue<bool>(out var flag)) return flag ? "True" : "False";
        }
        return node.ToJsonString();
    }

    /// <summary>Python `x or ""` 的近似：假值返回空串。</summary>
    public static string PyOrEmpty(JsonNode? node)
    {
        if (node is null || !PyTruthy(node)) return "";
        return PyStr(node);
    }

    private static bool PyTruthy(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return false;
            case JsonObject obj:
                return obj.Count > 0;
            case JsonArray array:
                return array.Count > 0;
            case JsonValue value:
                if (value.TryGetValue<string>(out var text)) return text.Length > 0;
                if (value.TryGetValue<bool>(out var flag)) return flag;
                return value.ToJsonString() != "0";
        }
        return true;
    }

    private static List<JsonNode?> Walk(List<JsonNode?> nodes, string path)
    {
        if (path.Length == 0) return nodes;

        var indexMatch = IndexRe.Match(path);
        if (indexMatch.Success && indexMatch.Index == 0)
        {
            var selector = indexMatch.Groups[1].Value.Trim();
            var rest = path[indexMatch.Length..].TrimStart('.');
            var output = new List<JsonNode?>();
            if (selector == "*")
            {
                foreach (var node in nodes)
                {
                    if (node is JsonArray array) output.AddRange(array);
                    else if (node is JsonObject obj) foreach (var (_, value) in obj) output.Add(value);
                }
            }
            else
            {
                foreach (var rawPart in selector.Split(','))
                {
                    var part = rawPart.Trim();
                    if (part.Length == 0) continue;
                    if (part.All(char.IsAsciiDigit))
                    {
                        // 超长数字（>int 范围）直接跳过，别让自定义书源规则把接口打 500
                        if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index)) continue;
                        foreach (var node in nodes)
                        {
                            if (node is JsonArray array && index < array.Count) output.Add(array[index]);
                        }
                    }
                    else if (part.All(char.IsLetter))
                    {
                        foreach (var node in nodes)
                        {
                            if (node is JsonObject obj && obj.TryGetPropertyValue(part, out var value))
                            {
                                output.Add(value);
                            }
                        }
                    }
                }
            }
            return Walk(output, rest);
        }

        var keyMatch = KeyRe.Match(path);
        if (!keyMatch.Success || keyMatch.Index != 0) return new List<JsonNode?>();
        var key = keyMatch.Value;
        var remaining = path[keyMatch.Length..].TrimStart('.');
        var hits = new List<JsonNode?>();
        foreach (var node in nodes)
        {
            if (node is JsonObject obj)
            {
                if (obj.TryGetPropertyValue(key, out var value)) hits.Add(value);
            }
            else if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    if (item is JsonObject itemObj && itemObj.TryGetPropertyValue(key, out var value))
                    {
                        hits.Add(value);
                    }
                }
            }
        }
        return Walk(hits, remaining);
    }
}