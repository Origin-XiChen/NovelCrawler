using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Comic;

public readonly record struct BaseApplyResult(bool Ok, int Count, string Error);

/// <summary>漫画订阅（地址修正表/规则直链）的存取与地址修正应用，对齐 novel/comic.py。</summary>
public sealed class ComicSubs
{
    private static readonly Regex GitHubRepo = new(@"https?://(?:www\.)?github\.com/[^/]+/[^/]+",
        RegexOptions.None);

    private static readonly Regex GitHubOwnerRepo = new(@"https?://(?:www\.)?github\.com/([^/]+)/([^/#?]+)",
        RegexOptions.None);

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
        if (stored is not null) return stored;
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

    /// <summary>GitHub 仓库/文件地址 → 书源 JSON 直链（仓库探测属 S6b，未命中路径按同一文案报错）。</summary>
    public static string ResolveRepoFile(string url, string hint)
    {
        var text = url.Trim();
        if (text.Contains("/blob/", StringComparison.Ordinal))
        {
            return text.Replace("github.com", "raw.githubusercontent.com", StringComparison.Ordinal)
                .Replace("/blob/", "/", StringComparison.Ordinal);
        }
        if (!GitHubRepo.IsMatch(text)) return text;
        if (text.EndsWith(".json", StringComparison.Ordinal)) return text;
        var match = GitHubOwnerRepo.Match(text);
        if (!match.Success) return text;
        throw new ArgumentException("仓库中未找到书源 JSON,可填写文件路径或直链");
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
        ("Cimoc 地址修正·海外", "https://raw.githubusercontent.com/haleydu-test/cimocUpdate/main/sourceBaseUrl.json",
            "sourceBaseUrl 修正表(海外备份)"),
    };

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}