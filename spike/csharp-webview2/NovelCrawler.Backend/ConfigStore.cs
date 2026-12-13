using System.Text.Json.Nodes;

namespace NovelCrawler.Backend;

public sealed class ConfigStore
{
    private static readonly object Gate = new();
    private readonly BackendPaths _paths;

    public ConfigStore(BackendPaths paths) => _paths = paths;

    public JsonObject ReadConfig()
    {
        lock (Gate) return JsonFiles.ReadObject(_paths.ConfigPath);
    }

    public JsonArray AllSources()
    {
        lock (Gate)
        {
            var cfg = JsonFiles.ReadObject(_paths.ConfigPath);
            var states = cfg["source_states"] as JsonObject;
            var sources = new JsonArray();
            foreach (var node in Defaults.Sources)
            {
                var source = (JsonObject)node!.DeepClone();
                var name = JsonUtil.Str(source["name"]);
                if (states is not null && states.TryGetPropertyValue(name, out var state))
                {
                    source["enabled"] = JsonUtil.Truthy(state);
                }
                sources.Add(source);
            }

            if (cfg["sources"] is JsonArray custom)
            {
                foreach (var node in custom)
                {
                    if (node is not JsonObject source) continue;
                    var name = source["name"];
                    if (name is null || string.IsNullOrWhiteSpace(JsonUtil.Str(name))) continue;
                    var copy = (JsonObject)source.DeepClone();
                    if (!copy.ContainsKey("custom")) copy["custom"] = true;
                    sources.Add(copy);
                }
            }

            return sources;
        }
    }

    public List<JsonObject> EnabledSources()
    {
        var enabled = AllSources()
            .OfType<JsonObject>()
            .Where(source => !source.ContainsKey("enabled") || JsonUtil.Truthy(source["enabled"]))
            .ToList();
        if (enabled.Count > 0) return enabled;
        // 用户把源全关了（或配置只剩一条禁用）：用内置默认源兜底，
        // 否则搜索/推荐/发现会直接空白，看起来像功能坏了。
        return Defaults.Sources
            .OfType<JsonObject>()
            .Where(source => JsonUtil.Truthy(source["enabled"]))
            .ToList();
    }

    public static bool IsSearchable(JsonObject source)
    {
        if (JsonUtil.Truthy(source["search"])) return true;
        return source["api_rules"] is JsonObject rules && JsonUtil.Truthy(rules["search"]);
    }

    public JsonObject LoadSettings()
    {
        lock (Gate)
        {
            var cfg = JsonFiles.ReadObject(_paths.ConfigPath);
            var settings = Defaults.Settings;
            if (cfg["settings"] is JsonObject stored)
            {
                foreach (var (key, value) in stored)
                {
                    settings[key] = value?.DeepClone();
                }
            }
            return settings;
        }
    }

    public void SaveSettings(JsonObject incoming)
    {
        lock (Gate)
        {
            var cfg = JsonFiles.ReadObject(_paths.ConfigPath);
            var merged = Defaults.Settings;
            if (cfg["settings"] is JsonObject stored)
            {
                foreach (var (key, value) in stored)
                {
                    merged[key] = value?.DeepClone();
                }
            }
            foreach (var (key, value) in incoming)
            {
                if (value is null) continue;
                merged[key] = value.DeepClone();
            }
            cfg["settings"] = merged;
            JsonFiles.Write(_paths.ConfigPath, cfg);
        }
    }

    public JsonObject AddCustomSource(JsonObject input)
    {
        var source = new JsonObject();
        foreach (var (key, value) in input)
        {
            if (value is null) continue;
            if (value is JsonValue valueNode && valueNode.TryGetValue<string>(out var s) && s.Length == 0) continue;
            source[key] = value.DeepClone();
        }

        var name = source["name"] is null ? "" : JsonUtil.Trimmed(source["name"]);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("缺少书源名称(name)");
        }
        var baseUrl = source["base"] is null ? "" : JsonUtil.Trimmed(source["base"]);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException("缺少书源地址(base)");
        }
        if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("书源地址(base)必须是 http(s) 开头");
        }

        source["name"] = name;
        source["base"] = baseUrl;
        source["custom"] = true;
        if (!source.ContainsKey("enabled")) source["enabled"] = true;

        lock (Gate)
        {
            var cfg = JsonFiles.ReadObject(_paths.ConfigPath);
            var custom = cfg["sources"] as JsonArray ?? new JsonArray();
            foreach (var node in custom)
            {
                if (node is JsonObject existing && JsonUtil.Str(existing["name"]) == name)
                {
                    throw new ArgumentException($"书源名称已存在: {name}");
                }
            }
            custom.Add(source.DeepClone());
            cfg["sources"] = custom;
            JsonFiles.Write(_paths.ConfigPath, cfg);
        }

        return source;
    }

    public JsonObject? UpdateCustomSource(string name, JsonObject fields)
    {
        lock (Gate)
        {
            var cfg = JsonFiles.ReadObject(_paths.ConfigPath);
            if (cfg["sources"] is not JsonArray custom) return null;
            foreach (var node in custom)
            {
                if (node is not JsonObject source || JsonUtil.Str(source["name"]) != name) continue;
                foreach (var (key, value) in fields)
                {
                    if (value is null) continue;
                    if (value is JsonValue valueNode && valueNode.TryGetValue<string>(out var s) && s.Length == 0) continue;
                    source[key] = value.DeepClone();
                }
                source["custom"] = true;
                JsonFiles.Write(_paths.ConfigPath, cfg);
                return (JsonObject)source.DeepClone();
            }
            return null;
        }
    }

    public bool DeleteCustomSource(string name)
    {
        lock (Gate)
        {
            var cfg = JsonFiles.ReadObject(_paths.ConfigPath);
            if (cfg["sources"] is not JsonArray custom) return false;
            var rest = new JsonArray();
            var removed = false;
            foreach (var node in custom)
            {
                if (node is JsonObject source && JsonUtil.Str(source["name"]) == name)
                {
                    removed = true;
                    continue;
                }
                rest.Add(node?.DeepClone());
            }
            if (!removed) return false;
            cfg["sources"] = rest;
            JsonFiles.Write(_paths.ConfigPath, cfg);
            return true;
        }
    }

    public void SetSourceState(string name, bool enabled)
    {
        lock (Gate)
        {
            var cfg = JsonFiles.ReadObject(_paths.ConfigPath);
            var states = cfg["source_states"] as JsonObject ?? new JsonObject();
            states[name] = enabled;
            cfg["source_states"] = states;
            JsonFiles.Write(_paths.ConfigPath, cfg);
        }
    }

    public void SetComicSourceState(string name, bool enabled)
    {
        lock (Gate)
        {
            var cfg = JsonFiles.ReadObject(_paths.ConfigPath);
            var merged = Defaults.Settings;
            if (cfg["settings"] is JsonObject stored)
            {
                foreach (var (key, value) in stored)
                {
                    merged[key] = value?.DeepClone();
                }
            }
            var states = merged["comic_sources"] as JsonObject ?? new JsonObject();
            states[name] = enabled;
            merged["comic_sources"] = states;
            cfg["settings"] = merged;
            JsonFiles.Write(_paths.ConfigPath, cfg);
        }
    }

    public static JsonObject ExportSourceRule(JsonObject source)
    {
        var toc = new JsonObject
        {
            ["url_template"] = JsonUtil.Str(source["toc_url_template"]),
            ["chapter_pattern"] = JsonUtil.Str(source["chapter_href_pattern"]),
            ["container"] = JsonUtil.Str(source["toc_container"]),
            ["reverse"] = JsonUtil.Bool(source["toc_reverse"]),
        };
        var tocOut = new JsonObject();
        foreach (var (key, value) in toc)
        {
            if (value is null || (value is JsonValue v && v.TryGetValue<bool>(out var b) && !b)) continue;
            if (value is JsonValue sv && sv.TryGetValue<string>(out var s) && s.Length == 0) continue;
            tocOut[key] = value.DeepClone();
        }

        var rule = new JsonObject
        {
            ["name"] = JsonUtil.Str(source["name"]),
            ["base"] = JsonUtil.Str(source["base"]),
            ["charset"] = source["charset"] is null ? "utf-8" : source["charset"]!.DeepClone(),
            ["verify_ssl"] = source["verify_ssl"] is null ? true : JsonUtil.Bool(source["verify_ssl"], true),
            ["search_interval"] = source["search_interval"]?.DeepClone() ?? 0,
            ["search"] = source["search"]?.DeepClone(),
            ["book"] = new JsonObject { ["href_pattern"] = JsonUtil.Str(source["book_href_pattern"]) },
            ["toc"] = tocOut,
            ["content"] = new JsonObject { ["selector"] = JsonUtil.Str(source["content_selector"]) },
        };

        var output = new JsonObject();
        foreach (var (key, value) in rule)
        {
            if (JsonUtil.IsEmpty(value)) continue;
            if (value is JsonObject obj)
            {
                var pruned = new JsonObject();
                foreach (var (childKey, child) in obj)
                {
                    if (JsonUtil.IsEmpty(child)) continue;
                    pruned[childKey] = child!.DeepClone();
                }
                if (pruned.Count == 0) continue;
                output[key] = pruned;
                continue;
            }
            output[key] = value!.DeepClone();
        }
        return output;
    }
}