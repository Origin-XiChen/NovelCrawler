using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace NovelCrawler.Host;

internal sealed class HostForm : Form
{
    private const int WM_NCHITTEST = 0x0084;
    private const int HTCLIENT = 1;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    private const int GripSize = 6;

    private readonly string _appUrl;
    private readonly Uri? _backend;
    private readonly string _userDataDir;
    private readonly string _dataDir;
    private readonly string _logDir;
    private readonly string _version;
    private readonly int? _devToolsPort;
    private readonly WebView2 _webView;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _trayMenu;
    private readonly HttpClient _api;
    private readonly UpdateService _updates;
    private readonly System.Windows.Forms.Timer _stateTimer;
    private bool _lastMaximized;
    private bool _initialized;
    private bool _readyReported;

    public event Action? Ready;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.Style &= ~NativeMethods.WS_POPUP;
            parameters.Style |= NativeMethods.WS_CAPTION
                | NativeMethods.WS_MINIMIZEBOX
                | NativeMethods.WS_MAXIMIZEBOX
                | NativeMethods.WS_THICKFRAME
                | NativeMethods.WS_SYSMENU;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.ApplyWindowChrome(Handle, maximized: false);
    }

    public HostForm(
        string appUrl,
        Uri? backend,
        string userDataDir,
        string dataDir,
        string logDir,
        string version,
        bool packaged,
        int? devToolsPort)
    {
        _appUrl = appUrl.TrimEnd('/');
        _backend = backend;
        _userDataDir = userDataDir;
        _dataDir = dataDir;
        _logDir = logDir;
        _version = version;
        _devToolsPort = devToolsPort;

        Text = "NovelCrawler";
        Icon = AppIcon.Value;
        Size = new Size(1280, 840);
        MinimumSize = new Size(1024, 680);
        if (LoadWindowState() is { } savedBounds)
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = savedBounds;
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
        }

        FormBorderStyle = FormBorderStyle.None;
        BackColor = Color.FromArgb(23, 24, 26);
        KeyPreview = true;

        _stateTimer = new System.Windows.Forms.Timer { Interval = 300 };
        _stateTimer.Tick += (_, _) => SaveWindowState();

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(23, 24, 26),
        };
        Controls.Add(_webView);

        _trayMenu = new ContextMenuStrip();
        _trayMenu.Items.Add("打开主界面", null, (_, _) => RestoreWindow());
        _trayMenu.Items.Add("检查更新", null, async (_, _) => await TrayCheckUpdatesAsync());
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add("退出", null, (_, _) => Close());

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Value,
            Text = "NovelCrawler",
            Visible = true,
            ContextMenuStrip = _trayMenu,
        };
        _tray.DoubleClick += (_, _) => RestoreWindow();
        _tray.BalloonTipClicked += (_, _) => RestoreWindow();

        _api = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(5),
        };

        _updates = new UpdateService(
            userDataDir,
            version,
            packaged,
            status => PostEvent("updater:status", status),
            LaunchInstaller);

        Resize += (_, _) =>
        {
            PushMaximized();
            ScheduleStateSave();
        };
        Move += (_, _) => ScheduleStateSave();
        Shown += async (_, _) => await InitializeAsync();
        FormClosing += (_, _) => SaveWindowState();
        FormClosed += (_, _) =>
        {
            _stateTimer.Dispose();
            _tray.Dispose();
            _trayMenu.Dispose();
            _api.Dispose();
            _updates.Dispose();
        };
    }

    private async Task InitializeAsync()
    {
        try
        {
            if (!TryGetWebView2Runtime(out var runtimeVersion))
            {
                Log("webview2 runtime missing");
                // 先收掉 splash，否则置顶的启动页会盖住提示框。
                ReportReady();
                PromptWebView2Runtime();
                Close();
                return;
            }

            Log($"webview2 runtime={runtimeVersion}");
            MaximizedBounds = Screen.FromControl(this).WorkingArea;
            var userDataFolder = Path.Combine(_userDataDir, "webview2");
            Directory.CreateDirectory(userDataFolder);
            var browserArguments =
                "--disable-background-timer-throttling " +
                "--disable-renderer-backgrounding " +
                "--disable-backgrounding-occluded-windows";
            if (_devToolsPort is > 0)
            {
                browserArguments += $" --remote-debugging-port={_devToolsPort}";
            }

            var environment = await CoreWebView2Environment.CreateAsync(
                null,
                userDataFolder,
                new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = browserArguments,
                });

            await _webView.EnsureCoreWebView2Async(environment);
            var core = _webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = true;
            core.WebMessageReceived += OnWebMessage;
            core.NewWindowRequested += OnNewWindowRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.DownloadStarting += OnDownloadStarting;
            core.PermissionRequested += OnPermissionRequested;
            core.NavigationCompleted += OnNavigationCompleted;
            core.ProcessFailed += OnProcessFailed;
            core.Navigate($"{_appUrl}/app/");

            _initialized = true;
            PushMaximized(force: true);
        }
        catch (Exception ex)
        {
            Log($"webview2 init failed: {ex}");
            ReportReady();
            MessageBox.Show(this, $"WebView2 初始化失败：{ex.Message}", "NovelCrawler", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            Log($"navigation failed: {e.WebErrorStatus} id={e.NavigationId}");
        }

        ReportReady();
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        Log($"webview2 process failed: {e.ProcessFailedKind} reason={e.Reason}");
    }

    private void ReportReady()
    {
        if (_readyReported) return;
        _readyReported = true;
        Ready?.Invoke();
    }

    private void Log(string line)
    {
        Program.Log(_logDir, line);
    }

    private static bool TryGetWebView2Runtime(out string version)
    {
        try
        {
            version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            version = string.Empty;
            return false;
        }
    }

    private void PromptWebView2Runtime()
    {
        var result = MessageBox.Show(
            this,
            "未检测到 Microsoft Edge WebView2 Runtime，NovelCrawler 无法显示界面。" +
            Environment.NewLine + Environment.NewLine +
            "是否打开微软官方下载页面？安装完成后重新启动 NovelCrawler 即可。",
            "NovelCrawler",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (result == DialogResult.Yes)
        {
            OpenExternal("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (e.Uri.StartsWith(_appUrl, StringComparison.OrdinalIgnoreCase) || e.Uri == "about:blank")
        {
            return;
        }

        e.Cancel = true;
        OpenExternal(e.Uri);
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        OpenExternal(e.Uri);
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        try
        {
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads");
            var name = Path.GetFileName(e.ResultFilePath);
            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"novelcrawler-{DateTime.Now:yyyyMMdd-HHmmss}";
            }

            var target = Path.Combine(downloads, name);
            if (File.Exists(target))
            {
                var stem = Path.GetFileNameWithoutExtension(name);
                var extension = Path.GetExtension(name);
                target = Path.Combine(downloads, $"{stem}-{DateTime.Now:yyyyMMdd-HHmmss}{extension}");
            }

            e.ResultFilePath = target;
        }
        catch
        {
        }
    }

    private static void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        e.State = e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead
            ? CoreWebView2PermissionState.Allow
            : CoreWebView2PermissionState.Deny;
    }

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        long id = 0;
        try
        {
            using var document = JsonDocument.Parse(e.WebMessageAsJson);
            var root = document.RootElement;
            id = root.TryGetProperty("id", out var idElement) ? idElement.GetInt64() : 0;
            var method = root.TryGetProperty("method", out var methodElement)
                ? methodElement.GetString() ?? string.Empty
                : string.Empty;
            JsonElement? args = root.TryGetProperty("args", out var argsElement) ? argsElement : null;
            var result = await HandleAsync(method, args);
            Reply(id, result, null);
        }
        catch (Exception ex)
        {
            if (id != 0) Reply(id, null, ex.Message);
        }
    }

    private async Task<object?> HandleAsync(string method, JsonElement? args)
    {
        switch (method)
        {
            case "window:minimize":
                NativeMethods.SendMessage(Handle, NativeMethods.WM_SYSCOMMAND, NativeMethods.SC_MINIMIZE, 0);
                return null;
            case "window:toggle-maximize":
                if (WindowState == FormWindowState.Maximized)
                {
                    NativeMethods.SendMessage(Handle, NativeMethods.WM_SYSCOMMAND, NativeMethods.SC_RESTORE, 0);
                }
                else
                {
                    MaximizedBounds = Screen.FromControl(this).WorkingArea;
                    NativeMethods.SendMessage(Handle, NativeMethods.WM_SYSCOMMAND, NativeMethods.SC_MAXIMIZE, 0);
                }

                return null;
            case "window:close":
                Close();
                return null;
            case "window:is-maximized":
                return WindowState == FormWindowState.Maximized;
            case "window:drag":
                BeginDrag();
                return null;
            case "window:resize":
                BeginResize(GetString(args, "edge"));
                return null;
            case "shell:open-dir":
                await OpenDirAsync(GetString(args, "name"));
                return null;
            case "dialog:pick-exe":
                return PickExe();
            case "shell:open-data-dir":
                OpenPath(_dataDir);
                return null;
            case "shell:open-external":
                OpenExternal(GetString(args, "url"));
                return null;
            case "app:notify":
                Notify(GetString(args, "message"));
                return null;
            case "updater:get-prerelease":
                return _updates.ReadPrerelease();
            case "updater:set-prerelease":
                return _updates.SetPrerelease(GetBool(args, "flag"));
            case "updater:check":
                await _updates.CheckAsync();
                return null;
            case "updater:probe":
                _updates.ProbeMirrors();
                return null;
            case "updater:download":
                _updates.StartDownload(GetString(args, "channel"));
                return null;
            case "updater:install":
                _updates.Install();
                return null;
            default:
                throw new InvalidOperationException($"未知方法：{method}");
        }
    }

    private async Task OpenDirAsync(string name)
    {
        if (_backend is not null)
        {
            try
            {
                using var content = new StringContent(
                    JsonSerializer.Serialize(new { name }),
                    Encoding.UTF8,
                    "application/json");
                using var response = await _api.PostAsync(new Uri(_backend, "api/open_dir"), content);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync();
                    using var document = JsonDocument.Parse(body);
                    if (!document.RootElement.TryGetProperty("ok", out var ok) || ok.GetBoolean())
                    {
                        return;
                    }
                }
            }
            catch
            {
            }
        }

        OpenPath(_userDataDir);
    }

    private string PickExe()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择客户端程序",
            CheckFileExists = true,
            Filter = "可执行文件 (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd|全部文件 (*.*)|*.*",
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : string.Empty;
    }

    private static string GetString(JsonElement? args, string name)
    {
        if (args is { ValueKind: JsonValueKind.Object } element &&
            element.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    private static bool GetBool(JsonElement? args, string name)
    {
        return args is { ValueKind: JsonValueKind.Object } element &&
               element.TryGetProperty(name, out var value) &&
               value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
               value.GetBoolean();
    }

    private static void OpenExternal(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch
            {
            }
        }
    }

    private static void OpenPath(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void Notify(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _tray.ShowBalloonTip(3000, "NovelCrawler", message, ToolTipIcon.None);
    }

    private void RestoreWindow()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private async Task TrayCheckUpdatesAsync()
    {
        try
        {
            await _updates.CheckAsync();
        }
        catch
        {
            // CheckAsync 内部已通过 updater:status 报错，这里只兜托盘路径
        }

        var version = _updates.PendingVersion();
        Notify(version is null
            ? "已是最新版本"
            : $"发现新版本 v{version}，点击托盘图标打开主界面下载");
    }

    private void BeginDrag()
    {
        NativeMethods.ReleaseCapture();
        NativeMethods.SendMessage(Handle, NativeMethods.WM_NCLBUTTONDOWN, NativeMethods.HTCAPTION, 0);
    }

    private void BeginResize(string? edge)
    {
        if (WindowState != FormWindowState.Normal) return;
        var hit = edge switch
        {
            "left" => HTLEFT,
            "right" => HTRIGHT,
            "top" => HTTOP,
            "top-left" => HTTOPLEFT,
            "top-right" => HTTOPRIGHT,
            "bottom" => HTBOTTOM,
            "bottom-left" => HTBOTTOMLEFT,
            "bottom-right" => HTBOTTOMRIGHT,
            _ => 0,
        };
        if (hit == 0) return;
        NativeMethods.ReleaseCapture();
        var cursor = Cursor.Position;
        var lParam = unchecked((cursor.Y << 16) | (cursor.X & 0xffff));
        NativeMethods.SendMessage(Handle, NativeMethods.WM_NCLBUTTONDOWN, hit, lParam);
    }

    private void LaunchInstaller(string installerPath)
    {
        Process.Start(new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installerPath) ?? string.Empty,
        });

        // 稍等让安装器先起来，再退出以解锁程序文件（NSIS 会 taskkill 残留进程）
        var timer = new System.Windows.Forms.Timer { Interval = 1200 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            Close();
        };
        timer.Start();
    }

    private void Reply(long id, object? result, string? error)
    {
        try
        {
            _webView.CoreWebView2?.PostWebMessageAsJson(
                JsonSerializer.Serialize(new { id, result, error }));
        }
        catch
        {
        }
    }

    private void PostEvent(string name, object? value)
    {
        // 更新检查/下载的进度来自线程池，必须回到 UI 线程再投递 WebView2 消息
        if (InvokeRequired)
        {
            if (IsDisposed || Disposing) return;
            try
            {
                BeginInvoke(new Action(() => PostEvent(name, value)));
            }
            catch
            {
            }

            return;
        }

        if (!_initialized || _webView.CoreWebView2 is null) return;
        try
        {
            _webView.CoreWebView2.PostWebMessageAsJson(
                JsonSerializer.Serialize(new { @event = name, value }));
        }
        catch
        {
        }
    }

    private void PushMaximized(bool force = false)
    {
        var maximized = WindowState == FormWindowState.Maximized;
        if (!force && maximized == _lastMaximized) return;
        _lastMaximized = maximized;
        if (IsHandleCreated)
        {
            NativeMethods.ApplyWindowChrome(Handle, maximized);
        }

        PostEvent("window:maximized", maximized);
    }

    private string WindowStatePath => Path.Combine(_userDataDir, "window-state.json");

    private Rectangle? LoadWindowState()
    {
        try
        {
            if (!File.Exists(WindowStatePath)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(WindowStatePath));
            var root = document.RootElement;
            if (!TryGetInt(root, "x", out var x) ||
                !TryGetInt(root, "y", out var y) ||
                !TryGetInt(root, "width", out var width) ||
                !TryGetInt(root, "height", out var height) ||
                width < 1024 || height < 680)
            {
                return null;
            }

            var bounds = new Rectangle(x, y, width, height);
            var visible = Screen.AllScreens.Any(screen =>
            {
                var area = screen.WorkingArea;
                var overlapX = Math.Max(0, Math.Min(bounds.Right, area.Right) - Math.Max(bounds.Left, area.Left));
                var overlapY = Math.Max(0, Math.Min(bounds.Bottom, area.Bottom) - Math.Max(bounds.Top, area.Top));
                return overlapX >= 120 && overlapY >= 80;
            });
            return visible ? bounds : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element) &&
               element.ValueKind == JsonValueKind.Number &&
               element.TryGetInt32(out value);
    }

    private void ScheduleStateSave()
    {
        if (!_initialized) return;
        _stateTimer.Stop();
        _stateTimer.Start();
    }

    private void SaveWindowState()
    {
        _stateTimer.Stop();
        if (WindowState != FormWindowState.Normal) return;
        var bounds = Bounds;
        if (bounds.Width < 1024 || bounds.Height < 680) return;
        try
        {
            File.WriteAllText(
                WindowStatePath,
                JsonSerializer.Serialize(new { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height }));
        }
        catch
        {
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == NativeMethods.WM_NCCALCSIZE)
        {
            if (message.WParam != IntPtr.Zero)
            {
                // 最大化时 Windows 会把窗口外扩一圈不可见边框；直接把客户区钉到工作区，
                // 避免内容溢出屏幕，也不能让原生计算再扣掉标题栏高度。
                if (NativeMethods.IsZoomed(Handle) && message.LParam != IntPtr.Zero)
                {
                    var work = Screen.FromHandle(Handle).WorkingArea;
                    Marshal.WriteInt32(message.LParam, 0, work.Left);
                    Marshal.WriteInt32(message.LParam, 4, work.Top);
                    Marshal.WriteInt32(message.LParam, 8, work.Right);
                    Marshal.WriteInt32(message.LParam, 12, work.Bottom);
                }

                message.Result = IntPtr.Zero;
                return;
            }

            base.WndProc(ref message);
            return;
        }

        if (message.Msg == WM_NCHITTEST)
        {
            base.WndProc(ref message);
            if ((int)message.Result == HTCLIENT && WindowState == FormWindowState.Normal)
            {
                var point = PointToClient(Cursor.Position);
                var left = point.X <= GripSize;
                var right = point.X >= ClientSize.Width - GripSize;
                var top = point.Y <= GripSize;
                var bottom = point.Y >= ClientSize.Height - GripSize;
                if (left || right || top || bottom)
                {
                    message.Result = (IntPtr)(left
                        ? top ? HTTOPLEFT : bottom ? HTBOTTOMLEFT : HTLEFT
                        : right
                            ? top ? HTTOPRIGHT : bottom ? HTBOTTOMRIGHT : HTRIGHT
                            : top ? HTTOP : HTBOTTOM);
                }
            }

            return;
        }

        base.WndProc(ref message);
    }
}
