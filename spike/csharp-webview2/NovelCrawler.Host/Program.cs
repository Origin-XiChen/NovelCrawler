using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace NovelCrawler.Host;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // 与 Electron 版一致：任务栏分组、通知与快捷方式身份统一。
        NativeMethods.SetCurrentProcessExplicitAppUserModelID("com.originxichen.novelcrawler");

        HostOptions options;
        try
        {
            options = HostOptions.Parse(args);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "NovelCrawler", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var userDataDir = ResolveUserDataDir(options);
        using var instanceLock = AcquireSingleInstance(userDataDir);
        if (instanceLock is null)
        {
            return;
        }

        var repoRoot = HostPaths.FindRepoRoot();
        var webRoot = HostPaths.ResolveWebRoot(repoRoot, options.WebRoot);
        if (!File.Exists(Path.Combine(webRoot, "index.html")))
        {
            MessageBox.Show(
                $"找不到前端构建产物：{webRoot}{Environment.NewLine}请先在仓库根目录运行 npm run build:web",
                "NovelCrawler",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        var dataDir = Path.Combine(userDataDir, "data");
        var logDir = Path.Combine(userDataDir, "logs");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(logDir);
        InstallCrashHandlers(logDir);

        var version = HostPaths.ReadVersion(repoRoot);
        var packaged = HostPaths.IsInstalledLayout();
#if DEBUG
        if (Environment.GetEnvironmentVariable("NOVEL_HOST_PACKAGED") == "1")
        {
            packaged = true;
        }
#endif

        using var context = new StartupContext(
            options, repoRoot, webRoot, userDataDir, dataDir, logDir, version, packaged);
        Application.Run(context);

        Log(logDir, "host closed");
    }

    private static void InstallCrashHandlers(string logDir)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        var dialogShown = 0;
        Application.ThreadException += (_, e) =>
        {
            Log(logDir, $"unhandled ui exception: {e.Exception}");
            if (Interlocked.Exchange(ref dialogShown, 1) != 0) return;
            MessageBox.Show(
                $"NovelCrawler 遇到未处理的错误，即将退出。{Environment.NewLine}{Environment.NewLine}" +
                $"{e.Exception.Message}{Environment.NewLine}{Environment.NewLine}" +
                $"日志：{Path.Combine(logDir, "host.log")}{Environment.NewLine}{Environment.NewLine}{LogTail(logDir)}",
                "NovelCrawler",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            Application.Exit();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log(logDir, $"unhandled exception (terminating={e.IsTerminating}): {e.ExceptionObject}");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log(logDir, $"unobserved task exception: {e.Exception}");
            e.SetObserved();
        };
    }

    /// <summary>
    /// 同一数据目录只允许一个实例：再次启动时把已有窗口拉到前台，然后退出。
    /// 用数据目录做键，开发态与安装态可以并行调试。
    /// </summary>
    private static Mutex? AcquireSingleInstance(string userDataDir)
    {
        var normalized = Path.GetFullPath(userDataDir).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        var mutex = new Mutex(true, $"Local\\NovelCrawlerHost-{hash[..16]}", out var createdNew);
        if (createdNew)
        {
            return mutex;
        }

        mutex.Dispose();
        var handle = NativeMethods.FindWindow(null, "NovelCrawler");
        if (handle != IntPtr.Zero)
        {
            if (NativeMethods.IsIconic(handle))
            {
                NativeMethods.ShowWindow(handle, NativeMethods.SW_RESTORE);
            }

            NativeMethods.SetForegroundWindow(handle);
        }

        return null;
    }

    private static string ResolveUserDataDir(HostOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.UserDataDir))
        {
            return Path.GetFullPath(options.UserDataDir);
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("NOVEL_USER_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        // 安装态必须与 Electron 版共用 %APPDATA%\NovelCrawler，升级后才能读到原数据；
        // 开发态保持独立目录，避免误碰真实数据。
        var installed = HostPaths.IsInstalledLayout();
        var root = installed
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(root, installed ? "NovelCrawler" : "NovelCrawler-Spike");
    }

    internal static BackendProcess? ResolveBackend(HostOptions options, string repoRoot, string dataDir, string logDir)
    {
        if (!string.IsNullOrWhiteSpace(options.BackendUrl) || options.NoBackend)
        {
            return null;
        }

        return BackendProcess.TryStart(repoRoot, dataDir, logDir, options.PythonPath);
    }

    internal static void Log(string logDir, string line)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(logDir, "host.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    internal static string LogTail(string logDir, int lines = 12)
    {
        try
        {
            var all = File.ReadAllLines(Path.Combine(logDir, "host.log"));
            return string.Join(Environment.NewLine, all.Length <= lines ? all : all[^lines..]);
        }
        catch
        {
            return string.Empty;
        }
    }
}
