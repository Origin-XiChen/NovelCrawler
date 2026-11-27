using System.Windows.Forms;

namespace NovelCrawler.Host;

/// <summary>
/// 启动编排：先出 splash，后台拉起后端与静态服务，主窗口首屏完成后再收起 splash。
/// </summary>
internal sealed class StartupContext : ApplicationContext
{
    private readonly HostOptions _options;
    private readonly string _repoRoot;
    private readonly string _webRoot;
    private readonly string _userDataDir;
    private readonly string _dataDir;
    private readonly string _logDir;
    private readonly string _version;
    private readonly bool _packaged;
    private readonly SplashForm _splash;
    private readonly System.Windows.Forms.Timer _fallback;
    private BackendProcess? _backend;
    private StaticServer? _server;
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
        _repoRoot = repoRoot;
        _webRoot = webRoot;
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
        BackendProcess? backend = null;
        StaticServer? server = null;
        try
        {
            backend = await Task.Run(() => Program.ResolveBackend(_options, _repoRoot, _dataDir, _logDir));
            var backendUri = ResolveBackendUri(backend);

            SetStatus("正在准备界面…");
            server = await Task.Run(() => StaticServer.Start(_webRoot, backendUri, _version, _packaged));
            ShowMain(backend, server, backendUri);
        }
        catch (Exception ex)
        {
            Fail(ex, backend, server);
        }
    }

    private void ShowMain(BackendProcess? backend, StaticServer server, Uri? backendUri)
    {
        try
        {
            _backend = backend;
            _server = server;
            Program.Log(
                _logDir,
                $"host url={server.Url} webRoot={_webRoot} backend={backendUri?.ToString() ?? "(none)"} packaged={_packaged} devtools={_options.DevToolsPort?.ToString() ?? "(off)"}");

            _form = new HostForm(
                server.Url,
                backendUri,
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
            Fail(ex, backend, server);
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

    private Uri? ResolveBackendUri(BackendProcess? backend)
    {
        if (backend is not null)
        {
            return backend.BaseUri;
        }

        return string.IsNullOrWhiteSpace(_options.BackendUrl)
            ? null
            : new Uri(_options.BackendUrl.TrimEnd('/'));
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
            _server?.Dispose();
        }
        catch
        {
        }

        Program.Log(_logDir, "cleanup: server disposed");
        try
        {
            _backend?.Dispose();
        }
        catch
        {
        }

        Program.Log(_logDir, "cleanup: done");
    }

    private void Fail(Exception ex, BackendProcess? backend, StaticServer? server)
    {
        Program.Log(_logDir, $"host start failed: {ex}");
        _backend ??= backend;
        _server ??= server;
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