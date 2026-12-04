using System.Net;
using System.Net.Sockets;
using System.Windows.Forms;
using NovelCrawler.Backend;

namespace NovelCrawler.Host;

/// <summary>
/// 启动编排：先出 splash，后台启动内置 C# 服务，主窗口首屏完成后再收起 splash。
/// 静态站点与 API 共用同一端口，TLS/SSH/WebRTC 的端口推导才能与手机端一致。
/// </summary>
internal sealed class StartupContext : ApplicationContext
{
    private readonly HostOptions _options;
    private readonly string _webRoot;
    private readonly string _iconRoot;
    private readonly string _userDataDir;
    private readonly string _dataDir;
    private readonly string _logDir;
    private readonly string _version;
    private readonly bool _packaged;
    private readonly SplashForm _splash;
    private readonly System.Windows.Forms.Timer _fallback;
    private ApiServer? _api;
    private HostForm? _form;
    private bool _splashClosed;
    private bool _cleaned;

    public StartupContext(
        HostOptions options,
        string repoRoot,
        string webRoot,
        string userDataDir,
        string dataDir,
        string logDir,
        string version,
        bool packaged)
    {
        _options = options;
        _webRoot = webRoot;
        _iconRoot = HostPaths.ResolveIconRoot(repoRoot);
        _userDataDir = userDataDir;
        _dataDir = dataDir;
        _logDir = logDir;
        _version = version;
        _packaged = packaged;

        _splash = new SplashForm();
        _splash.Show();

        // 兜底：主窗口迟迟没报 ready（WebView2 卡住等）也不能让 splash 永远挡着。
        _fallback = new System.Windows.Forms.Timer { Interval = 20000 };
        _fallback.Tick += (_, _) => CloseSplash();
        _fallback.Start();

        _splash.BeginInvoke(new Action(() => _ = InitializeAsync()));
    }

    private async Task InitializeAsync()
    {
        ApiServer? api = null;
        try
        {
            SetStatus("正在启动本地服务…");
            var port = ResolvePort();
            var info = new BackendInfo
            {
                AppVersion = _version,
                WebRoot = _webRoot,
                IconRoot = _iconRoot,
                HostShim = context => ShimScript.Build(
                    $"{context.Request.Scheme}://{context.Request.Host}", _version, _packaged),
                TransformAppHtml = (_, html) => html.Replace(
                    "<head>",
                    "<head><script src=\"/app/__host_shim.js\"></script>",
                    StringComparison.OrdinalIgnoreCase),
            };
            api = await Task.Run(() => ApiServer.StartAsync(
                _dataDir, port, loopbackOnly: false, info, httpBindHost: "0.0.0.0"));

            SetStatus("正在准备界面…");
            ShowMain(api, $"http://127.0.0.1:{port}");
        }
        catch (Exception ex)
        {
            Fail(ex, api);
        }
    }

    private void ShowMain(ApiServer server, string url)
    {
        try
        {
            _api = server;
            Program.Log(
                _logDir,
                $"host url={url} webRoot={_webRoot} dataDir={_dataDir} packaged={_packaged} devtools={_options.DevToolsPort?.ToString() ?? "(off)"}");

            _form = new HostForm(
                url,
                new Uri(url),
                _userDataDir,
                _dataDir,
                _logDir,
                _version,
                _packaged,
                _options.DevToolsPort);
            _form.Ready += OnMainReady;
            _form.FormClosed += (_, _) => Cleanup();
            MainForm = _form;
            _form.Show();
            SetStatus("正在载入界面…");
        }
        catch (Exception ex)
        {
            Fail(ex, server);
        }
    }

    private void OnMainReady()
    {
        CloseSplash();
        if (_form is { IsDisposed: false, Visible: true })
        {
            _form.Activate();
        }
    }

    private int ResolvePort()
    {
        if (_options.Port is { } configured && configured is > 0 and <= 65535)
        {
            return configured;
        }

        // 与 Python 时代对齐：默认固定 8899。二维码、已配对手机保存的地址、防火墙端口规则与隧道目标
        // 都按它配置；快捷方式不带 --port，随机端口会让这些全部失配（升级后手机永远连不上）。
        for (var candidate = DefaultPort; candidate < DefaultPort + PortFallbackCount; candidate++)
        {
            if (IsPortFree(candidate)) return candidate;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private const int DefaultPort = 8899;
    private const int PortFallbackCount = 10;

    private static bool IsPortFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private void SetStatus(string status)
    {
        if (_splashClosed || _splash.IsDisposed) return;
        try
        {
            _splash.SetStatus(status);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void CloseSplash()
    {
        if (_splashClosed) return;
        _splashClosed = true;
        _fallback.Stop();
        if (!_splash.IsDisposed)
        {
            _splash.Hide();
            _splash.Dispose();
        }
    }

    private void Cleanup()
    {
        if (_cleaned) return;
        _cleaned = true;
        Program.Log(_logDir, "cleanup: begin");
        CloseSplash();
        _fallback.Dispose();
        try
        {
            var api = _api;
            _api = null;
            if (api is not null)
            {
                Task.Run(() => api.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(8));
            }
        }
        catch (Exception ex)
        {
            Program.Log(_logDir, $"cleanup: server dispose failed: {ex.Message}");
        }

        Program.Log(_logDir, "cleanup: done");
    }

    private void Fail(Exception ex, ApiServer? api)
    {
        Program.Log(_logDir, $"host start failed: {ex}");
        _api ??= api;
        Cleanup();
        MessageBox.Show(
            $"宿主启动失败：{ex.Message}{Environment.NewLine}{Environment.NewLine}" +
            $"日志：{Path.Combine(_logDir, "host.log")}{Environment.NewLine}{Environment.NewLine}{Program.LogTail(_logDir)}",
            "NovelCrawler",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
        ExitThread();
    }

    protected override void OnMainFormClosed(object? sender, EventArgs e)
    {
        Program.Log(_logDir, "main form closed");
        Cleanup();
        base.OnMainFormClosed(sender, e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Cleanup();
        }

        base.Dispose(disposing);
    }
}