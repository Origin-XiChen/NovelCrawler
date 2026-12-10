using System.Buffers;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace NovelCrawler.Host;

/// <summary>
/// 应用内更新：查 GitHub Releases（含 Dev 预发布通道）→ 各下载通道测速 →
/// 多连接分块 Range 下载（可跨通道/跨重启续传）→ sha256 校验 → 拉起 NSIS 安装器。
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private const string DefaultApiBase = "https://api.github.com/repos/Origin-XiChen/NovelCrawler";
    private const string UserAgent = "NovelCrawler-Desktop";
    private const int MaxAttempts = 6;

    // 测速按下载器的真实形态来：多连接并行各读一小片，速度才能反映实际下载能力。
    // 只按单连接测会把「建立连接/TLS/302 跳转」的时间算进 256KB 传输里，快通道被严重低估。
    private const int ProbeSliceBytes = 128 * 1024;
    private const int ProbeMaxConnections = 6;

    // 多连接分块下载：每连接一个 Range 窗口，并发写同一个 .part 的不同偏移。
    // 单连接在校园网/镜像上经常只有几百 KB/s，6 连接基本能把链路吃满。
    private const int DefaultConnections = 6;
    private const int MaxConnections = 12;
    private const long ParallelMinSize = 4L * 1024 * 1024; // 小于 4MB 不值得分块
    private const long ChunkMinSize = 2L * 1024 * 1024;    // 每块至少 2MB，连接数按文件大小收缩
    private const long StateLagBytes = 1024 * 1024;        // 状态永远滞后 1MB 记账，防断电后"假完成"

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
        @"^NovelCrawler-Setup-.*\.exe(\.part(\.json(\.tmp)?)?)?$",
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
            _ = ProbeMirrorsSafelyAsync(found.Url, found.Size);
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

    /// <summary>界面「重新测速」：对最近发现的升级包重跑一遍通道测速。</summary>
    public void ProbeMirrors()
    {
        ReleaseTarget? target;
        lock (_gate)
        {
            target = _pending;
        }

        if (target is null)
        {
            return;
        }

        _ = ProbeMirrorsSafelyAsync(target.Url, target.Size);
    }

    private async Task ProbeMirrorsSafelyAsync(string assetUrl, long assetSize)
    {
        try
        {
            var channels = Channels();
            var results = await Task.WhenAll(channels.Select(channel => ProbeChannelAsync(channel, assetUrl, assetSize)));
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

    private async Task<(string Id, string Name, bool Ok, long Speed)> ProbeChannelAsync(
        DownloadChannel channel,
        string url,
        long size)
    {
        var slices = BuildProbeSlices(size, Math.Clamp(ConnectionCount(), 1, ProbeMaxConnections));
        using var cts = new CancellationTokenSource(ProbeTimeout);
        var results = await Task.WhenAll(slices.Select(async slice =>
        {
            try
            {
                return await ProbeReadAsync(ChannelUrl(channel, url), slice.From, slice.Length, cts.Token);
            }
            catch
            {
                // 连接层失败（DNS/超时/HTTP 错误码）才算不可用
                return (Alive: false, Bytes: 0L, ReadMs: 0L);
            }
        }));

        if (!results.Any(result => result.Alive))
        {
            return (channel.Id, channel.Name, false, 0);
        }

        // 聚合口径 = 各片已读字节之和 / 最慢一片的纯读取耗时（不含建连与跳转）
        var bytes = results.Sum(result => result.Bytes);
        var readMs = results.Where(result => result.Bytes > 0).Select(result => result.ReadMs).DefaultIfEmpty(1).Max();
        return (channel.Id, channel.Name, true, bytes * 1000 / Math.Max(1, readMs));
    }

    /// <summary>把测速切成并行小片：优先沿文件均分偏移，避免所有连接读同一段缓存。</summary>
    private static (long From, int Length)[] BuildProbeSlices(long size, int connections)
    {
        if (connections <= 1 || size <= 0)
        {
            var length = size > 0 ? (int)Math.Min(ProbeSliceBytes, size) : ProbeSliceBytes;
            return [(0, length)];
        }

        var count = (int)Math.Min(connections, Math.Max(1, size / ProbeSliceBytes));
        var maxStart = Math.Max(0, size - ProbeSliceBytes);
        var slices = new (long From, int Length)[count];
        for (var i = 0; i < count; i++)
        {
            var from = count == 1 ? 0 : maxStart * i / (count - 1);
            var length = (int)Math.Min(ProbeSliceBytes, Math.Max(1, size - from));
            slices[i] = (from, length);
        }

        return slices;
    }

    /// <summary>
    /// 测一片：收到 2xx 就认为可用（镜像可能只有几 KB/s，读不完预算也要按已读字节给出速度）；
    /// 速度只按 ReadMs（拿到响应头之后的纯读取窗口）计算。
    /// </summary>
    private async Task<(bool Alive, long Bytes, long ReadMs)> ProbeReadAsync(
        string url,
        long from,
        int length,
        CancellationToken token,
        int redirects = 0)
    {
        if (redirects > 6)
        {
            return (false, 0, 0);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.TryAddWithoutValidation("Range", $"bytes={from}-{from + length - 1}");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400 && response.Headers.Location is { } location)
        {
            var next = new Uri(new Uri(url), location).ToString();
            return await ProbeReadAsync(next, from, length, token, redirects + 1);
        }

        if (status != 200 && status != 206)
        {
            return (false, 0, 0);
        }

        long bytes = 0;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[16 * 1024];
            while (bytes < length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - bytes)), token);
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

        stopwatch.Stop();
        return (true, bytes, Math.Max(1, stopwatch.ElapsedMilliseconds));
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
        var statePath = part + ".json";
        var expected = target.Size;
        var parallelEnabled = expected >= ParallelMinSize && ConnectionCount() > 1;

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

        // 有上一版安装包时先试 blockmap 差分：只下变化的块，失败自动回退全量
        if (await TryDeltaAsync(target, dest, part, statePath))
        {
            return dest;
        }

        // 每次尝试轮换一个通道（.part 跨通道续传安全，完整性由体积 + sha256 兜底）
        var channels = RankChannels(preferredChannel);
        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var channel = channels[(attempt - 1) % channels.Count];
            try
            {
                // 并行状态文件以磁盘为准：.part 在分块模式下被预分配到全长，
                // 文件长度不能代表"下完了"，必须看状态里记录的有效字节数。
                var hasState = File.Exists(statePath);
                var stored = hasState ? TryLoadParallelState(statePath, expected) : null;
                if (hasState && stored is null)
                {
                    // 状态损坏或与目标不符：预分配过的 .part 无法判断已写范围，整体重来
                    SafeDelete(statePath);
                    SafeDelete(part);
                }

                if (stored is not null && SafeLength(part) != stored.Total)
                {
                    // 数据没了（例如上一轮校验失败被删），状态作废
                    stored = null;
                    SafeDelete(statePath);
                }

                var partComplete = stored is not null
                    ? SumReceived(stored.Received) >= stored.Total
                    : expected > 0 && SafeLength(part) == expected;

                if (!partComplete)
                {
                    var offset = SafeLength(part);
                    if (expected > 0 && offset > expected)
                    {
                        ResetPart(part);
                        offset = 0;
                    }

                    // 首选通道不限速（用户自己挑的，慢也认）；换道重试时如果持续低于
                    // 16KB/s 就直接放弃，别把几分钟耗在更慢的镜像上
                    var slowFloor = attempt == 1 ? 0 : 16 * 1024;
                    var done = false;
                    if (stored is not null || parallelEnabled)
                    {
                        done = await ParallelDownloadAsync(channel, target.Url, part, expected, slowFloor);
                        if (!done)
                        {
                            // 通道忽略 Range（分块请求被回 200）：清理半截数据，改走单连接
                            ResetPart(part);
                            offset = 0;
                        }
                    }

                    if (!done && !(expected > 0 && offset == expected))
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

                            await WriteBodyAsync(response, part, start, ParseTotal(response, start), slowFloor);
                        }
                    }
                }

                // 校验放进循环：镜像回错误页/连接中途断掉都会被识别并换下个通道重试
                await VerifyInstallerAsync(part, expected, target.Digest);
                var size = SafeLength(part);
                File.Delete(dest);
                File.Move(part, dest);
                SafeDelete(statePath);
                SafeDelete(statePath + ".tmp");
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

    /// <summary>
    /// 用本地保留的上一版安装包做 blockmap 差分：只下载变化的块。
    /// 任何环节不成立（没有旧包/通道不支持 Range/复用率太低/校验失败）都静默回退全量，
    /// 绝不因为它让更新失败。
    /// </summary>
    private async Task<bool> TryDeltaAsync(
        ReleaseTarget target, string dest, string part, string statePath)
    {
        if (target.Size < ParallelMinSize) return false;
        var baseline = FindBaseline(dest);
        if (baseline is null) return false;
        var oldMatch = AssetVersionPattern.Match(Path.GetFileName(baseline));
        if (!oldMatch.Success) return false;
        var oldVersion = oldMatch.Groups[1].Value;
        if (string.Equals(oldVersion, target.Version, StringComparison.OrdinalIgnoreCase)) return false;

        var safeOld = Regex.Replace(oldVersion, @"[^\w.-]", "_");
        var safeNew = Regex.Replace(target.Version, @"[^\w.-]", "_");
        var oldMapPath = Path.Combine(_updatesDir, $"blockmap-{safeOld}.json");
        var newMapPath = Path.Combine(_updatesDir, $"blockmap-{safeNew}.json");

        var webBase = _apiBase.Replace(
            "://api.github.com/repos/", "://github.com/", StringComparison.Ordinal);
        var oldUrl =
            $"{webBase}/releases/download/v{oldVersion}/NovelCrawler-Setup-{oldVersion}.exe.blockmap";
        var newUrl = target.Url + ".blockmap";

        foreach (var channel in RankChannels("").Take(3))
        {
            try
            {
                await FetchSmallAsync(ChannelUrl(channel, oldUrl), oldMapPath);
                await FetchSmallAsync(ChannelUrl(channel, newUrl), newMapPath);
                var oldMap = BlockmapDelta.Parse(oldMapPath);
                var newMap = BlockmapDelta.Parse(newMapPath);
                if (newMap.Total != target.Size) continue;

                var index = BlockmapDelta.Index(baseline, oldMap);
                if (index.Count == 0) continue;
                var (ranges, reuse) = BlockmapDelta.Plan(newMap, index);
                // 复用不到一成，省不下多少，直接走全量更省事
                if (reuse < target.Size / 10) continue;

                EmitProgress(-1, reuse, target.Size, 0);
                BlockmapDelta.CopyReused(baseline, part, newMap, index);
                long received = reuse;
                foreach (var range in ranges)
                {
                    await DownloadRangeAsync(channel, target.Url, part, range);
                    received += range.Size;
                    EmitProgress(-1, received, target.Size, 0);
                }

                await VerifyInstallerAsync(part, target.Size, target.Digest);
                var size = SafeLength(part);
                File.Delete(dest);
                File.Move(part, dest);
                SafeDelete(statePath);
                SafeDelete(statePath + ".tmp");
                PruneOldInstallers(Path.GetFileName(dest));
                EmitProgress(100, size, size, 0);
                return true;
            }
            catch (OperationCanceledException)
            {
                SafeDelete(part);
                SafeDelete(statePath);
                throw;
            }
            catch (Exception)
            {
                SafeDelete(part);
                SafeDelete(statePath);
                // 换下一个通道再试；都不行就让上层走全量
            }
            finally
            {
                SafeDelete(oldMapPath);
                SafeDelete(newMapPath);
            }
        }
        return false;
    }

    /// <summary>本地保留的其它版本安装包（用于差分基线）。</summary>
    private string? FindBaseline(string dest)
    {
        try
        {
            var targetName = Path.GetFileName(dest);
            return Directory.EnumerateFiles(_updatesDir, "NovelCrawler-Setup-*.exe")
                .Where(path =>
                {
                    var name = Path.GetFileName(path);
                    return !name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                           !string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase) &&
                           SafeLength(path) > ParallelMinSize;
                })
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task FetchSmallAsync(string url, string path)
    {
        using var response = await SendAsync(url, null);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"下载 blockmap 失败：HTTP {(int)response.StatusCode}");
        }
        await using var input = await response.Content.ReadAsStreamAsync();
        await using var output = File.Create(path);
        await input.CopyToAsync(output);
        if (output.Length < 1024) throw new InvalidDataException("blockmap 内容过小");
    }

    /// <summary>按缺失块区间下载并写入 .part 对应偏移；通道不支持 206 时抛异常回退全量。</summary>
    private async Task DownloadRangeAsync(
        DownloadChannel channel, string assetUrl, string part, BlockmapDelta.Missing range)
    {
        var headers = new[]
        {
            new KeyValuePair<string, string>(
                "Range", $"bytes={range.Offset}-{range.Offset + range.Size - 1}"),
        };
        using var response = await SendAsync(ChannelUrl(channel, assetUrl), headers);
        if ((int)response.StatusCode != 206)
        {
            throw new RangeNotSupportedException();
        }
        await using var input = await response.Content.ReadAsStreamAsync();
        await using var output = new FileStream(
            part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        output.Position = range.Offset;
        var buffer = new byte[128 * 1024];
        long written = 0;
        int read;
        while ((read = await input.ReadAsync(buffer)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read));
            written += read;
        }
        if (written != range.Size)
        {
            throw new IOException($"分块数据不完整（{written}/{range.Size}）");
        }
    }

    /// <summary>
    /// 多连接分块下载。返回 false 表示通道忽略 Range（回了 200），调用方应
    /// 清理 .part 后改走单连接；其余失败直接抛出交给通道轮换。
    /// </summary>
    private async Task<bool> ParallelDownloadAsync(
        DownloadChannel channel,
        string assetUrl,
        string part,
        long total,
        long slowFloorBytesPerSecond)
    {
        if (total <= 0)
        {
            return false; // 不知道总长就没法分块
        }

        var statePath = part + ".json";
        var stored = TryLoadParallelState(statePath, total);
        if (stored is null && File.Exists(statePath))
        {
            // 状态损坏或与目标不符：预分配过的 .part 无法判断已写范围，整体重来
            SafeDelete(statePath);
            SafeDelete(part);
        }

        (long Start, long Length)[] chunks;
        long[] received;
        if (stored is not null)
        {
            chunks = SplitChunks(total, stored.Connections);
            received = stored.Received;
            if (SafeLength(part) != total)
            {
                // 文件被删或长度异常：记录作废，从头分块
                Array.Clear(received);
                SafeDelete(statePath);
            }
        }
        else
        {
            chunks = SplitChunks(total, ConnectionCount());
            received = new long[chunks.Length];
            // 继承旧单连接续传的进度：顺序写入意味着 [0, existing) 是有效前缀
            var carry = Math.Min(SafeLength(part), total);
            for (var i = 0; i < chunks.Length && carry > 0; i++)
            {
                var take = Math.Min(carry, chunks[i].Length);
                received[i] = take;
                carry -= take;
            }
        }

        using var file = new FileStream(
            part,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            1 << 16,
            FileOptions.Asynchronous);
        file.SetLength(total);
        var handle = file.SafeFileHandle;

        // 预分配后先落一份状态：哪怕 1 秒内就被杀掉，下次也不会把
        // "预分配成全长的 .part" 误判成下载完成（真的完成必须看 received 总和）
        SaveParallelState(statePath, total, chunks.Length, received, 0);

        using var cts = new CancellationTokenSource();
        using var stateCts = new CancellationTokenSource();
        var chunkTasks = new Task[chunks.Length];
        var slowAbort = 0;

        var stateWriter = Task.Run(async () =>
        {
            while (!stateCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1000, stateCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                SaveParallelState(statePath, total, chunks.Length, received, StateLagBytes);
            }
        });

        var meter = Task.Run(async () =>
        {
            var lastAt = Environment.TickCount64;
            var lastBytes = SumReceived(received);
            long slowSince = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var now = Environment.TickCount64;
                var sum = SumReceived(received);
                var seconds = (now - lastAt) / 1000d;
                if (seconds <= 0) continue;
                var speed = (long)Math.Max(0, (sum - lastBytes) / seconds);
                lastAt = now;
                lastBytes = sum;
                EmitProgress(-1, sum, total, speed);

                if (slowFloorBytesPerSecond <= 0) continue;
                if (speed < slowFloorBytesPerSecond)
                {
                    if (slowSince == 0)
                    {
                        slowSince = now;
                    }
                    else if (now - slowSince >= 15_000)
                    {
                        Interlocked.Exchange(ref slowAbort, 1);
                        cts.Cancel();
                        return;
                    }
                }
                else
                {
                    slowSince = 0;
                }
            }
        });

        Exception? failure = null;
        try
        {
            for (var i = 0; i < chunks.Length; i++)
            {
                var index = i;
                chunkTasks[i] = RunChunkGuardedAsync(channel, assetUrl, handle, chunks[index], received, index, cts);
            }

            await Task.WhenAll(chunkTasks);
        }
        catch
        {
            // 具体原因在下面从任务里提取：WhenAll 抛出的可能只是被连带取消的 OCE
        }
        finally
        {
            cts.Cancel();
            stateCts.Cancel();
            try
            {
                await stateWriter;
            }
            catch
            {
            }
            try
            {
                await meter;
            }
            catch
            {
            }

            // 进程内数据已落盘可见：按精确值记账（最终仍由 sha256 兜底）
            SaveParallelState(statePath, total, chunks.Length, received, 0);
        }

        failure = chunkTasks
            .Where(task => task.Exception is not null)
            .SelectMany(task => task.Exception!.InnerExceptions)
            .FirstOrDefault(error => error is not OperationCanceledException);

        if (failure is RangeNotSupportedException)
        {
            return false;
        }

        // 防御：绝不把不完整的文件当成功 —— 预分配的 .part 长度天然等于全长，
        // 完成与否只能看各分块已写字节的总和
        if (SumReceived(received) >= total)
        {
            return true;
        }

        if (Volatile.Read(ref slowAbort) == 1)
        {
            throw new TimeoutException("通道速度过低，自动切换通道");
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        throw new TimeoutException("下载被中断，请重试");
    }

    /// <summary>分块任务失败时立刻取消其他连接，避免整体等它跑满。</summary>
    private async Task RunChunkGuardedAsync(
        DownloadChannel channel,
        string assetUrl,
        SafeFileHandle handle,
        (long Start, long Length) chunk,
        long[] received,
        int index,
        CancellationTokenSource cts)
    {
        try
        {
            await DownloadChunkAsync(channel, assetUrl, handle, chunk, received, index, cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            cts.Cancel();
            throw;
        }
    }

    private async Task DownloadChunkAsync(
        DownloadChannel channel,
        string assetUrl,
        SafeFileHandle handle,
        (long Start, long Length) chunk,
        long[] received,
        int index,
        CancellationToken token)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await ReadChunkAsync(channel, assetUrl, handle, chunk, received, index, token);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (RangeNotSupportedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt < MaxAttempts)
                {
                    try
                    {
                        await Task.Delay(600 * attempt, token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                }
            }
        }

        throw new InvalidOperationException($"分块 {index + 1} 下载失败：{lastError?.Message}", lastError);
    }

    private async Task ReadChunkAsync(
        DownloadChannel channel,
        string assetUrl,
        SafeFileHandle handle,
        (long Start, long Length) chunk,
        long[] received,
        int index,
        CancellationToken token)
    {
        var have = Interlocked.Read(ref received[index]);
        if (have >= chunk.Length)
        {
            return;
        }

        var from = chunk.Start + have;
        var to = chunk.Start + chunk.Length - 1; // HTTP Range 的 end 是闭区间
        using var response = await SendAsync(
            ChannelUrl(channel, assetUrl),
            new[] { new KeyValuePair<string, string>("Range", $"bytes={from}-{to}") },
            token);
        var status = (int)response.StatusCode;
        if (status == 200)
        {
            // 通道忽略了 Range（回整包）：分块模式不成立
            throw new RangeNotSupportedException();
        }

        if (status != 206)
        {
            throw new InvalidOperationException($"下载失败：HTTP {status}（{channel.Name}）");
        }

        var contentRange = response.Content.Headers.ContentRange;
        if (contentRange?.From is { } rangeFrom && rangeFrom != from)
        {
            throw new InvalidOperationException("服务器返回的分块范围不符");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
        var position = from;
        var end = chunk.Start + chunk.Length; // 块末偏移（不含）
        try
        {
            while (position < end)
            {
                int read;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    try
                    {
                        read = await stream.ReadAsync(
                            buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - position)),
                            timeout.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException("下载超时");
                    }
                }

                if (read <= 0) break;
                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), position, token);
                position += read;
                received[index] = position - chunk.Start;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (position < end)
        {
            throw new IOException("分块下载提前结束");
        }
    }

    private static int ConnectionCount()
    {
        var raw = Environment.GetEnvironmentVariable("NOVELCRAWLER_UPDATE_CONNECTIONS");
        if (int.TryParse(raw, out var parsed))
        {
            return Math.Clamp(parsed, 1, MaxConnections);
        }

        return DefaultConnections;
    }

    /// <summary>把 [0,total) 均分成若干块；文件越小用的连接越少。</summary>
    private static (long Start, long Length)[] SplitChunks(long total, int connections)
    {
        var count = (int)Math.Clamp(total / ChunkMinSize, 1L, Math.Max(1, connections));
        var size = total / count;
        var chunks = new (long Start, long Length)[count];
        var position = 0L;
        for (var i = 0; i < count; i++)
        {
            var length = i == count - 1 ? total - position : size;
            chunks[i] = (position, length);
            position += length;
        }

        return chunks;
    }

    private static long SumReceived(long[] received)
    {
        var sum = 0L;
        for (var i = 0; i < received.Length; i++)
        {
            sum += Interlocked.Read(ref received[i]);
        }

        return sum;
    }

    private static void ResetPart(string part)
    {
        SafeDelete(part);
        SafeDelete(part + ".json");
        SafeDelete(part + ".json.tmp");
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 读取分块状态：{ version, total, connections, received[] }。
    /// 只要和预期不符就返回 null（调用方负责清理，预分配过的 .part 不可信）。
    /// </summary>
    private static ParallelState? TryLoadParallelState(string path, long expected)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("total", out var totalElement) || !totalElement.TryGetInt64(out var total)) return null;
            if (total <= 0 || (expected > 0 && total != expected)) return null;
            if (!root.TryGetProperty("connections", out var countElement) || !countElement.TryGetInt32(out var count)) return null;
            if (!root.TryGetProperty("received", out var receivedElement) ||
                receivedElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var chunks = SplitChunks(total, Math.Clamp(count, 1, MaxConnections));
            if (receivedElement.GetArrayLength() != chunks.Length) return null;

            var received = new long[chunks.Length];
            var index = 0;
            foreach (var item in receivedElement.EnumerateArray())
            {
                if (!item.TryGetInt64(out var value)) return null;
                received[index] = Math.Clamp(value, 0, chunks[index].Length);
                index++;
            }

            return new ParallelState(total, chunks.Length, received);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>原子写入分块状态；lag 用于让记账落后于已写字节，防断电后"假完成"。</summary>
    private static void SaveParallelState(string path, long total, int connections, long[] received, long lag)
    {
        try
        {
            var snapshot = new long[received.Length];
            for (var i = 0; i < received.Length; i++)
            {
                var value = Interlocked.Read(ref received[i]);
                snapshot[i] = value > lag ? value - lag : 0;
            }

            var node = new JsonObject
            {
                ["version"] = 1,
                ["total"] = total,
                ["connections"] = connections,
                ["received"] = new JsonArray(snapshot.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            };
            var temp = path + ".tmp";
            File.WriteAllText(temp, node.ToJsonString());
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
        }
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
        bool validHeader;
        await using (var stream = File.OpenRead(part))
        {
            validHeader = await stream.ReadAsync(header.AsMemory(0, 2)) >= 2 &&
                          header[0] == 'M' &&
                          header[1] == 'Z';
        }

        // 删除必须在文件句柄释放之后：Windows 上带打开句柄的文件删不掉
        if (!validHeader)
        {
            File.Delete(part);
            throw new InvalidOperationException("下载内容不是有效的安装包，已丢弃");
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
        CancellationToken token = default,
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

        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
        {
            var next = new Uri(new Uri(url), location).ToString();
            response.Dispose();
            return await SendAsync(next, headers, token, redirects + 1);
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

    /// <summary>
    /// 只留两份完整安装包：刚下好的这版 + 最近一版旧包（下次更新做差分基线）。
    /// .part 与状态文件一律清掉。
    /// </summary>
    private void PruneOldInstallers(string keepName)
    {
        try
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { keepName };
            var previous = Directory.EnumerateFiles(_updatesDir, "NovelCrawler-Setup-*.exe")
                .Select(path => new FileInfo(path))
                .Where(info => !info.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                .Where(info => !keep.Contains(info.Name))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .FirstOrDefault();
            if (previous is not null) keep.Add(previous.Name);

            foreach (var path in Directory.EnumerateFiles(_updatesDir))
            {
                var name = Path.GetFileName(path);
                if (keep.Contains(name)) continue;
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

    private sealed record ParallelState(long Total, int Connections, long[] Received);

    /// <summary>通道对分块 Range 请求回了 200（整包），分块模式不成立。</summary>
    private sealed class RangeNotSupportedException : Exception
    {
        public RangeNotSupportedException() : base("下载通道不支持分块请求")
        {
        }
    }
}
