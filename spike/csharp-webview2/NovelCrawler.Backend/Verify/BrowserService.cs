using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;

namespace NovelCrawler.Backend.Verify;

/// <summary>Playwright 有头浏览器验证与能力体检，对齐 novel/browser.py 的验证中心部分。</summary>
public sealed class BrowserService
{
    public const string Ua =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private static readonly (string Name, string[] Paths)[] BrowserPaths =
    {
        ("msedge", new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        }),
        ("chrome", new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "",
                "Google", "Chrome", "Application", "chrome.exe"),
        }),
    };

    private static readonly string[] ChallengeMarkers =
    {
        "just a moment", "cf-chl", "challenge-platform",
        "cf-browser-verification", "cf-bm", "验证码", "安全验证", "人机验证",
        "访问过于频繁", "访问频繁", "too many requests",
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        IndentSize = 1,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly BackendPaths _paths;
    private readonly PlaywrightDriver _driver;

    public BrowserService(BackendPaths paths, PlaywrightDriver driver)
    {
        _paths = paths;
        _driver = driver;
    }

    public static bool DirWritable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
        var probe = Path.Combine(path, $".pw_probe_{Environment.ProcessId}");
        try
        {
            File.WriteAllText(probe, "ok");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                File.Delete(probe);
            }
            catch (Exception)
            {
                // 删除失败不影响判定
            }
        }
    }

    /// <summary>确保 TEMP/TMP 指向可写目录（不可写时切到数据目录），返回最终 TEMP。</summary>
    public string EnsureTempEnv()
    {
        var current = (Environment.GetEnvironmentVariable("TEMP") ??
                       Environment.GetEnvironmentVariable("TMP") ?? "").Trim();
        if (DirWritable(current)) return current;
        var candidates = new List<string> { Path.Combine(_paths.DataDir, "tmp", "playwright") };
        candidates.Add(Path.Combine(Path.GetTempPath(), "playwright"));
        foreach (var candidate in candidates)
        {
            try
            {
                Directory.CreateDirectory(candidate);
            }
            catch (Exception)
            {
                continue;
            }
            if (!DirWritable(candidate)) continue;
            Environment.SetEnvironmentVariable("TEMP", candidate);
            Environment.SetEnvironmentVariable("TMP", candidate);
            return candidate;
        }
        return current;
    }

    private (bool Ok, string Source) DriverAvailable()
    {
        if (_driver.Ready)
        {
            var active = _driver.ActiveDir ?? _driver.Dir;
            return (true, active == _driver.Dir ? _driver.Dir : "程序内置驱动");
        }
        var envPath = (Environment.GetEnvironmentVariable("PLAYWRIGHT_NODEJS_PATH") ?? "").Trim();
        if (envPath.Length > 0 && File.Exists(envPath)) return (true, "环境变量指定");
        var bundled = Path.Combine(AppContext.BaseDirectory, ".playwright");
        if (Directory.Exists(bundled)) return (true, "程序内置");
        var cached = Path.Combine(Path.GetTempPath(), "playwright_driver");
        if (Directory.Exists(cached)) return (true, "已解压缓存");
        return (false, "");
    }

    public JsonObject Capability()
    {
        var info = new JsonObject
        {
            ["playwright"] = false,
            ["version"] = "",
            ["error"] = "",
            ["channels"] = new JsonArray(),
            ["installed_browsers"] = new JsonArray(),
        };
        try
        {
            var version = typeof(IPlaywright).Assembly.GetName().Version;
            if (version is not null)
            {
                info["version"] = version.Revision > 0
                    ? $"{version.Major}.{version.Minor}.{version.Build}"
                    : version.ToString();
            }
        }
        catch (Exception)
        {
            // 版本号取不到不影响能力判定
        }

        var channels = new JsonArray();
        foreach (var (name, paths) in BrowserPaths)
        {
            if (paths.Any(path => path.Length > 0 && File.Exists(path))) channels.Add(name);
        }
        info["channels"] = channels;

        try
        {
            _ = typeof(Microsoft.Playwright.Playwright);
            info["playwright"] = true;
        }
        catch (Exception ex)
        {
            info["error"] = $"未安装 playwright({ex.GetType().Name})";
            return info;
        }

        var installed = new JsonArray();
        var root = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "ms-playwright");
        try
        {
            if (Directory.Exists(root))
            {
                foreach (var name in Directory.GetDirectories(root)
                             .Select(Path.GetFileName)
                             .Where(name => !string.IsNullOrEmpty(name) && !name.StartsWith('.'))
                             .OrderBy(name => name, StringComparer.Ordinal))
                {
                    installed.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录不可读时视为无已装内核
        }
        info["installed_browsers"] = installed;
        if (channels.Count == 0 && installed.Count == 0)
        {
            info["error"] = "未找到系统 Edge/Chrome,也未安装 Playwright 内核";
        }

        var (driverOk, driverSrc) = DriverAvailable();
        info["driver"] = driverOk;
        info["driver_src"] = driverSrc;
        info["driver_dir"] = _driver.ActiveDir ?? _driver.Dir;
        if (!driverOk)
        {
            info["error"] = JsonUtil.Str(info["error"]) +
                            " 自动验证组件未安装（可在验证中心下载，或改用「粘贴 Cookie」手动验证）";
        }
        info["temp_writable"] = DirWritable((Environment.GetEnvironmentVariable("TEMP") ??
                                             Environment.GetEnvironmentVariable("TMP") ?? "").Trim());
        return info;
    }

    private static IBrowser Launch(IPlaywright playwright, bool headless, string? proxy)
    {
        var errors = new List<string>();
        foreach (var (channel, label) in new (string?, string)[]
                 {
                     ("msedge", "系统 Edge"), ("chrome", "系统 Chrome"), (null, "Playwright 内置 Chromium"),
                 })
        {
            var options = new BrowserTypeLaunchOptions { Headless = headless };
            if (!string.IsNullOrEmpty(proxy)) options.Proxy = new Proxy { Server = proxy };
            if (channel is not null) options.Channel = channel;
            try
            {
                return playwright.Chromium.LaunchAsync(options).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                var first = ex.Message.Trim();
                var line = first.Split('\n', '\r').FirstOrDefault() ?? ex.GetType().Name;
                errors.Add($"{label}: {(line.Length > 120 ? line[..120] : line)}");
            }
        }
        throw new InvalidOperationException(
            "浏览器启动失败,无可用内核(需系统 Edge/Chrome,或执行 playwright install chromium):\n  " +
            string.Join("\n  ", errors));
    }

    private static JsonArray CookiesFromState(string stateJson)
    {
        try
        {
            return JsonNode.Parse(stateJson)?["cookies"]?.DeepClone() as JsonArray ?? new JsonArray();
        }
        catch (Exception)
        {
            return new JsonArray();
        }
    }

    private static string CookieHeaderOf(JsonArray cookies)
    {
        var pairs = new List<string>();
        foreach (var node in cookies)
        {
            if (node is not JsonObject cookie) continue;
            var name = JsonUtil.Str(cookie["name"]);
            if (name.Length == 0) continue;
            pairs.Add(name + "=" + JsonUtil.Str(cookie["value"]));
        }
        return string.Join("; ", pairs);
    }

    /// <summary>带 cookies 请求目标页，判定内容是否可读（非挑战/限流页）。</summary>
    public static (bool Ok, string Reason) DetectChallenge(
        string url,
        JsonArray? cookies,
        string ua = "",
        string? proxy = null,
        int timeout = 15)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
                                     DecompressionMethods.Brotli,
        };
        if (!string.IsNullOrEmpty(proxy))
        {
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeout) };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", ua.Length > 0 ? ua : Ua);
            var header = cookies is null ? "" : CookieHeaderOf(cookies);
            if (header.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", header);
            using var response = client.Send(request);
            var status = (int)response.StatusCode;
            if (status is 401 or 403) return (false, $"仍被拦截(HTTP {status})");
            if (status >= 400) return (false, $"HTTP {status}");
            var bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            var charset = response.Content.Headers.ContentType?.CharSet ?? "";
            var text = charset.Length > 0 && !charset.ToLowerInvariant().Contains("utf")
                ? DecodeWith(charset, bytes)
                : Encoding.UTF8.GetString(bytes);
            var low = (text.Length > 4000 ? text[..4000] : text).ToLowerInvariant();
            foreach (var marker in ChallengeMarkers)
            {
                if (low.Contains(marker)) return (false, $"页面仍是验证/限流页(命中特征 {marker})");
            }
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"请求失败({ex.GetType().Name})");
        }
    }

    private static string DecodeWith(string charset, byte[] bytes)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(charset, EncoderFallback.ReplacementFallback,
                new DecoderReplacementFallback("\uFFFD")).GetString(bytes);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    public static bool OpenInDefaultBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>有头浏览器打开验证页，等用户完成验证；通过后返回 cookies（失败返回空数组）。</summary>
    public (JsonArray Cookies, string Ua) SolveCloudflare(
        string url,
        string? cookiePath = null,
        int timeout = 240,
        string? proxy = null)
    {
        EnsureTempEnv();
        var playwright = Microsoft.Playwright.Playwright.CreateAsync().GetAwaiter().GetResult();
        try
        {
            var browser = Launch(playwright, headless: false, proxy);
            try
            {
                var context = browser.NewContextAsync(new BrowserNewContextOptions { UserAgent = Ua })
                    .GetAwaiter().GetResult();
                try
                {
                    var page = context.NewPageAsync().GetAwaiter().GetResult();
                    try
                    {
                        page.GotoAsync(url, new PageGotoOptions
                        {
                            WaitUntil = WaitUntilState.DOMContentLoaded,
                            Timeout = 30000,
                        }).GetAwaiter().GetResult();
                    }
                    catch (Exception)
                    {
                        // 挑战页可能中断导航，继续等待用户验证
                    }
                    var deadline = Environment.TickCount64 + timeout * 1000L;
                    var passed = false;
                    while (Environment.TickCount64 < deadline)
                    {
                        var state = context.StorageStateAsync().GetAwaiter().GetResult();
                        var cookies = CookiesFromState(state);
                        var (ok, _) = DetectChallenge(url, cookies, Ua, proxy);
                        if (ok)
                        {
                            passed = true;
                            break;
                        }
                        Thread.Sleep(2000);
                    }
                    if (!passed) return (new JsonArray(), Ua);
                    var finalState = context.StorageStateAsync().GetAwaiter().GetResult();
                    var finalCookies = CookiesFromState(finalState);
                    if (!string.IsNullOrEmpty(cookiePath))
                    {
                        var dir = Path.GetDirectoryName(cookiePath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        File.WriteAllText(cookiePath, finalCookies.ToJsonString(WriteOptions),
                            new UTF8Encoding(false));
                    }
                    try
                    {
                        page.CloseAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception)
                    {
                        // 页面关闭失败忽略
                    }
                    return (finalCookies, Ua);
                }
                finally
                {
                    try
                    {
                        context.CloseAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception)
                    {
                        // 上下文关闭失败忽略
                    }
                }
            }
            finally
            {
                try
                {
                    browser.CloseAsync().GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // 浏览器关闭失败忽略
                }
            }
        }
        finally
        {
            playwright.Dispose();
        }
    }
}