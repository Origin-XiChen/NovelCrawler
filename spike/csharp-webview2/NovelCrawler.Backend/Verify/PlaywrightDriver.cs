using System.IO.Compression;
using System.Net;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Verify;

/// <summary>
/// Playwright 的 node 驱动按需安装。
///
/// 安装包里不再内置 110MB 的 .playwright（node.exe 就占 95MB），
/// 首次使用「验证中心」的自动验证时再下载约 40MB 的压缩包；
/// 不下载也不影响手动粘贴 Cookie 的验证方式。
/// 驱动必须与 Microsoft.Playwright 同版本，所以压缩包由发布流水线从同一份 publish 产物打包。
/// </summary>
public sealed class PlaywrightDriver
{
    private const string AssetName = "playwright-driver.zip";
    private const string VersionFile = "driver-version.txt";

    /// <summary>与桌面更新同源的加速前缀；空串表示 GitHub 直连。</summary>
    private static readonly string[] Mirrors =
    {
        "", "https://gh-proxy.com/", "https://ghfast.top/", "https://github.moeyy.xyz/",
    };

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(20),
        AllowAutoRedirect = true,
    })
    {
        Timeout = TimeSpan.FromMinutes(15),
    };

    private readonly string _tag;
    private readonly object _gate = new();
    private Task? _task;
    private long _received;
    private long _total;
    private string _error = "";

    /// <summary>驱动解压目录（数据目录下，卸载重装不会重复下载）。</summary>
    public string Dir { get; }

    /// <summary>旧版安装包内置的驱动；升级用户可直接复用，不必重新下载。</summary>
    private static string BundledDir => Path.Combine(AppContext.BaseDirectory, ".playwright");

    private static bool LooksLikeDriver(string dir) =>
        File.Exists(Path.Combine(dir, "node", "win32_x64", "node.exe")) &&
        File.Exists(Path.Combine(dir, "package", "package.json"));

    /// <summary>实际可用的驱动目录：数据目录（版本匹配）优先，其次旧安装包内置的。</summary>
    public string? ActiveDir
    {
        get
        {
            if (LooksLikeDriver(Dir) && ReadInstalledVersion() == ExpectedVersion) return Dir;
            // 内置驱动由发布流水线保证与包同版本，不再校验 version 文件
            if (LooksLikeDriver(BundledDir)) return BundledDir;
            return null;
        }
    }

    /// <summary>驱动是否可用，且版本与当前 Microsoft.Playwright 一致。</summary>
    public bool Ready => ActiveDir is not null;

    public PlaywrightDriver(BackendPaths paths, string appVersion)
    {
        Dir = Path.Combine(paths.DataDir, "playwright-driver");
        var version = (appVersion ?? "").Trim();
        _tag = version.Length > 0 ? "v" + version : "v0.0.0";
        Apply();
    }

    private static string ExpectedVersion
    {
        get
        {
            try
            {
                var version = typeof(Microsoft.Playwright.Playwright).Assembly.GetName().Version;
                return version is null ? "" : $"{version.Major}.{version.Minor}.{version.Build}";
            }
            catch (Exception)
            {
                return "";
            }
        }
    }

    private string ReadInstalledVersion()
    {
        try
        {
            var path = Path.Combine(Dir, VersionFile);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>把驱动路径告诉 Playwright；必须在第一次 Playwright.CreateAsync 之前调用。</summary>
    public void Apply()
    {
        var dir = ActiveDir;
        if (dir is null) return;
        Environment.SetEnvironmentVariable("PLAYWRIGHT_DRIVER_PATH", dir);
        Environment.SetEnvironmentVariable(
            "PLAYWRIGHT_NODEJS_PATH", Path.Combine(dir, "node", "win32_x64", "node.exe"));
    }

    public JsonObject Status()
    {
        bool running;
        lock (_gate) running = _task is { IsCompleted: false };
        return new JsonObject
        {
            ["ready"] = Ready,
            ["dir"] = ActiveDir ?? Dir,
            ["version"] = ExpectedVersion,
            ["downloading"] = running,
            ["received"] = Interlocked.Read(ref _received),
            ["total"] = Interlocked.Read(ref _total),
            ["error"] = _error,
        };
    }

    /// <summary>开始后台下载；已在下载或已就绪时返回 false。</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (Ready)
            {
                Apply();
                return false;
            }
            if (_task is { IsCompleted: false }) return false;
            _error = "";
            Interlocked.Exchange(ref _received, 0);
            Interlocked.Exchange(ref _total, 0);
            _task = Task.Run(InstallAsync);
            return true;
        }
    }

    private async Task InstallAsync()
    {
        var zip = Path.Combine(Path.GetTempPath(), $"nc-playwright-{Environment.ProcessId}.zip");
        var staging = Dir + ".new";
        try
        {
            var path = $"/Origin-XiChen/NovelCrawler/releases/download/{_tag}/{AssetName}";
            Exception? last = null;
            foreach (var mirror in Mirrors)
            {
                try
                {
                    var url = mirror.Length == 0
                        ? "https://github.com" + path
                        : mirror + "https://github.com" + path;
                    await DownloadAsync(url, zip);
                    last = null;
                    break;
                }
                catch (Exception ex)
                {
                    last = ex;
                }
            }
            if (last is not null) throw last;

            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            ZipFile.ExtractToDirectory(zip, staging);
            var root = Directory.Exists(Path.Combine(staging, ".playwright"))
                ? Path.Combine(staging, ".playwright")
                : staging;
            if (!File.Exists(Path.Combine(root, "node", "win32_x64", "node.exe")))
            {
                throw new InvalidOperationException("驱动压缩包内容不完整（缺少 node.exe）");
            }
            if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            Directory.Move(root, Dir);
            // 记下驱动版本：Playwright 升级后旧驱动不会被误用
            File.WriteAllText(Path.Combine(Dir, VersionFile), ExpectedVersion);
            Apply();
        }
        catch (Exception ex)
        {
            _error = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message;
        }
        finally
        {
            try
            {
                File.Delete(zip);
            }
            catch (Exception)
            {
                // 临时文件清不掉不影响结果
            }
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
            catch (Exception)
            {
                // 同上
            }
        }
    }

    private async Task DownloadAsync(string url, string dest)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"下载驱动失败 ({(int)response.StatusCode})");
        }
        Interlocked.Exchange(ref _total, response.Content.Headers.ContentLength ?? -1);
        Interlocked.Exchange(ref _received, 0);
        await using var input = await response.Content.ReadAsStreamAsync();
        await using var output = File.Create(dest);
        var buffer = new byte[128 * 1024];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read));
            received += read;
            Interlocked.Exchange(ref _received, received);
        }
        if (received < 1024 * 1024)
        {
            throw new IOException("驱动压缩包过小，可能下载到了错误页");
        }
    }
}
