using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Verify;

/// <summary>验证中心 cookie 管理，对齐 novel/verify.py（verify_cookies.json / verify_pending.json）。</summary>
public sealed class VerifyStore
{
    public const double Ttl = 7 * 24 * 3600;

    public const string DefaultUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        IndentSize = 1,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex TabSplitRe = new("^([^\\s=;]+)\\t+([^\\t\\n]+)", RegexOptions.Compiled);
    private static readonly Regex SpaceSplitRe = new("^([^\\s=;]+) {1,}([^\\s=;]+)$", RegexOptions.Compiled);
    private static readonly Regex LineBreakRe = new("\\r\\n|\\r|\\n|\\v|\\f|\\u001c|\\u001d|\\u001e|\\u0085|\\u2028|\\u2029",
        RegexOptions.Compiled);

    private static readonly string[] CookieHintWords =
        { "user-agent", "accept", "referer", "cookie", "host", "sec-", "authorization" };

    private readonly object _gate = new();
    private readonly string _verifyPath;
    private readonly string _pendingPath;

    public VerifyStore(string verifyPath, string pendingPath)
    {
        _verifyPath = verifyPath;
        _pendingPath = pendingPath;
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static string HostOf(string url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) return "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
        {
            return uri.Host.ToLowerInvariant();
        }
        if (url.StartsWith("//", StringComparison.Ordinal))
        {
            var rest = url[2..];
            var cut = rest.IndexOfAny(new[] { '/', '?', '#' });
            var host = cut >= 0 ? rest[..cut] : rest;
            var colon = host.LastIndexOf(':');
            if (colon >= 0) host = host[..colon];
            return host.ToLowerInvariant();
        }
        return "";
    }

    private static JsonObject LoadDict(string path)
    {
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new JsonObject();
        }
    }

    private static void AtomicDump(string path, JsonObject data)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, data.ToJsonString(WriteOptions), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public string SaveCookies(string url, JsonArray cookies, string name = "", string ua = "")
    {
        if (cookies.Count == 0) return "";
        var host = HostOf(url);
        lock (_gate)
        {
            var data = LoadDict(_verifyPath);
            data[host] = new JsonObject
            {
                ["name"] = name.Length > 0 ? name : host,
                ["cookies"] = cookies.DeepClone(),
                ["ts"] = Now(),
                ["ua"] = ua.Length > 0 ? ua : DefaultUa,
            };
            AtomicDump(_verifyPath, data);
        }
        return host;
    }

    /// <summary>按 URL 域名取验证 cookies；返回 (cookie 列表, 验证时 UA) 或 null。</summary>
    public (JsonArray Cookies, string Ua)? GetCookies(string url)
    {
        var host = HostOf(url);
        var data = LoadDict(_verifyPath);
        if (data[host] is not JsonObject record) return null;
        if (record["cookies"] is not JsonArray cookies || cookies.Count == 0) return null;
        if (Now() - JsonUtil.Double(record["ts"]) > Ttl) return null;
        var ua = JsonUtil.Str(record["ua"]);
        return (cookies, ua.Length > 0 ? ua : DefaultUa);
    }

    /// <summary>Cookie 头（name=value; …），按列表顺序；无记录返回空串。</summary>
    public string CookieHeaderFor(string url)
    {
        var found = GetCookies(url);
        if (found is null) return "";
        var pairs = new List<string>();
        foreach (var node in found.Value.Cookies)
        {
            if (node is not JsonObject cookie) continue;
            var name = JsonUtil.Str(cookie["name"]);
            if (name.Length == 0) continue;
            pairs.Add(name + "=" + JsonUtil.Str(cookie["value"]));
        }
        return string.Join("; ", pairs);
    }

    public JsonArray ListVerified()
    {
        var output = new JsonArray();
        var now = Now();
        var records = LoadDict(_verifyPath)
            .Select(pair => (Host: pair.Key, Record: pair.Value as JsonObject))
            .Where(pair => pair.Record is not null)
            .Select(pair => new
            {
                pair.Host,
                Name = JsonUtil.Str(pair.Record!["name"]) is { Length: > 0 } name ? name : pair.Host,
                Count = pair.Record!["cookies"] is JsonArray cookies ? cookies.Count : 0,
                Ts = JsonUtil.Double(pair.Record!["ts"]),
            })
            .OrderByDescending(item => item.Ts)
            .ToList();
        foreach (var item in records)
        {
            output.Add(new JsonObject
            {
                ["host"] = item.Host,
                ["name"] = item.Name,
                ["count"] = item.Count,
                ["ts"] = item.Ts,
                ["expired"] = now - item.Ts > Ttl,
            });
        }
        return output;
    }

    public bool Remove(string urlOrHost)
    {
        var host = urlOrHost.Contains("://", StringComparison.Ordinal) ||
                   urlOrHost.Contains('/', StringComparison.Ordinal)
            ? HostOf(urlOrHost)
            : urlOrHost.ToLowerInvariant();
        lock (_gate)
        {
            var data = LoadDict(_verifyPath);
            if (!data.ContainsKey(host)) return false;
            data.Remove(host);
            AtomicDump(_verifyPath, data);
            return true;
        }
    }

    public string AddPending(string url, string name = "")
    {
        var host = HostOf(url);
        if (host.Length == 0) return "";
        lock (_gate)
        {
            var data = LoadDict(_pendingPath);
            data[host] = new JsonObject
            {
                ["url"] = url,
                ["name"] = name.Length > 0 ? name : host,
                ["ts"] = Now(),
            };
            AtomicDump(_pendingPath, data);
        }
        return host;
    }

    public JsonArray ListPending()
    {
        var now = Now();
        var verified = LoadDict(_verifyPath)
            .Where(pair => pair.Value is JsonObject record &&
                           now - JsonUtil.Double(record["ts"]) <= Ttl &&
                           record["cookies"] is JsonArray cookies && cookies.Count > 0)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.Ordinal);
        var items = new List<(string Host, string Name, string Url, double Ts)>();
        foreach (var pair in LoadDict(_pendingPath))
        {
            if (verified.Contains(pair.Key)) continue;
            if (pair.Value is not JsonObject record) continue;
            items.Add((
                pair.Key,
                JsonUtil.Str(record["name"]) is { Length: > 0 } name ? name : pair.Key,
                JsonUtil.Str(record["url"]),
                JsonUtil.Double(record["ts"])));
        }
        var output = new JsonArray();
        foreach (var item in items.OrderByDescending(entry => entry.Ts))
        {
            output.Add(new JsonObject
            {
                ["host"] = item.Host,
                ["name"] = item.Name,
                ["url"] = item.Url,
                ["ts"] = item.Ts,
            });
        }
        return output;
    }

    public bool ClearPending(string host)
    {
        lock (_gate)
        {
            var data = LoadDict(_pendingPath);
            if (!data.ContainsKey(host)) return false;
            data.Remove(host);
            AtomicDump(_pendingPath, data);
            return true;
        }
    }

    // ---- 手动粘贴 Cookie（免 Playwright 兜底流程） ----

    private static List<string> SplitLines(string text) =>
        LineBreakRe.Split(text).ToList();

    public static (List<JsonObject> Cookies, string Error) ParseCookieText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (new List<JsonObject>(), "请粘贴 Cookie 内容(形如 name=value; name2=value2)");
        }
        var raw = text.Trim();
        var lines = SplitLines(raw);
        if (raw.ToLowerInvariant().Contains("cookie:") && lines.Count > 0 && lines[0].Contains(':'))
        {
            var picked = new List<string>();
            foreach (var line in lines)
            {
                if (!line.Trim().ToLowerInvariant().StartsWith("cookie:", StringComparison.Ordinal)) continue;
                var colon = line.IndexOf(':');
                picked.Add(line[(colon + 1)..].Trim());
            }
            if (picked.Count > 0)
            {
                raw = string.Join("; ", picked);
            }
            else
            {
                return (new List<JsonObject>(),
                    "没找到 Cookie 行:请在 DevTools 的 Network → 请求头里复制「Cookie: …」整行");
            }
        }

        var parts = new List<string>();
        foreach (var rawLine in SplitLines(raw))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.ToLowerInvariant().StartsWith("cookie:", StringComparison.Ordinal))
            {
                line = line[(line.IndexOf(':') + 1)..].Trim();
            }
            var match = TabSplitRe.Match(line);
            if (!match.Success) match = SpaceSplitRe.Match(line);
            if (match.Success && !match.Groups[1].Value.Contains('='))
            {
                parts.Add($"{match.Groups[1].Value}={match.Groups[2].Value.Trim()}");
            }
            else
            {
                parts.AddRange(line.Split(';').Where(part => part.Trim().Length > 0));
            }
        }

        var cookies = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            if (part.Length == 0 || !part.Contains('=')) continue;
            var eq = part.IndexOf('=');
            var name = part[..eq].Trim().Trim('\'', '"');
            var value = part[(eq + 1)..].Trim().Trim('\'', '"').Trim();
            if (name.Length == 0 || seen.Contains(name)) continue;
            if (CookieHintWords.Contains(name.ToLowerInvariant())) continue;
            seen.Add(name);
            cookies.Add(new JsonObject
            {
                ["name"] = name,
                ["value"] = value,
                ["domain"] = "",
                ["path"] = "/",
            });
        }

        if (cookies.Count == 0)
        {
            return (cookies,
                "没有解析到 cookie。请复制形如 `cf_clearance=xxx; sessionid=yyy` 的内容," +
                "或 DevTools → Network → 请求头里的「Cookie: …」整行");
        }
        return (cookies, "");
    }
}