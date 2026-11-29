using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Mobile;

namespace NovelCrawler.Backend.Network;

/// <summary>热点/无线环境检测（与 novel/hotspot.py 同语义，5 秒缓存）。</summary>
public static class Hotspot
{
    public const string HotspotNet = "192.168.137.";
    public const string HotspotGw = HotspotNet + "1";

    private static readonly Regex SsidRe =
        new(@"^\s*SSID\s*[:：]\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex StateRe =
        new(@"^\s*(?:State|状态|Stato|État)\s*[:：]\s*(.+?)\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static readonly object Gate = new();
    private static JsonObject? _cache;
    private static double _cacheAt;

    private const double CacheTtl = 5.0;

    public static JsonObject Detect(bool force = false)
    {
        var now = JsonUtil.NowSeconds();
        lock (Gate)
        {
            if (_cache is not null && !force && now - _cacheAt < CacheTtl) return _cache;
        }

        var ips = NetInfo.LocalIps();
        var hotspotIps = ips.Where(ip => ip.StartsWith(HotspotNet, StringComparison.Ordinal)).ToList();
        var adapters = NetInfo.AdaptersJson();
        var wifiSsid = "";
        var wifiState = "";
        try
        {
            var output = NetshWlan();
            var ssid = SsidRe.Match(output);
            if (ssid.Success) wifiSsid = ssid.Groups[1].Value.Trim();
            var state = StateRe.Match(output);
            if (state.Success) wifiState = state.Groups[1].Value.Trim();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }

        var data = new JsonObject
        {
            ["hotspot_on"] = hotspotIps.Count > 0,
            ["hotspot_ips"] = ToJsonArray(hotspotIps),
            ["hotspot_gw"] = HotspotGw,
            ["wifi_ssid"] = wifiSsid,
            ["wifi_state"] = wifiState,
            ["ips"] = ToJsonArray(ips),
            ["primary_ip"] = ips.Count > 0 ? ips[0] : "",
            ["adapters"] = adapters,
        };
        lock (Gate)
        {
            _cache = data;
            _cacheAt = now;
        }
        return data;
    }

    public static string BestLanIp()
    {
        var detected = Detect();
        var hotspotIps = detected["hotspot_ips"] as JsonArray;
        if (JsonUtil.Truthy(detected["hotspot_on"]) && hotspotIps is { Count: > 0 })
        {
            return JsonUtil.Str(hotspotIps[0]);
        }
        var best = NetInfo.BestIp();
        if (best.Length > 0 && best != "127.0.0.1") return best;
        var primary = JsonUtil.Str(detected["primary_ip"]);
        return primary.Length > 0 ? primary : "127.0.0.1";
    }

    private static string NetshWlan()
    {
        var startInfo = new ProcessStartInfo("netsh", "wlan show interfaces")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        using var process = Process.Start(startInfo);
        if (process is null) return "";
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        if (!process.WaitForExit(5000))
        {
            try
            {
                process.Kill();
            }
            catch (Exception)
            {
            }
            return "";
        }
        return output;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var result = new JsonArray();
        foreach (var value in values) result.Add(value);
        return result;
    }
}