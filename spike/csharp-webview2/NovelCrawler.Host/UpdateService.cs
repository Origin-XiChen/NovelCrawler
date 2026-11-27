using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Host;

/// <summary>
/// 应用内更新：查 GitHub Releases（含 Dev 预发布通道）→ Range 续传下载 →
/// sha256 校验 → 拉起 NSIS 安装器。行为对齐 desktop/updates.js + updater.js。
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private const string DefaultApiBase = "https://api.github.com/repos/Origin-XiChen/NovelCrawler";
    private const string UserAgent = "NovelCrawler-Desktop";
    private const int MaxAttempts = 6;

    private static readonly Regex SetupAssetPattern = new(
        @"^NovelCrawler-Setup-.*\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AssetVersionPattern = new(
        @"(\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?)\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PartialFilePattern = new(
        @"^NovelCrawler-Setup-.*\.exe(\.part)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly string _updatesDir;
    private readonly string _settingsPath;
    private readonly string _currentVersion;
    private readonly bool _packaged;
    private readonly Action<object> _status;
    private readonly Action<string> _launchInstaller;
    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly object _gate = new();

    private ReleaseTarget? _pending;
    private string _installer = "";
    private Task? _downloadTask;
    private long _lastProgressAt;
    private long _lastProgressBytes;

    public UpdateService(
        string userDataDir,
        string currentVersion,
        bool packaged,
        Action<object> status,
        Action<string> launchInstaller)
    {
        _updatesDir = Path.Combine(userDataDir, "updates");
        _settingsPath = Path.Combine(userDataDir, "updater.json");
        _currentVersion = currentVersion;
        _packaged = packaged;
        _status = status;
        _launchInstaller = launchInstaller;
        _apiBase = ResolveApiBase();
        _http = new HttpClient(new SocketsHttpHandler
        {
            // 重定向必须自己跟：Range 头要原样带到 302 之后的资产地址，续传才不失效。
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    private static string ResolveApiBase()
    {
#if DEBUG
        var overrideUrl = Environment.GetEnvironmentVariable("NOVEL_UPDATE_API");
        if (!string.IsNullOrWhiteSpace(overrideUrl))
        {
            return overrideUrl.TrimEnd('/');
        }
#endif
        return DefaultApiBase;
    }

    public bool ReadPrerelease()
    {
        try
        {
            return ReadSettings()["allowPrerelease"] is JsonValue value &&
                   value.TryGetValue<bool>(out var flag) &&
                   flag;
        }
        catch
        {
            return false;
        }
    }

    public bool SetPrerelease(bool flag)
    {
        WriteSettings(settings => settings["allowPrerelease"] = flag);
        Emit(new { type = "channel", prerelease = flag });
        return flag;
    }

    public async Task CheckAsync()
    {
        if (!_packaged)
        {
            Emit(new { type = "dev" });
            return;
        }

        Emit(new { type = "checking" });
        try
        {
            var found = await FetchLatestAsync(ReadPrerelease());
            if (found is null)
            {
                lock (_gate)
                {
                    _pending = null;
                }

                Emit(new { type = "not-available", version = _currentVersion });
                return;
            }

            var failed = TakeFailedInstall();
            if (!string.IsNullOrEmpty(failed) && CompareVersion(found.Version, failed) == 0)
            {
                Emit(new
                {
                    type = "error",
                    message = $"上次安装 v{found.Version} 没有生效（安装可能被取消），请重新下载安装或到发布页手动安装",
                });
                return;
            }

            lock (_gate)
            {
                _pending = found;
                _installer = "";
            }

            Emit(new
            {
                type = "available",
                version = found.Version,
                releaseName = $"v{found.Version}",
                releaseNotes = found.Notes.Length > 0 ? found.Notes : null,
                size = found.Size > 0 ? found.Size : (long?)null,
            });
        }
        catch (Exception ex)
        {
            Emit(new { type = "error", message = ex.Message });
        }
    }

    public void StartDownload()
    {
        if (!_packaged)
        {
            return;
        }

        ReleaseTarget? target = null;
        lock (_gate)
        {
            if (_downloadTask is { IsCompleted: false })
            {
                return;
            }

            target = _pending;
            if (target is not null)
            {
                _downloadTask = RunDownloadAsync(target);
            }
        }

        if (target is null)
        {
            Emit(new { type = "error", message = "请先检查更新" });
        }
    }

    public bool Install()
    {
        if (!_packaged)
        {
            return false;
        }

        string installer;
        ReleaseTarget? pending;
        lock (_gate)
        {
            installer = _installer;
            pending = _pending;
        }

        if (string.IsNullOrEmpty(installer) || !File.Exists(installer))
        {
            Emit(new { type = "error", message = "安装包还没下载好" });
            return false;
        }

        try
        {
            if (pending is not null)
            {
                WriteSettings(settings => settings["installAttempted"] = pending.Version);
            }

            _launchInstaller(installer);
            return true;
        }
        catch (Exception ex)
        {
            Emit(new { type = "error", message = ex.Message });
            return false;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
    }

    private async Task<ReleaseTarget?> FetchLatestAsync(bool allowPrerelease)
    {
        using var response = await SendAsync(
            $"{_apiBase}/releases?per_page=100",
            new[]
            {
                new KeyValuePair<string, string>("Accept", "application/vnd.github+json"),
                new KeyValuePair<string, string>("X-GitHub-Api-Version", "2022-11-28"),
            });

        var status = (int)response.StatusCode;
        if (status != 200)
        {
            var hint = status is 403 or 429
                ? "GitHub 接口限流，请稍后再试"
                : status == 404
                    ? "找不到发布记录，请确认仓库可访问"
                    : $"GitHub 接口返回 {status}";
            throw new InvalidOperationException(hint);
        }

        var body = await response.Content.ReadAsStringAsync();
        try
        {
            using var document = JsonDocument.Parse(body);
            return PickLatest(document.RootElement, _currentVersion, allowPrerelease);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"发布信息解析失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 从 release 列表挑可升级的最高版本：跳过 draft；稳定通道跳过 prerelease；
    /// 必须有严格高于当前版本的 NovelCrawler-Setup-*.exe，且资产名版本 == tag 版本。
    /// </summary>
    private static ReleaseTarget? PickLatest(JsonElement list, string current, bool allowPrerelease)
    {
        if (list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        ReleaseTarget? best = null;
        foreach (var release in list.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object) continue;
            if (GetBool(release, "draft")) continue;
            if (GetBool(release, "prerelease") && !allowPrerelease) continue;

            var version = GetString(release, "tag_name").TrimStart('v', 'V');
            if (string.IsNullOrEmpty(version) || CompareVersion(version, current) <= 0) continue;
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;

            JsonElement? asset = null;
            foreach (var item in assets.EnumerateArray())
            {
                if (SetupAssetPattern.IsMatch(GetString(item, "name")))
                {
                    asset = item;
                    break;
                }
            }

            if (asset is null) continue;

            var match = AssetVersionPattern.Match(GetString(asset.Value, "name"));
            if (match.Success && CompareVersion(match.Groups[1].Value, version) != 0) continue;

            var url = GetString(asset.Value, "browser_download_url");
            if (string.IsNullOrEmpty(url)) continue;

            var size = asset.Value.TryGetProperty("size", out var sizeElement) &&
                       sizeElement.ValueKind == JsonValueKind.Number &&
                       sizeElement.TryGetInt64(out var parsedSize)
                ? parsedSize
                : 0;
            var notes = GetString(release, "body");
            if (notes.Length > 2000) notes = notes[..2000];

            if (best is null || CompareVersion(version, best.Version) > 0)
            {
                best = new ReleaseTarget(version, url, size, GetString(asset.Value, "digest"), notes);
            }
        }

        return best;
    }

    private async Task RunDownloadAsync(ReleaseTarget target)
    {
        try
        {
            var file = await DownloadCoreAsync(target);
            lock (_gate)
            {
                _installer = file;
            }

            Emit(new { type = "downloaded", version = target.Version });
        }
        catch (Exception ex)
        {
            Emit(new { type = "error", message = ex.Message });
        }
        finally
        {
            lock (_gate)
            {
                _downloadTask = null;
            }
        }
    }

    private async Task<string> DownloadCoreAsync(ReleaseTarget target)
    {
        Directory.CreateDirectory(_updatesDir);
        var safeVersion = Regex.Replace(target.Version, @"[^\w.-]", "_");
        var dest = Path.Combine(_updatesDir, $"NovelCrawler-Setup-{safeVersion}.exe");
        var part = dest + ".part";
        var expected = target.Size;

        // 已下完且体积对得上：直接复用，别重复下几百 MB
        if (File.Exists(dest))
        {
            var length = SafeLength(dest);
            if ((expected > 0 && length == expected) || (expected <= 0 && length > 0))
            {
                EmitProgress(100, length, length, 0);
                return dest;
            }
        }

        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                var offset = SafeLength(part);
                if (expected > 0 && offset > expected)
                {
                    File.Delete(part);
                    offset = 0;
                }

                if (expected > 0 && offset == expected)
                {
                    lastError = null;
                    break;
                }

                var headers = offset > 0
                    ? new[] { new KeyValuePair<string, string>("Range", $"bytes={offset}-") }
                    : null;
                using var response = await SendAsync(target.Url, headers);
                var status = (int)response.StatusCode;
                if (status == 416)
                {
                    // 服务器认为范围越界：本地 .part 已经完整，后面用体积/摘要兜底
                    lastError = null;
                    break;
                }

                if (status != 200 && status != 206)
                {
                    throw new InvalidOperationException($"下载失败：HTTP {status}");
                }

                // 服务器忽略 Range（回 200）时必须从头写，否则会拼出坏文件
                var start = status == 206 ? offset : 0;
                if (start != offset)
                {
                    File.Delete(part);
                }

                await WriteBodyAsync(response, part, start, ParseTotal(response, start));
                lastError = null;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt < MaxAttempts)
                {
                    try
                    {
                        await Task.Delay(800 * attempt);
                    }
                    catch
                    {
                    }
                }
            }
        }

        if (lastError is not null)
        {
            throw new InvalidOperationException($"下载安装包失败：{lastError.Message}");
        }

        if (!File.Exists(part))
        {
            throw new InvalidOperationException("安装包没有落盘，请重试");
        }

        var size = SafeLength(part);
        if (expected > 0 && size != expected)
        {
            throw new InvalidOperationException($"安装包不完整（{size}/{expected} 字节），请重试");
        }

        var digest = target.Digest.Trim().ToLowerInvariant();
        if (digest.StartsWith("sha256:", StringComparison.Ordinal))
        {
            var actual = await Sha256Async(part);
            if (!string.Equals(actual, digest[7..], StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidOperationException("安装包校验失败（sha256 不匹配），已删除，请重试");
            }
        }

        File.Delete(dest);
        File.Move(part, dest);
        PruneOldInstallers(Path.GetFileName(dest));
        EmitProgress(100, size, size, 0);
        return dest;
    }

    private async Task WriteBodyAsync(HttpResponseMessage response, string part, long start, long total)
    {
        await using var network = await response.Content.ReadAsStreamAsync();
        await using var file = new FileStream(
            part,
            start > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            1 << 16,
            useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
        var written = start;
        var bytesPerSecond = 0d;
        var sampleAt = Environment.TickCount64;
        var sampleBytes = written;
        try
        {
            while (true)
            {
                int read;
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    try
                    {
                        read = await network.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw new TimeoutException("下载超时");
                    }
                }

                if (read <= 0) break;
                await file.WriteAsync(buffer.AsMemory(0, read));
                written += read;

                var now = Environment.TickCount64;
                var seconds = (now - sampleAt) / 1000d;
                if (seconds >= 0.4)
                {
                    bytesPerSecond = Math.Max(0, (written - sampleBytes) / seconds);
                    sampleAt = now;
                    sampleBytes = written;
                }

                EmitProgress(-1, written, total > 0 ? total : written, (long)bytesPerSecond);
            }

            await file.FlushAsync();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static long ParseTotal(HttpResponseMessage response, long start)
    {
        var range = response.Content.Headers.ContentRange;
        if (range is { HasLength: true, Length: { } length })
        {
            return length;
        }

        return response.Content.Headers.ContentLength is { } contentLength
            ? start + contentLength
            : 0;
    }

    private async Task<HttpResponseMessage> SendAsync(
        string url,
        KeyValuePair<string, string>[]? headers,
        int redirects = 0)
    {
        if (redirects > 8)
        {
            throw new InvalidOperationException("重定向次数过多");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        if (headers is not null)
        {
            foreach (var header in headers)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
        {
            var next = new Uri(new Uri(url), location).ToString();
            response.Dispose();
            return await SendAsync(next, headers, redirects + 1);
        }

        return response;
    }

    /// <summary>下载中 percent 传 -1，由字节数换算并按 200ms / 1MB 节流。</summary>
    private void EmitProgress(double percent, long transferred, long total, long bytesPerSecond)
    {
        if (percent < 0)
        {
            var now = Environment.TickCount64;
            if (now - _lastProgressAt < 200 && transferred - _lastProgressBytes < 1024 * 1024)
            {
                return;
            }
        }

        _lastProgressAt = Environment.TickCount64;
        _lastProgressBytes = transferred;
        if (total > 0)
        {
            transferred = Math.Min(transferred, total);
            if (percent < 0)
            {
                percent = Math.Min(100, transferred * 100d / total);
            }
        }

        Emit(new
        {
            type = "progress",
            percent = Math.Round(percent * 10) / 10,
            transferred,
            total,
            bytesPerSecond,
        });
    }

    private void Emit(object status)
    {
        try
        {
            _status(status);
        }
        catch
        {
        }
    }

    private static async Task<string> Sha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(await sha.ComputeHashAsync(stream)).ToLowerInvariant();
    }

    private void PruneOldInstallers(string keepName)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(_updatesDir))
            {
                var name = Path.GetFileName(path);
                if (string.Equals(name, keepName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!PartialFilePattern.IsMatch(name)) continue;
                try
                {
                    File.Delete(path);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private string TakeFailedInstall()
    {
        try
        {
            var attempted = ReadSettings()["installAttempted"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrEmpty(attempted))
            {
                return string.Empty;
            }

            if (CompareVersion(_currentVersion, attempted) >= 0)
            {
                WriteSettings(settings => settings["installAttempted"] = "");
                return string.Empty;
            }

            return attempted;
        }
        catch
        {
            return string.Empty;
        }
    }

    private JsonObject ReadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath) &&
                JsonNode.Parse(File.ReadAllText(_settingsPath)) is JsonObject settings)
            {
                return settings;
            }
        }
        catch
        {
        }

        return new JsonObject();
    }

    private void WriteSettings(Action<JsonObject> mutate)
    {
        try
        {
            var settings = ReadSettings();
            mutate(settings);
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(_settingsPath, settings.ToJsonString());
        }
        catch
        {
        }
    }

    private static long SafeLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string GetString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool GetBool(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.True;
    }

    /// <summary>语义化比较：1.7.9-dev.2 &lt; 1.7.9-dev.10 &lt; 1.7.9。</summary>
    internal static int CompareVersion(string a, string b)
    {
        var left = SplitVersion(a);
        var right = SplitVersion(b);
        for (var i = 0; i < 3; i++)
        {
            var diff = left.Numbers[i] - right.Numbers[i];
            if (diff != 0) return diff;
        }

        if (left.Dev is null && right.Dev is null) return 0;
        // 正式版大于同号的所有预发布，所以用 null 表示「比任何 dev 号都大」
        if (left.Dev is null) return 1;
        if (right.Dev is null) return -1;
        return left.Dev.Value.CompareTo(right.Dev.Value);
    }

    private static (int[] Numbers, int? Dev) SplitVersion(string value)
    {
        var text = (value ?? string.Empty).Trim().TrimStart('v', 'V');
        var dash = text.IndexOf('-');
        var core = dash >= 0 ? text[..dash] : text;
        var pre = dash >= 0 ? text[(dash + 1)..] : string.Empty;

        var numbers = new int[3];
        var parts = core.Split('.');
        for (var i = 0; i < 3 && i < parts.Length; i++)
        {
            numbers[i] = int.TryParse(parts[i], out var parsed) ? parsed : 0;
        }

        int? dev = null;
        if (!string.IsNullOrEmpty(pre))
        {
            var digits = Regex.Replace(pre, @"^dev\.?", string.Empty, RegexOptions.IgnoreCase);
            dev = int.TryParse(digits, out var parsedDev) ? parsedDev : 0;
        }

        return (numbers, dev);
    }

    private sealed record ReleaseTarget(string Version, string Url, long Size, string Digest, string Notes);
}
