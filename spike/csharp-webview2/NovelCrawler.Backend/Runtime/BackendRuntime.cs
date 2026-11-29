using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Mobile;
using NovelCrawler.Backend.Network;
using NovelCrawler.Backend.Ssh;
using NovelCrawler.Backend.Tls;

namespace NovelCrawler.Backend.Runtime;

/// <summary>进程级运行时：主端口、TLS 热启停、地址缓存。对应 gui_server 的模块级单例。</summary>
public sealed class BackendRuntime : IAsyncDisposable
{
    private const double LanCacheSeconds = 30;

    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;
    private readonly object _gate = new();
    private HttpsTerminator? _https;
    private JsonObject? _lanCache;
    private double _lanCacheAt;

    public int BasePort { get; }

    /// <summary>HTTP 主监听的实际绑定地址（ApiDev 为回环，生产为 0.0.0.0）。</summary>
    public string HttpBindHost { get; }

    public TlsStore Tls { get; }

    public SshdService Sshd { get; }

    public TunnelManager Tunnel { get; }

    public WrtcManager Wrtc { get; }

    public SignalBus Signal { get; }

    public CamScanner Cam { get; }

    public BackendRuntime(BackendPaths paths, int basePort, string httpBindHost = "127.0.0.1")
    {
        _paths = paths;
        _config = new ConfigStore(paths);
        BasePort = basePort;
        HttpBindHost = httpBindHost;
        Tls = new TlsStore(paths);
        Sshd = new SshdService(paths, _config);
        Tunnel = new TunnelManager();
        Wrtc = new WrtcManager(_config);
        Signal = new SignalBus();
        Cam = new CamScanner();
    }

    public string HttpsBindHost
    {
        get
        {
            try
            {
                return JsonUtil.Truthy(_config.LoadSettings()["lan_access"]) ? "0.0.0.0" : "127.0.0.1";
            }
            catch (Exception)
            {
                return "0.0.0.0";
            }
        }
    }

    public bool HttpsEnabled
    {
        get
        {
            try
            {
                return JsonUtil.Truthy(_config.LoadSettings()["https_enabled"]);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public bool HttpsOnly
    {
        get
        {
            try
            {
                return JsonUtil.Truthy(_config.LoadSettings()["https_only"]);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public bool HttpsListening
    {
        get
        {
            lock (_gate) return _https is not null;
        }
    }

    /// <summary>开启 HTTPS 时返回本机 CA 的短指纹（写进配对二维码给手机固定）。</summary>
    public string TlsPin()
    {
        if (!HttpsEnabled) return "";
        try
        {
            return Tls.Pin();
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>按当前设置启用/停用 HTTPS 监听；返回是否正在监听。</summary>
    public async Task<bool> ApplyTlsRuntimeAsync()
    {
        if (!HttpsEnabled)
        {
            await StopTlsAsync();
            return false;
        }
        if (HttpsListening) return true;
        return await StartTlsAsync();
    }

    private async Task<bool> StartTlsAsync()
    {
        var hosts = new List<string>();
        try
        {
            hosts = NetInfo.LocalIps();
        }
        catch (Exception)
        {
        }
        var info = Tls.Ensure(hosts);
        if (!JsonUtil.Truthy(info["ok"]))
        {
            Console.Error.WriteLine($"  HTTPS 启动失败: {JsonUtil.Str(info["error"])}");
            return false;
        }
        var port = BasePort + 1;
        var bindHost = HttpsBindHost;
        var terminator = HttpsTerminator.Start(_paths.ServerCertPath, _paths.ServerKeyPath, _paths.CaCertPath,
            bindHost, port, BasePort, out var error);
        if (terminator is null)
        {
            Console.Error.WriteLine($"  {error}");
            return false;
        }
        lock (_gate)
        {
            if (_https is null)
            {
                _https = terminator;
                return true;
            }
        }
        await terminator.DisposeAsync();
        return true;
    }

    private async Task StopTlsAsync()
    {
        HttpsTerminator? terminator;
        lock (_gate)
        {
            terminator = _https;
            _https = null;
        }
        if (terminator is not null) await terminator.DisposeAsync();
    }

    /// <summary>请求是否经本进程的 HTTPS 终止器转发（仅回环来源可信）。</summary>
    public static bool IsTlsForwarded(HttpContext context)
    {
        if (!IsLoopback(context.Connection.RemoteIpAddress)) return false;
        return context.Request.Headers["X-NC-TLS"].ToString() == "1";
    }

    public bool TryGetLanCache(double now, out JsonObject data)
    {
        lock (_gate)
        {
            if (_lanCache is not null && now - _lanCacheAt < LanCacheSeconds)
            {
                data = _lanCache;
                return true;
            }
        }
        data = new JsonObject();
        return false;
    }

    public void SetLanCache(JsonObject data, double now)
    {
        lock (_gate)
        {
            _lanCache = data;
            _lanCacheAt = now;
        }
    }

    public void InvalidateLanCache()
    {
        lock (_gate)
        {
            _lanCache = null;
        }
    }

    /// <summary>按当前设置启停内建 SSH 服务端（对应 Python apply_sshd_runtime）。</summary>
    public JsonObject ApplySshdRuntime() => Sshd.Apply(BasePort);

    /// <summary>按配置自动拉起隧道客户端（对应 Python start_remote_services）。</summary>
    public void StartTunnelAutostart()
    {
        JsonObject cfg;
        try
        {
            cfg = _config.LoadSettings();
        }
        catch (Exception)
        {
            return;
        }
        if (!JsonUtil.Truthy(cfg["tunnel_autostart"]) || !JsonUtil.Truthy(cfg["tunnel_cmd"])) return;
        Tunnel.Start(JsonUtil.Str(cfg["tunnel_cmd"]),
            TunnelManager.ParseArgs(JsonUtil.Str(cfg["tunnel_args"])),
            JsonUtil.Str(cfg["tunnel_url_regex"]));
    }

    public async ValueTask DisposeAsync()
    {
        Signal.Stop();
        Cam.Stop();
        Wrtc.Dispose();
        await StopTlsAsync();
        Sshd.Dispose();
        Tunnel.Dispose();
    }

    private static bool IsLoopback(IPAddress? address)
    {
        if (address is null) return false;
        if (IPAddress.IsLoopback(address)) return true;
        return address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4());
    }
}