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
        if (host.Length == 0) return "";
        lock (_gate)
        {
            var data = LoadDict(_verifyPath);
            var now = Now();
            data[host] = new JsonObject
            {
                ["name"] = name.Length > 0 ? name : host,
                ["url"] = url,
                ["cookies"] = cookies.DeepClone(),
                ["ts"] = now,
                ["ua"] = ua.Length > 0 ? ua : DefaultUa,
                ["last_ok"] = now,
                ["last_check"] = now,
                ["status"] = "valid",
                ["error"] = "",
            };
            AtomicDump(_verifyPath, data);
            // 保存成功即把同一站点(含父子域/子域)的待验证项清掉，避免列表里重复挂着
            ClearPendingCore(host);
        }
        return host;
    }

    private static bool HostMatches(string left, string right) =>
        left.Length > 0 && right.Length > 0 &&
        (left == right || left.EndsWith("." + right, StringComparison.Ordinal) ||
         right.EndsWith("." + left, StringComparison.Ordinal));

    private static bool RecordActive(JsonObject record, double now)
    {
        if (record["cookies"] is not JsonArray cookies || cookies.Count == 0) return false;
        if (now - JsonUtil.Double(record["ts"]) > Ttl) return false;
        return !string.Equals(JsonUtil.Str(record["status"]), "invalid", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Host, JsonObject Record)? FindRecord(JsonObject data, string url, bool requireActive = true)
    {
        var host = HostOf(url);
        if (host.Length == 0) return null;
        var now = Now();
        if (data[host] is JsonObject exact && (!requireActive || RecordActive(exact, now)))
        {
            return (host, exact);
        }
        foreach (var (key, value) in data)
        {
            if (value is not JsonObject record) continue;
            var recordHost = key.ToLowerInvariant();
            var matched = HostMatches(recordHost, host);
            if (!matched && record["cookies"] is JsonArray cookies)
            {
                foreach (var node in cookies)
                {
                    if (node is not JsonObject cookie) continue;
                    var domain = JsonUtil.Str(cookie["domain"]).Trim().TrimStart('.').ToLowerInvariant();
                    if (domain.Length > 0 && HostMatches(host, domain))
                    {
                        matched = true;
                        break;
                    }
                }
            }
            if (!matched) continue;
            if (requireActive && !RecordActive(record, now)) continue;
            return (recordHost, record);
        }
        return null;
    }

    /// <summary>按 URL 域名（含 cookie domain/父子域回退）取验证 cookies；返回 (cookie 列表, 验证时 UA) 或 null。</summary>
    public (JsonArray Cookies, string Ua)? GetCookies(string url)
    {
        var data = LoadDict(_verifyPath);
        var found = FindRecord(data, url);
        if (found is null) return null;
        var record = found.Value.Record;
        if (record["cookies"] is not JsonArray cookies || cookies.Count == 0) return null;
        var ua = JsonUtil.Str(record["ua"]);
        return (cookies, ua.Length > 0 ? ua : DefaultUa);
    }

    /// <summary>验证 cookies 在一次真实请求中成功使用：刷新最近有效时间。</summary>
    public void MarkUsedOk(string url)
    {
        lock (_gate)
        {
            var data = LoadDict(_verifyPath);
            var found = FindRecord(data, url, requireActive: false);
            if (found is null) return;
            var record = found.Value.Record;
            var now = Now();
            record["last_ok"] = now;
            record["last_check"] = now;
            record["status"] = "valid";
            record["error"] = "";
            AtomicDump(_verifyPath, data);
        }
    }

    /// <summary>批量实测已保存的验证 cookies；失效的标 invalid 并重新进入待验证列表。</summary>
    public JsonObject CheckAll(Func<string, JsonArray, string, (bool Ok, string Error)> probe)
    {
        var snapshot = new List<(string Host, string Url, string Name, JsonArray Cookies, string Ua)>();
        lock (_gate)
        {
            foreach (var (host, value) in LoadDict(_verifyPath))
            {
                if (value is not JsonObject record) continue;
                if (record["cookies"] is not JsonArray cookies || cookies.Count == 0) continue;
                var url = JsonUtil.Str(record["url"]);
                if (url.Length == 0) url = $"https://{host}/";
                var ua = JsonUtil.Str(record["ua"]);
                snapshot.Add((host, url, JsonUtil.Str(record["name"]) is { Length: > 0 } name ? name : host,
                    (JsonArray)cookies.DeepClone(), ua.Length > 0 ? ua : DefaultUa));
            }
        }
        var results = new List<(string Host, string Url, string Name, bool Ok, string Error)>();
        foreach (var item in snapshot)
        {
            bool ok;
            var error = "";
            try
            {
                (ok, error) = probe(item.Url, item.Cookies, item.Ua);
            }
            catch (Exception ex)
            {
                ok = false;
                error = ex.Message;
            }
            results.Add((item.Host, item.Url, item.Name, ok, ok ? "" : error));
        }
        var now = Now();
        var okCount = 0;
        var badCount = 0;
        var resultArray = new JsonArray();
        var failed = new List<(string Url, string Name, string Error)>();
        lock (_gate)
        {
            var data = LoadDict(_verifyPath);
            foreach (var item in results)
            {
                if (item.Ok) okCount++;
                else
                {
                    badCount++;
                    failed.Add((item.Url, item.Name, item.Error));
                }
                if (data[item.Host] is JsonObject record)
                {
                    record["last_check"] = now;
                    if (item.Ok)
                    {
                        record["last_ok"] = now;
                        record["status"] = "valid";
                        record["error"] = "";
                    }
                    else
                    {
                        record["status"] = "invalid";
                        record["error"] = item.Error.Length > 200 ? item.Error[..200] : item.Error;
                    }
                }
                resultArray.Add(new JsonObject
                {
                    ["host"] = item.Host,
                    ["ok"] = item.Ok,
                    ["error"] = item.Error,
                });
            }
            if (snapshot.Count > 0) AtomicDump(_verifyPath, data);
        }
        foreach (var item in failed) AddPending(item.Url, item.Name);
        return new JsonObject
        {
            ["checked"] = snapshot.Count,
            ["valid_count"] = okCount,
            ["invalid_count"] = badCount,
            ["results"] = resultArray,
        };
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
                Url = JsonUtil.Str(pair.Record!["url"]),
                Count = pair.Record!["cookies"] is JsonArray cookies ? cookies.Count : 0,
                Ts = JsonUtil.Double(pair.Record!["ts"]),
                LastOk = JsonUtil.Double(pair.Record!["last_ok"]) > 0
                    ? JsonUtil.Double(pair.Record!["last_ok"]) : JsonUtil.Double(pair.Record!["ts"]),
                LastCheck = JsonUtil.Double(pair.Record!["last_check"]) > 0
                    ? JsonUtil.Double(pair.Record!["last_check"]) : JsonUtil.Double(pair.Record!["ts"]),
                Status = JsonUtil.Str(pair.Record!["status"]) is { Length: > 0 } status ? status : "valid",
                Error = JsonUtil.Str(pair.Record!["error"]),
            })
            .OrderByDescending(item => item.Ts)
            .ToList();
        foreach (var item in records)
        {
            output.Add(new JsonObject
            {
                ["host"] = item.Host,
                ["name"] = item.Name,
                ["url"] = item.Url,
                ["count"] = item.Count,
                ["ts"] = item.Ts,
                ["last_ok"] = item.LastOk,
                ["last_check"] = item.LastCheck,
                ["status"] = item.Status,
                ["error"] = item.Error,
                ["expired"] = now - item.Ts > Ttl,
            });
        }
        return output;
    }

    public bool Remove(string urlOrHost)
    {
        var host = NormalizeHost(urlOrHost);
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
            .Where(pair => pair.Value is JsonObject record && RecordActive(record, now))
            .Select(pair => (Host: pair.Key.ToLowerInvariant(), Record: (JsonObject)pair.Value!))
            .ToList();
        bool Covered(string pendingHost)
        {
            foreach (var (host, record) in verified)
            {
                if (HostMatches(host, pendingHost)) return true;
                if (record["cookies"] is not JsonArray cookies) continue;
                foreach (var node in cookies)
                {
                    if (node is not JsonObject cookie) continue;
                    var domain = JsonUtil.Str(cookie["domain"]).Trim().TrimStart('.').ToLowerInvariant();
                    if (domain.Length > 0 && HostMatches(pendingHost, domain)) return true;
                }
            }
            return false;
        }
        var items = new List<(string Host, string Name, string Url, double Ts)>();
        foreach (var pair in LoadDict(_pendingPath))
        {
            if (Covered(pair.Key.ToLowerInvariant())) continue;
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

    private static string NormalizeHost(string value)
    {
        var raw = (value ?? "").Trim();
        if (raw.Length == 0) return "";
        if (raw.Contains("://", StringComparison.Ordinal) || raw.Contains('/', StringComparison.Ordinal))
        {
            var parsed = HostOf(raw);
            if (parsed.Length > 0) return parsed;
        }
        return raw.TrimStart('.').ToLowerInvariant();
    }

    /// <summary>调用方需持 _gate。</summary>
    private bool ClearPendingCore(string hostOrUrl)
    {
        var host = NormalizeHost(hostOrUrl);
        if (host.Length == 0) return false;
        var data = LoadDict(_pendingPath);
        var removed = false;
        foreach (var key in data.Select(pair => pair.Key).ToList())
        {
            if (key.Equals(host, StringComparison.OrdinalIgnoreCase) || HostMatches(key.ToLowerInvariant(), host))
            {
                data.Remove(key);
                removed = true;
            }
        }
        if (removed) AtomicDump(_pendingPath, data);
        return removed;
    }

    public bool ClearPending(string hostOrUrl)
    {
        lock (_gate)
        {
            return ClearPendingCore(hostOrUrl);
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