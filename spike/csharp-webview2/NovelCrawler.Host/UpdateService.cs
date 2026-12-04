using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Host;

/// <summary>
/// 应用内更新：查 GitHub Releases（含 Dev 预发布通道）→ 各下载通道测速 →
/// Range 续传下载（可跨通道续传，按测速排序轮换）→ sha256 校验 → 拉起 NSIS 安装器。
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private const string DefaultApiBase = "https://api.github.com/repos/Origin-XiChen/NovelCrawler";
    private const string UserAgent = "NovelCrawler-Desktop";
    private const int MaxAttempts = 6;
    private const int ProbeBytes = 256 * 1024;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    /// <summary>内置下载通道；Prefix 拼在 github.com 资产地址前面。可用 updater.json 的 "mirrors" 数组追加自定义前缀。</summary>
    private static readonly DownloadChannel[] BuiltinChannels =
    {
        new("direct", "GitHub 直连", ""),
        new("ghproxy", "gh-proxy.com", "https://gh-proxy.com/"),
        new("ghfast", "ghfast.top", "https://ghfast.top/"),
        new("moeyy", "moeyy", "https://github.moeyy.xyz/"),
        new("ghproxynet", "ghproxy.net", "https://ghproxy.net/"),
        new("gitproxy", "gitproxy.click", "https://gitproxy.click/"),
    };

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
    private readonly Dictionary<string, ProbeResult> _probes = new();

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

    /// <summary>最近一次检查发现的可升级版本（托盘「检查更新」用）。无更新时为 null。</summary>
    public string? PendingVersion()
    {
        lock (_gate)
        {
            return _pending?.Version;
        }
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

            // 发现更新后异步测各通道速度，结果以 mirrors 事件回到界面供用户选择。
            _ = ProbeMirrorsSafelyAsync(found.Url);
        }
        catch (Exception ex)
        {
            Emit(new { type = "error", message = ex.Message });
        }
    }

    /// <summary>channel 传通道 id（direct/ghproxy/…）；传空或 "auto" 用上次保存的偏好，没有则按测速排序。</summary>
    public void StartDownload(string? channel)
    {
        if (!_packaged)
        {
            return;
        }

        var explicitChannel = !string.IsNullOrWhiteSpace(channel) && channel != "auto";
        if (explicitChannel)
        {
            WriteSettings(settings => settings["downloadChannel"] = channel);
        }

        var preferred = explicitChannel ? channel! : ReadPreferredChannel();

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
                _downloadTask = RunDownloadAsync(target, preferred);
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

    private string ReadPreferredChannel()
    {
        try
        {
            return ReadSettings()["downloadChannel"] is JsonValue value &&
                   value.TryGetValue<string>(out var text)
                ? text
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>内置通道 + updater.json 里 "mirrors": ["https://…/"] 追加的自定义前缀。</summary>
    private List<DownloadChannel> Channels()
    {
        var list = new List<DownloadChannel>(BuiltinChannels);
        try
        {
            if (ReadSettings()["mirrors"] is JsonArray custom)
            {
                var index = 0;
                foreach (var node in custom)
                {
                    var prefix = (node?.GetValue<string>() ?? string.Empty).Trim();
                    if (prefix.Length == 0 || !Uri.TryCreate(prefix, UriKind.Absolute, out var uri)) continue;
                    if (!prefix.EndsWith('/')) prefix += "/";
                    list.Add(new DownloadChannel($"custom{index++}", uri.Host, prefix));
                }
            }
        }
        catch
        {
        }

        return list;
    }

    private static string ChannelUrl(DownloadChannel channel, string url)
        => channel.Prefix.Length == 0 ? url : channel.Prefix + url;

    private async Task ProbeMirrorsSafelyAsync(string assetUrl)
    {
        try
        {
            var channels = Channels();
            var results = await Task.WhenAll(channels.Select(channel => ProbeChannelAsync(channel, assetUrl)));
            lock (_gate)
            {
                _probes.Clear();
                foreach (var probe in results)
                {
                    _probes[probe.Id] = new ProbeResult(probe.Ok, probe.Speed);
                }
            }

            Emit(new
            {
                type = "mirrors",
                mirrors = results
                    .Select(probe => new { id = probe.Id, name = probe.Name, speed = probe.Speed, ok = probe.Ok })
                    .ToArray(),
            });
        }
        catch
        {
        }
    }

    private async Task<(string Id, string Name, bool Ok, long Speed)> ProbeChannelAsync(DownloadChannel channel, string url)
    {
        var started = Environment.TickCount64;
        long bytes;
        bool alive;
        try
        {
            using var cts = new CancellationTokenSource(ProbeTimeout);
            (alive, bytes) = await ProbeReadAsync(ChannelUrl(channel, url), cts.Token);
        }
        catch
        {
            // 连接层失败（DNS/超时/HTTP 错误码）才算不可用
            alive = false;
            bytes = 0;
        }

        var elapsed = Math.Max(1, Environment.TickCount64 - started);
        return (channel.Id, channel.Name, alive, bytes * 1000 / elapsed);
    }

    /// <summary>
    /// 测一个通道：收到 2xx 就认为可用（真实网络下镜像可能只有几 KB/s，
    /// 读不完预算也要按已读字节给出速度，而不是误判"不可用"）。
    /// </summary>
    private async Task<(bool Alive, long Bytes)> ProbeReadAsync(
        string url,
        CancellationToken token,
        int redirects = 0)
    {
        if (redirects > 6)
        {
            return (false, 0);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.TryAddWithoutValidation("Range", $"bytes=0-{ProbeBytes - 1}");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400 && response.Headers.Location is { } location)
        {
            var next = new Uri(new Uri(url), location).ToString();
            return await ProbeReadAsync(next, token, redirects + 1);
        }

        if (status != 200 && status != 206)
        {
            return (false, 0);
        }

        long bytes = 0;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[16 * 1024];
            while (bytes < ProbeBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, ProbeBytes - bytes)), token);
                if (read <= 0) break;
                bytes += read;
            }
        }
        catch (OperationCanceledException)
        {
            // 8 秒预算内没读完：速度慢但通道活着，保留已读字节数
        }
        catch (Exception) when (bytes > 0)
        {
            // 读一半断了也给个下限速度，交给下载环节的重试兜底
        }

        return (true, bytes);
    }

    /// <summary>用户所选通道排最前，其余按测速降序；没测到速度的排后面但仍会参与轮换。</summary>
    private List<DownloadChannel> RankChannels(string preferredId)
    {
        Dictionary<string, ProbeResult> probes;
        lock (_gate)
        {
            probes = new Dictionary<string, ProbeResult>(_probes);
        }

        long SpeedOf(DownloadChannel channel) =>
            probes.TryGetValue(channel.Id, out var probe) && probe.Ok ? probe.Speed : -1;

        return Channels()
            .OrderByDescending(channel => !string.IsNullOrEmpty(preferredId) && channel.Id == preferredId)
            .ThenByDescending(SpeedOf)
            .ToList();
    }

    private async Task RunDownloadAsync(ReleaseTarget target, string preferredChannel)
    {
        try
        {
            var file = await DownloadCoreAsync(target, preferredChannel);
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

    private async Task<string> DownloadCoreAsync(ReleaseTarget target, string preferredChannel)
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

        // 每次尝试轮换一个通道（.part 跨通道续传安全，完整性由体积 + sha256 兜底）
        var channels = RankChannels(preferredChannel);
        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var channel = channels[(attempt - 1) % channels.Count];
            try
            {
                var offset = SafeLength(part);
                if (expected > 0 && offset > expected)
                {
                    File.Delete(part);
                    offset = 0;
                }

                if (!(expected > 0 && offset == expected))
                {
                    var headers = offset > 0
                        ? new[] { new KeyValuePair<string, string>("Range", $"bytes={offset}-") }
                        : null;
                    using var response = await SendAsync(ChannelUrl(channel, target.Url), headers);
                    var status = (int)response.StatusCode;
                    if (status != 416)
                    {
                        if (status != 200 && status != 206)
                        {
                            throw new InvalidOperationException($"下载失败：HTTP {status}（{channel.Name}）");
                        }

                        // 服务器忽略 Range（回 200）时必须从头写，否则会拼出坏文件
                        var start = status == 206 ? offset : 0;
                        if (start != offset)
                        {
                            File.Delete(part);
                        }

                        // 首选通道不限速（用户自己挑的，慢也认）；换道重试时如果持续低于
                        // 16KB/s 就直接放弃，别把几分钟耗在更慢的镜像上
                        var slowFloor = attempt == 1 ? 0 : 16 * 1024;
                        await WriteBodyAsync(response, part, start, ParseTotal(response, start), slowFloor);
                    }
                }

                // 校验放进循环：镜像回错误页/连接中途断掉都会被识别并换下个通道重试
                await VerifyInstallerAsync(part, expected, target.Digest);
                var size = SafeLength(part);
                File.Delete(dest);
                File.Move(part, dest);
                PruneOldInstallers(Path.GetFileName(dest));
                EmitProgress(100, size, size, 0);
                return dest;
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

        throw new InvalidOperationException($"下载安装包失败：{lastError?.Message}");
    }

    private static async Task VerifyInstallerAsync(string part, long expected, string digest)
    {
        if (!File.Exists(part))
        {
            throw new InvalidOperationException("安装包没有落盘，请重试");
        }

        var size = SafeLength(part);
        if (expected > 0 && size != expected)
        {
            throw new InvalidOperationException($"安装包不完整（{size}/{expected} 字节）");
        }

        // 卷首必须是 Windows 可执行文件（MZ）；镜像回 200 的 HTML 错误页会在这里被拦下
        var header = new byte[2];
        await using (var stream = File.OpenRead(part))
        {
            if (await stream.ReadAsync(header.AsMemory(0, 2)) < 2 || header[0] != 'M' || header[1] != 'Z')
            {
                File.Delete(part);
                throw new InvalidOperationException("下载内容不是有效的安装包，已丢弃");
            }
        }

        var normalized = (digest ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.StartsWith("sha256:", StringComparison.Ordinal))
        {
            var actual = await Sha256Async(part);
            if (!string.Equals(actual, normalized[7..], StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidOperationException("安装包校验失败（sha256 不匹配），已丢弃");
            }
        }
    }

    private async Task WriteBodyAsync(
        HttpResponseMessage response,
        string part,
        long start,
        long total,
        long slowFloorBytesPerSecond = 0)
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
        long slowSince = 0;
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

                    if (slowFloorBytesPerSecond > 0)
                    {
                        if (bytesPerSecond < slowFloorBytesPerSecond)
                        {
                            if (slowSince == 0) slowSince = now;
                            else if (now - slowSince >= 15_000)
                            {
                                throw new TimeoutException("通道速度过低，自动切换通道");
                            }
                        }
                        else
                        {
                            slowSince = 0;
                        }
                    }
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

    private sealed record DownloadChannel(string Id, string Name, string Prefix);

    private sealed record ProbeResult(bool Ok, long Speed);
}
