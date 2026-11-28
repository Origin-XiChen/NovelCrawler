using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Reading;

namespace NovelCrawler.Backend.Mobile;

/// <summary>手机配对与访问令牌（与 novel/mobile_auth.py 同语义）：一次性配对码换长期 Bearer token。</summary>
public sealed class MobileAuth
{
    public const int ApiVersion = 1;
    private const int PairTtl = 300;
    private const int MaxPairAttempts = 5;
    private const int MaxFails = 12;
    private const int FailWindow = 600;
    private const int OnlineWindow = 300;

    private static readonly Regex DeviceIdRe = new("^[A-Za-z0-9_-]{8,64}$", RegexOptions.Compiled);
    private static readonly Regex CodeRe = new("^[0-9]{6}$", RegexOptions.Compiled);
    private static readonly Regex ControlChars = new("[\\x00-\\x1f\\x7f]", RegexOptions.Compiled);

    private sealed class PairSession
    {
        public double Expires;
        public int Attempts;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, PairSession> _pairs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<double>> _fails = new(StringComparer.Ordinal);
    private readonly BackendPaths _paths;

    public MobileAuth(BackendPaths paths) => _paths = paths;

    private string DevicesPath => Path.Combine(_paths.DataDir, "mobile_devices.json");

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static bool FixedEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];

    private static bool ValidId(string deviceId) => DeviceIdRe.IsMatch(deviceId);

    private static string CleanName(string? name)
    {
        var text = ControlChars.Replace(name ?? "", "").Trim();
        if (text.Length > 40) text = text[..40];
        return text.Length == 0 ? "手机" : text;
    }

    private JsonObject LoadUnlocked()
    {
        var data = JsonFiles.ReadObject(DevicesPath);
        var devices = new JsonArray();
        if (data["devices"] is JsonArray existing)
        {
            foreach (var node in existing)
            {
                if (node is not JsonObject device) continue;
                if (JsonUtil.Str(device["id"]).Length == 0) continue;
                if (JsonUtil.Str(device["token_hash"]).Length == 0) continue;
                devices.Add(device.DeepClone());
            }
        }
        data["version"] = 1;
        data["devices"] = devices;
        return data;
    }

    private void SaveUnlocked(JsonObject data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DevicesPath) ?? ".");
        JsonFiles.Write(DevicesPath, data, indented: true);
    }

    public static JsonObject PublicDevice(JsonObject device, double now)
    {
        var lastSeen = JsonUtil.Double(device["last_seen"]);
        var name = JsonUtil.Str(device["name"]);
        if (name.Length == 0) name = "手机";
        return new JsonObject
        {
            ["id"] = JsonUtil.Str(device["id"]),
            ["name"] = name,
            ["created"] = (long)JsonUtil.Double(device["created"]),
            ["last_seen"] = (long)lastSeen,
            ["last_ip"] = JsonUtil.Str(device["last_ip"]),
            ["online"] = now - lastSeen < OnlineWindow,
        };
    }

    private void PrunePairsUnlocked(double now)
    {
        var expired = _pairs.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToList();
        foreach (var code in expired) _pairs.Remove(code);
    }

    private void RecordFailUnlocked(string ip, double now)
    {
        var bucket = (_fails.TryGetValue(ip, out var list) ? list : new List<double>())
            .Where(t => now - t < FailWindow)
            .ToList();
        bucket.Add(now);
        if (bucket.Count > MaxFails) bucket = bucket.Skip(bucket.Count - MaxFails).ToList();
        _fails[ip] = bucket;
    }

    private string NewCodeUnlocked()
    {
        while (true)
        {
            var code = (RandomNumberGenerator.GetInt32(900000) + 100000).ToString();
            if (!_pairs.ContainsKey(code)) return code;
        }
    }

    public JsonObject StartPair(string serverName, string baseUrl, IReadOnlyList<string>? candidates = null,
        string pin = "", string ssh = "", string sshPassword = "")
    {
        var now = NowSeconds();
        const int ttl = PairTtl;
        string code;
        lock (_gate)
        {
            PrunePairsUnlocked(now);
            code = NewCodeUnlocked();
            _pairs[code] = new PairSession { Expires = now + ttl };
        }
        var basePart = (baseUrl ?? "").TrimEnd('/');
        var qName = PyPath.Quote(string.IsNullOrEmpty(serverName) ? "NovelCrawler" : serverName);
        var uri = $"{basePart}/m?pair={code}&v=1&name={qName}";
        var alts = new List<string>();
        foreach (var item in (candidates ?? Array.Empty<string>()).Take(6))
        {
            var text = (item ?? "").Trim();
            if (text.Length == 0) continue;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed)) continue;
            var scheme = parsed.Scheme.ToLowerInvariant();
            if (scheme != "http" && scheme != "https") continue;
            var authority = parsed.Authority;
            if (authority.Length == 0) continue;
            if ($"{scheme}://{authority}" != basePart) alts.Add(authority);
        }
        if (alts.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var uniq = alts.Where(seen.Add).Take(4).ToList();
            uri += "&alt=" + PyPath.Quote(string.Join(",", uniq), ",:");
        }
        pin = (pin ?? "").Trim();
        if (pin.Length > 0) uri += "&pin=" + PyPath.Quote(pin, "");
        ssh = (ssh ?? "").Trim();
        if (ssh.Length > 0)
        {
            uri += "&ssh=" + PyPath.Quote(ssh, "@:");
            if (!string.IsNullOrEmpty(sshPassword)) uri += "&sshp=" + PyPath.Quote(sshPassword, "");
        }
        var legacy = $"{basePart}/mobile?pair={code}&v=1&name={qName}";
        return new JsonObject
        {
            ["ok"] = true,
            ["code"] = code,
            ["ttl"] = ttl,
            ["expires_at"] = (long)(now + ttl),
            ["uri"] = uri,
            ["legacy_uri"] = legacy,
            ["api"] = ApiVersion,
            ["pin"] = pin,
            ["ssh"] = ssh,
            ["ssh_password"] = sshPassword ?? "",
        };
    }

    public static JsonObject Fail(string error, int status) => new()
    {
        ["ok"] = false,
        ["error"] = error,
        ["status"] = status,
    };

    public (JsonObject Body, int Status) ConfirmPair(string code, string deviceId, string deviceName,
        string remoteIp, string userAgent)
    {
        code = (code ?? "").Trim();
        deviceId = (deviceId ?? "").Trim();
        var ip = remoteIp ?? "";
        if (!CodeRe.IsMatch(code)) return (Fail("配对码格式不正确", 400), 400);
        if (!ValidId(deviceId)) return (Fail("设备标识不合法", 400), 400);

        var now = NowSeconds();
        lock (_gate)
        {
            var recent = (_fails.TryGetValue(ip, out var list) ? list : new List<double>())
                .Where(t => now - t < FailWindow)
                .ToList();
            _fails[ip] = recent;
            if (recent.Count >= MaxFails) return (Fail("尝试次数过多，请稍后再试", 429), 429);
            PrunePairsUnlocked(now);
            if (!_pairs.TryGetValue(code, out var session))
            {
                RecordFailUnlocked(ip, now);
                return (Fail("配对码无效或已过期", 401), 401);
            }
            if (session.Attempts >= MaxPairAttempts)
            {
                _pairs.Remove(code);
                RecordFailUnlocked(ip, now);
                return (Fail("配对码已失效，请重新生成", 401), 401);
            }

            var token = NewToken();
            var entry = new JsonObject
            {
                ["id"] = deviceId,
                ["name"] = CleanName(deviceName),
                ["token_hash"] = Hash(token),
                ["created"] = (long)now,
                ["last_seen"] = (long)now,
                ["last_ip"] = ip,
                ["ua"] = Truncate(userAgent ?? "", 160),
            };
            var data = LoadUnlocked();
            var devices = new JsonArray();
            if (data["devices"] is JsonArray existing)
            {
                foreach (var node in existing)
                {
                    if (node is JsonObject device && JsonUtil.Str(device["id"]) == deviceId) continue;
                    devices.Add(node?.DeepClone());
                }
            }
            devices.Add(entry.DeepClone());
            data["devices"] = devices;
            try
            {
                SaveUnlocked(data);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (Fail($"保存配对信息失败: {ex.Message}", 500), 500);
            }
            _pairs.Remove(code);
            _fails.Remove(ip);
            return (new JsonObject
            {
                ["ok"] = true,
                ["token"] = token,
                ["device"] = PublicDevice(entry, now),
                ["api"] = ApiVersion,
            }, 200);
        }
    }

    private static string NewToken()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>校验 Bearer token，成功返回设备公开信息并刷新最后在线时间。</summary>
    public JsonObject? VerifyToken(string token, string remoteIp, string userAgent)
    {
        token = (token ?? "").Trim();
        if (token.Length < 20 || token.Length > 200) return null;
        var digest = Hash(token);
        var now = NowSeconds();
        lock (_gate)
        {
            var data = LoadUnlocked();
            if (data["devices"] is not JsonArray devices) return null;
            foreach (var node in devices)
            {
                if (node is not JsonObject device) continue;
                var stored = JsonUtil.Str(device["token_hash"]);
                if (stored.Length == 0 || !FixedEquals(digest, stored)) continue;
                if (now - JsonUtil.Double(device["last_seen"]) > 30)
                {
                    device["last_seen"] = (long)now;
                    device["last_ip"] = string.IsNullOrEmpty(remoteIp)
                        ? JsonUtil.Str(device["last_ip"])
                        : remoteIp;
                    var ua = Truncate(userAgent ?? "", 160);
                    if (ua.Length > 0) device["ua"] = ua;
                    try
                    {
                        SaveUnlocked(data);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 刷新失败不影响鉴权结果
                    }
                }
                return PublicDevice(device, now);
            }
            return null;
        }
    }

    public JsonArray ListDevices()
    {
        var now = NowSeconds();
        JsonArray items;
        lock (_gate)
        {
            var data = LoadUnlocked();
            items = new JsonArray();
            if (data["devices"] is JsonArray devices)
            {
                foreach (var node in devices)
                {
                    if (node is not JsonObject device) continue;
                    items.Add(PublicDevice(device, now));
                }
            }
        }
        var sorted = items.OfType<JsonObject>()
            .Select((item, index) => (item, index))
            .OrderByDescending(pair => JsonUtil.Double(pair.item["last_seen"]))
            .ThenBy(pair => pair.index)
            .Select(pair => pair.item)
            .ToList();
        var result = new JsonArray();
        // 节点仍挂在 items 上，直接 Add 会抛「node already has a parent」
        foreach (var item in sorted) result.Add(item.DeepClone());
        return result;
    }

    public bool Revoke(string deviceId)
    {
        deviceId = (deviceId ?? "").Trim();
        if (deviceId.Length == 0) return false;
        lock (_gate)
        {
            var data = LoadUnlocked();
            if (data["devices"] is not JsonArray devices) return false;
            var before = devices.Count;
            var rest = new JsonArray();
            foreach (var node in devices)
            {
                if (node is JsonObject device && JsonUtil.Str(device["id"]) == deviceId) continue;
                rest.Add(node?.DeepClone());
            }
            if (rest.Count == before) return false;
            data["devices"] = rest;
            SaveUnlocked(data);
            return true;
        }
    }

    public int RevokeAll()
    {
        lock (_gate)
        {
            var data = LoadUnlocked();
            if (data["devices"] is not JsonArray devices) return 0;
            var count = devices.Count;
            if (count > 0)
            {
                data["devices"] = new JsonArray();
                SaveUnlocked(data);
            }
            return count;
        }
    }
}