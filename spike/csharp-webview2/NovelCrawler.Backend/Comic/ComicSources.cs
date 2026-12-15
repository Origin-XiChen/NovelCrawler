using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Comic;

public sealed record ComicSourceMeta(string Key, string Name, bool Enabled, string Note);

/// <summary>漫画源注册表与自定义源规则（对齐 novel/comic.py 的源管理与导入语义）。</summary>
public sealed class ComicSources
{
    public static readonly IReadOnlyList<ComicSourceMeta> Builtin = new ComicSourceMeta[]
    {
        new("mangadex", "MangaDex", true, "国际公开源,多语言翻译"),
        new("copymanga", "拷贝漫画", true, "中文源(HMAC 签名已接入);2026-12 实测官方按频率/客户端风控(约1小时),已改为持久设备指纹+限速≤15次/分+动态API域名/失败切换+持久冷却"),
        new("dmzj", "动漫之家", false, "中文源(Cimoc 移植);2026-09 实测全域名连接重置,站点死亡"),
        new("manhuadb", "漫画牛", true, "原漫画DB已迁 manhua666.cc 并更名;2026-12 实测出现安全检查页,直连可能需验证中心过盾"),
        new("ccmh", "CC漫画", false, "中文源;2026-09 实测 ccmh6 域名已挂牌出售,地址修正表已指向 m.ccmh16.com 但 502 失效"),
        new("dm5", "动漫屋", false, "中文源;搜索已恢复但图片页 JS 混淆无法解析,待站点改版"),
        new("baozimh", "包子漫画", true, "中文源(Cimoc 规则引擎);2026-12 旧域名触发防护挑战(cn.baozimhcn.com),可在验证中心过盾后使用"),
        new("mangagg", "MangaGG", true, "英文源(中文翻译,Madara 引擎)"),
        new("mangapill", "MangaPill", true, "英文源(日漫为主)"),
        new("weebcentral", "WeebCentral", true, "英文聚合站(MangaSee 继承者),平台级稳定,2026-09 实测全链路可用"),
        new("dongmanla", "动漫啦", true, "中文源(静态页面),2026-12 实测搜索/目录/看图全链路可用"),
        new("bunmanhua", "Bun漫画", true, "中文源(包子漫画新版,Bun/G社同模板);图片混淆串已后端解码,2026-12 实测搜索/目录/看图全链路可用"),
        new("haoduoman", "好多漫", true, "中文源(静态HTML + 章节参数AES加密已后端解密,图片走bzcdn CDN);2026-12 实测搜索/目录/看图全链路可用"),
        new("tencent", "腾讯动漫", true, "中文源(Cimoc 移植 Tencent.java @891eb3f7，GPL-3.0);2026-12 实测移动端搜索/目录/看图全链路可用，章节 nonce 混淆串已后端解码"),
        new("dongmanmanhua", "咚漫漫画", true, "中文源(Cimoc 移植 WebtoonDongManManHua.java @891eb3f7，GPL-3.0);2026-12 实测搜索/目录(自动翻页)/看图全链路可用"),
    };

    public static readonly IReadOnlySet<string> CimocRuleKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "dmzj", "manhuadb", "weebcentral", "ccmh", "baozimh", "mangagg", "mangapill", "dm5", "dongmanla",
    };

    private static readonly Regex KeyClean = new(@"[^\w\u4e00-\u9fff]+", RegexOptions.Compiled);

    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;

    public ComicSources(BackendPaths paths, ConfigStore config)
    {
        _paths = paths;
        _config = config;
    }

    public static bool IsBuiltin(string key) => Builtin.Any(meta => meta.Key == key);

    public static string CleanKey(string value) => KeyClean.Replace(value, "");

    public JsonArray GetSources()
    {
        var settings = _config.LoadSettings();
        var states = settings["comic_sources"] as JsonObject;
        var ovs = LoadBaseOverrides();
        var output = new JsonArray();
        foreach (var meta in Builtin)
        {
            var note = meta.Note;
            if (ovs.TryGetPropertyValue(meta.Key, out var ov) && ov is JsonObject ovObj)
            {
                note = (note.Length > 0 ? note + " · " : "") + "地址已修正→" + JsonUtil.Str(ovObj["base"]);
            }
            var enabled = meta.Enabled;
            if (states is not null && states.TryGetPropertyValue(meta.Key, out var state))
            {
                enabled = JsonUtil.Truthy(state);
            }
            output.Add(new JsonObject
            {
                ["key"] = meta.Key,
                ["name"] = meta.Name,
                ["enabled"] = enabled,
                ["needs_proxy"] = false,
                ["note"] = note,
            });
        }

        foreach (var rule in LoadCustomSources())
        {
            var key = JsonUtil.Str(rule["key"]);
            if (key.Length == 0) continue;
            JsonNode? enabled = rule.TryGetPropertyValue("enabled", out var ruleEnabled)
                ? ruleEnabled?.DeepClone()
                : JsonValue.Create(true);
            if (states is not null && states.TryGetPropertyValue(key, out var state))
            {
                enabled = JsonUtil.Truthy(state);
            }
            output.Add(new JsonObject
            {
                ["key"] = key,
                ["name"] = rule.TryGetPropertyValue("name", out var name) ? name?.DeepClone() : key,
                ["enabled"] = enabled,
                ["needs_proxy"] = false,
                ["note"] = JsonUtil.Str(rule["origin"]) is { Length: > 0 } origin
                    ? "自定义(订阅/导入) · 来源：" + origin
                    : "自定义(订阅/导入)",
                ["custom"] = true,
                ["sub"] = rule.TryGetPropertyValue("sub", out var sub) ? sub?.DeepClone() : "",
            });
        }
        return output;
    }

    public JsonObject SetState(string name, bool enabled)
    {
        if (!IsBuiltin(name) && FindCustomRule(name) is null)
        {
            throw new ArgumentException($"未知漫画源: {name}");
        }
        _config.SetComicSourceState(name, enabled);
        return new JsonObject { ["ok"] = true, ["key"] = name, ["enabled"] = enabled };
    }

    public JsonObject? FindCustomRule(string key)
    {
        foreach (var rule in LoadCustomSources())
        {
            if (JsonUtil.Str(rule["key"]) == key) return rule;
        }
        return null;
    }

    public List<JsonObject> LoadCustomSources()
    {
        try
        {
            if (!File.Exists(_paths.ComicCustomSourcesPath)) return new List<JsonObject>();
            var node = JsonNode.Parse(File.ReadAllText(_paths.ComicCustomSourcesPath));
            if (node is JsonArray array) return array.OfType<JsonObject>().ToList();
            if (node is JsonObject single) return new List<JsonObject> { single };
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

    public void SaveCustomSources(IEnumerable<JsonObject> rules)
    {
        var array = new JsonArray();
        foreach (var rule in rules) array.Add(rule.DeepClone());
        JsonFiles.Write(_paths.ComicCustomSourcesPath, array);
    }

    public JsonObject Import(string jsonText)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(jsonText);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("JSON 解析失败: " + ex.Message);
        }
        var items = parsed is JsonArray array
            ? array.Cast<JsonNode?>().ToList()
            : new List<JsonNode?> { parsed };
        var rules = LoadCustomSources();
        var keys = new HashSet<string>(
            rules.Select(rule => JsonUtil.Str(rule["key"])).Where(key => key.Length > 0),
            StringComparer.Ordinal);
        var errors = new JsonArray();
        var added = 0;
        var dup = 0;
        foreach (var item in items)
        {
            if (item is not JsonObject raw)
            {
                errors.Add("存在非对象条目,已跳过");
                continue;
            }
            JsonObject rule;
            try
            {
                rule = Normalize(raw, "");
            }
            catch (ArgumentException ex)
            {
                errors.Add(ex.Message);
                continue;
            }
            var key = JsonUtil.Str(rule["key"]);
            if (keys.Contains(key))
            {
                dup++;
                rules.RemoveAll(existing => JsonUtil.Str(existing["key"]) == key);
            }
            rules.Add(rule);
            keys.Add(key);
            added++;
        }
        if (added > 0) SaveCustomSources(rules);
        return new JsonObject { ["added"] = added, ["dup"] = dup, ["errors"] = errors };
    }

    private static string FirstText(JsonObject raw, string first, string second)
    {
        var value = JsonUtil.Str(raw[first]);
        return value.Length > 0 ? value : JsonUtil.Str(raw[second]);
    }

    public bool Remove(string key)
    {
        var rules = LoadCustomSources();
        var rest = rules.Where(rule => JsonUtil.Str(rule["key"]) != key).ToList();
        if (rest.Count == rules.Count) return false;
        SaveCustomSources(rest);
        return true;
    }

    public static JsonObject NormalizeRule(JsonObject raw, string subUrl) => Normalize(raw, subUrl);

    private static JsonObject Normalize(JsonObject raw, string subUrl)
    {
        var name = FirstText(raw, "name", "title").Trim();
        if (name.Length > 24) name = name[..24];
        if (name.Length == 0) throw new ArgumentException("规则缺少 name(源名称)");
        var baseUrl = FirstText(raw, "base", "url").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) throw new ArgumentException($"源《{name}》缺少 base(站点地址)");
        foreach (var section in new[] { "search", "toc", "pages" })
        {
            if (raw[section] is not JsonObject)
            {
                throw new ArgumentException($"源《{name}》缺少 {section} 配置(必须为对象)");
            }
        }
        var key = CleanKey(JsonUtil.Str(raw["key"]).Trim());
        if (key.Length == 0)
        {
            var cleaned = CleanKey(name);
            key = "custom_" + (cleaned.Length > 0 ? cleaned[..Math.Min(24, cleaned.Length)] : "");
            if (cleaned.Length == 0) key = "custom_custom";
        }
        if (IsBuiltin(key)) key = "custom_" + key;
        var rule = new JsonObject
        {
            ["key"] = key,
            ["name"] = name,
            ["base"] = baseUrl,
            ["search"] = raw["search"]!.DeepClone(),
            ["toc"] = raw["toc"]!.DeepClone(),
            ["pages"] = raw["pages"]!.DeepClone(),
        };
        foreach (var field in new[] { "referer", "headers", "origin" })
        {
            if (raw.TryGetPropertyValue(field, out var value) && value is not null)
            {
                rule[field] = value.DeepClone();
            }
        }
        if (raw.TryGetPropertyValue("enabled", out var enabled) && enabled is not null)
        {
            rule["enabled"] = JsonUtil.Truthy(enabled);
        }
        if (subUrl.Length > 0) rule["sub"] = subUrl;
        return rule;
    }

    public JsonObject LoadBaseOverrides()
    {
        try
        {
            if (!File.Exists(_paths.ComicBaseOverridesPath)) return new JsonObject();
            return JsonNode.Parse(File.ReadAllText(_paths.ComicBaseOverridesPath)) as JsonObject
                   ?? new JsonObject();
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
        return new JsonObject();
    }

    public void SaveBaseOverrides(JsonObject data)
    {
        JsonFiles.Write(_paths.ComicBaseOverridesPath, data);
    }
}