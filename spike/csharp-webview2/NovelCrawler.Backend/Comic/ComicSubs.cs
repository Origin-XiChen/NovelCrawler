using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Comic;

public readonly record struct BaseApplyResult(bool Ok, int Count, string Error);

/// <summary>漫画订阅（地址修正表/规则直链）的存取与地址修正应用，对齐 novel/comic.py。</summary>
public sealed class ComicSubs
{
    private readonly BackendPaths _paths;
    private readonly ComicSources _sources;

    public ComicSubs(BackendPaths paths, ComicSources sources)
    {
        _paths = paths;
        _sources = sources;
    }

    public List<JsonObject> Load()
    {
        var stored = TryLoad();
        if (stored is not null)
        {
            if (UpgradeDefaults(stored))
            {
                try
                {
                    Save(stored);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            return stored;
        }
        var defaults = BuildDefaults();
        try
        {
            Save(defaults);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return defaults;
    }

    public void Save(List<JsonObject> subs)
    {
        var array = new JsonArray();
        foreach (var sub in subs) array.Add(sub.DeepClone());
        JsonFiles.Write(_paths.ComicSubsPath, array);
    }

    public JsonObject? Find(string url)
    {
        foreach (var sub in Load())
        {
            if (JsonUtil.Str(sub["url"]) == url) return sub;
        }
        return null;
    }

    public JsonObject Add(string name, string url, string file, string remark)
    {
        var trimmedUrl = url.Trim();
        var subName = name.Trim();
        if (subName.Length == 0) subName = trimmedUrl;
        if (!trimmedUrl.StartsWith("http", StringComparison.Ordinal))
        {
            throw new ArgumentException("订阅地址必须是 http(s) 开头");
        }
        var resolved = ResolveRepoFile(trimmedUrl, file);
        var subs = Load();
        foreach (var existing in subs)
        {
            if (JsonUtil.Str(existing["url"]) == trimmedUrl)
            {
                throw new ArgumentException("该订阅已存在");
            }
        }
        var sub = new JsonObject
        {
            ["name"] = subName,
            ["url"] = trimmedUrl,
            ["file"] = file,
            ["remark"] = remark,
            ["resolved"] = resolved,
            ["added"] = NowSeconds(),
            ["last_sync"] = null,
            ["status"] = "未同步",
            ["count"] = 0,
        };
        subs.Add(sub);
        Save(subs);
        return sub;
    }

    /// <summary>GitHub 仓库/文件地址 → 书源 JSON 直链，对齐 source_registry.resolve_repo_file。</summary>
    public static string ResolveRepoFile(string url, string hint) => RepoResolver.Resolve(url, hint);

    /// <summary>移除订阅，并同步删除该订阅导入的自定义规则及其 base 地址修正。</summary>
    public bool Remove(string url)
    {
        var subs = Load();
        var rest = subs.Where(sub => JsonUtil.Str(sub["url"]) != url).ToList();
        if (rest.Count == subs.Count) return false;
        Save(rest);
        _sources.SaveCustomSources(_sources.LoadCustomSources()
            .Where(rule => JsonUtil.Str(rule["sub"]) != url));
        var ovs = _sources.LoadBaseOverrides();
        var removed = ovs.Where(pair => JsonUtil.Str((pair.Value as JsonObject)?["sub"]) == url)
            .Select(pair => pair.Key)
            .ToList();
        if (removed.Count > 0)
        {
            foreach (var key in removed) ovs.Remove(key);
            _sources.SaveBaseOverrides(ovs);
        }
        return true;
    }

    /// <summary>拉取订阅直链并按内容分派（地址修正表 / 自定义规则），对齐 refresh_comic_sub。</summary>
    public JsonObject Refresh(string url, ComicHttp http)
    {
        var sub = Find(url);
        if (sub is null) return new JsonObject { ["ok"] = false, ["error"] = "未找到该订阅" };
        var resolved = JsonUtil.Str(sub["resolved"]);
        if (resolved.Length == 0)
        {
            try
            {
                resolved = ResolveRepoFile(url, JsonUtil.Str(sub["file"]));
            }
            catch (ArgumentException ex)
            {
                return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            }
        }

        ComicResponse response;
        try
        {
            response = http.SendRaw(resolved, headers: new Dictionary<string, string>
            {
                ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                                 "Chrome/120.0.0.0 Safari/537.36",
                ["Accept-Language"] = "zh-CN,zh;q=0.9",
            }, timeout: 30);
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "拉取失败: " + ex.Message };
        }
        if (response.Status != 200)
        {
            return new JsonObject { ["ok"] = false, ["error"] = $"拉取失败 HTTP {response.Status}" };
        }
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(response.Text);
        }
        catch (JsonException ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "内容不是合法 JSON: " + ex.Message };
        }
        if (data is JsonObject table && IsBaseTable(table))
        {
            return RefreshBaseTable(url, table);
        }
        return RefreshRules(url, data);
    }

    private static bool IsBaseTable(JsonObject data)
    {
        if (JsonUtil.Truthy(data["name"]) && data.ContainsKey("search") && data.ContainsKey("toc"))
        {
            return false;
        }
        return true;
    }

    private JsonObject RefreshRules(string url, JsonNode? data)
    {
        var items = data is JsonArray array
            ? array.Cast<JsonNode?>().ToList()
            : new List<JsonNode?> { data };
        var rules = _sources.LoadCustomSources()
            .Where(rule => JsonUtil.Str(rule["sub"]) != url)
            .ToList();
        var keys = new HashSet<string>(
            rules.Select(rule => JsonUtil.Str(rule["key"])).Where(key => key.Length > 0),
            StringComparer.Ordinal);
        var added = 0;
        var errors = new JsonArray();
        foreach (var item in items)
        {
            if (item is not JsonObject raw) continue;
            JsonObject rule;
            try
            {
                rule = ComicSources.NormalizeRule(raw, url);
            }
            catch (ArgumentException ex)
            {
                errors.Add(ex.Message);
                continue;
            }
            var key = JsonUtil.Str(rule["key"]);
            if (keys.Contains(key))
            {
                rules.RemoveAll(existing => JsonUtil.Str(existing["key"]) == key);
            }
            rules.Add(rule);
            keys.Add(key);
            added++;
        }
        _sources.SaveCustomSources(rules);
        var subs = Load();
        var status = $"已同步({added} 源)" + (errors.Count > 0 ? $",{errors.Count} 条无效" : "");
        foreach (var item in subs)
        {
            if (JsonUtil.Str(item["url"]) != url) continue;
            item["last_sync"] = NowSeconds();
            item["count"] = added;
            item["status"] = status;
            break;
        }
        Save(subs);
        return new JsonObject { ["ok"] = true, ["count"] = added, ["errors"] = errors };
    }

    private JsonObject RefreshBaseTable(string url, JsonObject data)
    {
        var overrides = _sources.LoadBaseOverrides();
        var rules = _sources.LoadCustomSources();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, rule) in CimocRules.All)
        {
            var name = JsonUtil.Str(rule["name"]);
            names[key.ToLowerInvariant()] = name.Length > 0 ? name : key;
        }
        foreach (var rule in rules)
        {
            var key = JsonUtil.Str(rule["key"]).ToLowerInvariant();
            if (key.Length == 0) continue;
            var name = JsonUtil.Str(rule["name"]);
            names[key] = name.Length > 0 ? name : JsonUtil.Str(rule["key"]);
        }
        var keys = new HashSet<string>(names.Keys, StringComparer.Ordinal);
        var v2Keys = new HashSet<string>(
            data.Select(pair => pair.Key)
                .Where(key => key.ToLowerInvariant().EndsWith("v2", StringComparison.Ordinal))
                .Select(key => key.ToLowerInvariant()[..^2]),
            StringComparer.Ordinal);

        var items = new Dictionary<string, string>(StringComparer.Ordinal);
        var unmatched = 0;
        foreach (var (rawKey, info) in data)
        {
            string baseUrl;
            if (info is JsonValue value && value.TryGetValue<string>(out var text))
            {
                baseUrl = text.Trim();
            }
            else if (info is JsonObject obj)
            {
                baseUrl = JsonUtil.Truthy(obj["baseUrl"]) ? JsonUtil.Str(obj["baseUrl"]).Trim()
                    : JsonUtil.Truthy(obj["serverUrl"]) ? JsonUtil.Str(obj["serverUrl"]).Trim()
                    : JsonUtil.Truthy(obj["base"]) ? JsonUtil.Str(obj["base"]).Trim()
                    : "";
            }
            else
            {
                continue;
            }
            if (baseUrl.Length == 0) continue;
            var key = rawKey.ToLowerInvariant();
            if (v2Keys.Contains(key) && !key.EndsWith("v2", StringComparison.Ordinal)) continue;
            if (!keys.Contains(key) && key.EndsWith("v2", StringComparison.Ordinal) &&
                keys.Contains(key[..^2]))
            {
                key = key[..^2];
            }
            if (!keys.Contains(key))
            {
                unmatched++;
                continue;
            }
            items[key] = baseUrl;
        }

        var matches = new JsonArray();
        foreach (var (key, baseUrl) in items.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string current;
            if (CimocRules.All.TryGetValue(key, out var builtin))
            {
                var overrideBase = (overrides[key] as JsonObject) is { } ov ? JsonUtil.Str(ov["base"]) : "";
                current = overrideBase.Length > 0 ? overrideBase : JsonUtil.Str(builtin["base"]);
            }
            else
            {
                var rule = rules.FirstOrDefault(existing =>
                    JsonUtil.Str(existing["key"]).ToLowerInvariant() == key);
                current = rule is null ? "" : JsonUtil.Str(rule["base"]);
            }
            if (current.Length == 0 || baseUrl.Length == 0 || baseUrl == current) continue;
            matches.Add(new JsonObject
            {
                ["key"] = key,
                ["name"] = names.GetValueOrDefault(key, key),
                ["base"] = baseUrl,
                ["old_base"] = current,
                ["applied"] = false,
            });
        }

        var pendingData = new JsonObject();
        foreach (var match in matches.OfType<JsonObject>())
        {
            pendingData[JsonUtil.Str(match["key"])] = JsonUtil.Str(match["base"]);
        }

        var subs = Load();
        foreach (var sub in subs)
        {
            if (JsonUtil.Str(sub["url"]) != url) continue;
            sub["last_sync"] = NowSeconds();
            sub["count"] = matches.Count;
            sub["unmatched"] = unmatched;
            sub["pending"] = new JsonObject
            {
                ["ts"] = NowSeconds(),
                ["data"] = pendingData,
                ["matches"] = matches.DeepClone(),
            };
            var status = matches.Count > 0
                ? $"已拉取({matches.Count} 个可修正,待应用)"
                : "已同步(当前内置源地址均为最新)";
            if (unmatched > 0) status += $",{unmatched} 个表内其它源未收录(已忽略)";
            sub["status"] = status;
            break;
        }
        Save(subs);
        return new JsonObject
        {
            ["ok"] = true,
            ["count"] = matches.Count,
            ["unmatched"] = unmatched,
            ["pending"] = true,
            ["matches"] = matches,
        };
    }

    public BaseApplyResult ApplyBase(string url, JsonArray keys)
    {
        var sub = Find(url);
        if (sub is null) return new BaseApplyResult(false, 0, "未找到该订阅");
        var pending = sub["pending"] as JsonObject;
        var pend = pending?["data"] as JsonObject;
        if (pend is null || pend.Count == 0)
        {
            return new BaseApplyResult(false, 0, "请先刷新该订阅,再选择要应用的源");
        }
        var ovs = _sources.LoadBaseOverrides();
        var rules = _sources.LoadCustomSources();
        var applied = 0;
        foreach (var keyNode in keys)
        {
            var key = JsonUtil.Str(keyNode);
            var k = key.Trim().ToLowerInvariant();
            if (k.Length == 0 || pend[k] is null || !JsonUtil.Truthy(pend[k])) continue;
            var baseUrl = JsonUtil.Str(pend[k]);
            if (ComicSources.CimocRuleKeys.Contains(k))
            {
                var current = ovs[k] as JsonObject;
                if ((current is null ? "" : JsonUtil.Str(current["base"])) == baseUrl) continue;
                ovs[k] = new JsonObject
                {
                    ["base"] = baseUrl,
                    ["ts"] = NowSeconds(),
                    ["sub"] = url,
                };
                applied++;
                continue;
            }
            foreach (var rule in rules)
            {
                if (JsonUtil.Str(rule["key"]).ToLowerInvariant() != k) continue;
                if (JsonUtil.Str(rule["base"]) == baseUrl) continue;
                rule["base"] = baseUrl;
                applied++;
            }
        }
        if (ovs.Count > 0) _sources.SaveBaseOverrides(ovs);
        if (rules.Count > 0) _sources.SaveCustomSources(rules);
        var subs = Load();
        foreach (var item in subs)
        {
            if (JsonUtil.Str(item["url"]) != url) continue;
            item["last_sync"] = NowSeconds();
            item["count"] = applied;
            item["pending"] = null;
            item["status"] = $"已同步({applied} 个地址修正)";
            break;
        }
        Save(subs);
        return new BaseApplyResult(true, applied, "");
    }

    private List<JsonObject>? TryLoad()
    {
        try
        {
            if (!File.Exists(_paths.ComicSubsPath)) return null;
            var node = JsonNode.Parse(File.ReadAllText(_paths.ComicSubsPath));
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
        return null;
    }

    private List<JsonObject> BuildDefaults()
    {
        var added = NowSeconds();
        var subs = new List<JsonObject>();
        foreach (var (name, url, remark) in DefaultDefinitions())
        {
            subs.Add(new JsonObject
            {
                ["name"] = name,
                ["url"] = url,
                ["file"] = "",
                ["remark"] = remark,
                ["resolved"] = url,
                ["added"] = added,
                ["last_sync"] = null,
                ["status"] = "未同步",
                ["count"] = 0,
            });
        }
        return subs;
    }

    private static (string Name, string Url, string Remark)[] DefaultDefinitions() => new[]
    {
        ("Cimoc 地址修正·国服1", "https://miuscapp.com/cimoc/sourceBaseUrl.json",
            "sourceBaseUrl 修正表(国内镜像)"),
        ("Cimoc 地址修正·国服2", "http://www.cimoc.top/cimoc/sourc/master/raw/sourceBaseUrl.json",
            "sourceBaseUrl 修正表(国内镜像)"),
        ("Cimoc 地址修正·国服3", "https://raw.gitcode.com/Haleydutest/cupdate/raw/main/sourceBaseUrl.json",
            "sourceBaseUrl 修正表(国内镜像)"),
        ("Cimoc 地址修正·海外", OverseasMirrorUrl,
            "sourceBaseUrl 修正表(海外上游 GitHub 镜像, raw.githubusercontent 不可直连)"),
        ("Cimoc 地址修正·修复版", RepairedUrl,
            "GitHub 1074655144/cimoc-source 修复版(批量替换失效域名, jsDelivr 镜像)"),
        ("Cimoc 地址修正·社区维护", CommunityUrl,
            "GitHub qzj1472/Venera-Cimoc-ziyong 每日刷新配置(jsDelivr 镜像)"),
        ("Cimoc 地址修正·最新合集", LatestCollectionUrl,
            "GitHub PFPT/CimocPlus 最新 sourceBaseUrl(157 源, jsDelivr 镜像)"),
    };

    private const string LegacyOverseasUrl =
        "https://raw.githubusercontent.com/haleydu-test/cimocUpdate/main/sourceBaseUrl.json";
    private const string OverseasMirrorUrl =
        "https://cdn.jsdmirror.com/gh/haleydu-test/cimocUpdate@main/sourceBaseUrl.json";
    private const string RepairedUrl =
        "https://cdn.jsdmirror.com/gh/1074655144/cimoc-source@main/sourceBaseUrl.full.json";
    private const string CommunityUrl =
        "https://cdn.jsdmirror.com/gh/qzj1472/Venera-Cimoc-ziyong@main/cimoc/sourceBaseUrl.json";
    private const string LatestCollectionUrl =
        "https://cdn.jsdmirror.com/gh/PFPT/CimocPlus@main/app/src/main/assets/sourceBaseUrl.json";

    /// <summary>
    /// 旧数据兼容：海外订阅原直链(raw.githubusercontent)在国内不可达，迁移到 GitHub jsDelivr 镜像；
    /// 同时为旧默认订阅补入新增的 GitHub 修复版/社区维护/最新合集订阅（只按 URL 去重，保留用户自建订阅）。
    /// </summary>
    private static bool UpgradeDefaults(List<JsonObject> subs)
    {
        var changed = false;
        var hasLegacy = false;
        foreach (var sub in subs)
        {
            if (JsonUtil.Str(sub["url"]) != LegacyOverseasUrl) continue;
            hasLegacy = true;
            sub["url"] = OverseasMirrorUrl;
            sub["resolved"] = OverseasMirrorUrl;
            sub["remark"] = "sourceBaseUrl 修正表(海外上游 GitHub 镜像, raw.githubusercontent 不可直连)";
            sub["last_sync"] = null;
            sub["status"] = "未同步";
            sub["count"] = 0;
            sub["unmatched"] = 0;
            sub["pending"] = null;
            changed = true;
        }
        if (!hasLegacy) return changed;

        var existing = new HashSet<string>(
            subs.Select(sub => JsonUtil.Str(sub["url"])), StringComparer.Ordinal);
        var added = NowSeconds();
        foreach (var (name, url, remark) in DefaultDefinitions())
        {
            if (url is not (RepairedUrl or CommunityUrl or LatestCollectionUrl)) continue;
            if (!existing.Add(url)) continue;
            subs.Add(new JsonObject
            {
                ["name"] = name,
                ["url"] = url,
                ["file"] = "",
                ["remark"] = remark,
                ["resolved"] = url,
                ["added"] = added,
                ["last_sync"] = null,
                ["status"] = "未同步",
                ["count"] = 0,
            });
            changed = true;
        }
        return changed;
    }

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}