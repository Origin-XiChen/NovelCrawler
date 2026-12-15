using System.Collections.Concurrent;
using System.Net;
using System.Text;
using NovelCrawler.Backend.Verify;

namespace NovelCrawler.Backend.Comic;

public sealed class ComicHttpException : Exception
{
    public int Status { get; }

    public ComicHttpException(string message, int status = 0) : base(message) => Status = status;
}

public sealed record ComicResponse(int Status, byte[] Body, string Text, string ContentType, string Reason = "");

/// <summary>漫画网络层：对齐 novel/comic.py 的 _get/_req_plain 与 fetcher.fetch_bytes 语义。</summary>
public sealed class ComicHttp
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36";

    private static readonly string[] UaPool =
    {
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/119.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/118.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:109.0) Gecko/20100101 Firefox/121.0",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:120.0) Gecko/20100101 Firefox/120.0",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.1 Safari/605.1.15",
        "Mozilla/5.0 (Windows NT 10.0; WOW64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
    };

    private static readonly ConcurrentDictionary<string, HostGate> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, HttpClient> Clients = new(StringComparer.Ordinal);

    static ComicHttp()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly Func<string?> _proxyProvider;

    public ComicHttp(Func<string?>? proxyProvider = null, VerifyStore? verify = null)
    {
        _proxyProvider = proxyProvider ?? (() => null);
        Verify = verify;
    }

    /// <summary>验证中心存储：401/403 自动带已验证 cookies（同验证时 UA）重试，无则登记待验证。</summary>
    public VerifyStore? Verify { get; set; }

    private static string PendingName(string? group)
    {
        if (string.IsNullOrWhiteSpace(group)) return "漫画";
        if (group.StartsWith("copymanga", StringComparison.OrdinalIgnoreCase)) return "拷贝漫画";
        return group;
    }

    private ComicResponse? TryVerifyRetry(
        string target,
        string method,
        IReadOnlyDictionary<string, string>? headers,
        IReadOnlyDictionary<string, string>? form,
        int timeout,
        string? group)
    {
        var verify = Verify;
        if (verify is null) return null;
        var saved = verify.GetCookies(target);
        if (saved is null)
        {
            verify.AddPending(target, PendingName(group));
            return null;
        }
        var retryHeaders = new Dictionary<string, string>(StringComparer.Ordinal);
        if (headers is not null)
        {
            foreach (var (key, value) in headers) retryHeaders[key] = value;
        }
        retryHeaders["User-Agent"] = saved.Value.Ua;
        var cookie = verify.CookieHeaderFor(target);
        if (cookie.Length > 0) retryHeaders["Cookie"] = cookie;
        try
        {
            var retried = SendOnce(target, method, retryHeaders, form, timeout, group, 0.20, 4);
            if (retried.Status is 401 or 403)
            {
                verify.Remove(target);
                verify.AddPending(target, PendingName(group));
                return null;
            }
            if (retried.Status < 400)
            {
                verify.MarkUsedOk(target);
            }
            return retried;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    /// <summary>_get：429/503 限流退避、5xx 退避重试、4xx 重试后失败（对齐 Python raise_for_status 被重试捕获的行为）。</summary>
    public ComicResponse Get(
        string url,
        string method = "GET",
        IReadOnlyDictionary<string, string>? headers = null,
        IReadOnlyDictionary<string, string>? form = null,
        int timeout = 20,
        int retries = 2,
        string? group = null,
        IReadOnlyDictionary<string, string>? query = null)
    {
        Exception? last = null;
        var verifyTried = false;
        for (var i = 0; i <= retries; i++)
        {
            try
            {
                var target = query is { Count: > 0 } ? AppendQuery(url, query) : url;
                var response = SendOnce(target, method, headers, form, timeout, group, interval: 0.20, concurrency: 4);
                if (response.Status is 401 or 403 && !verifyTried)
                {
                    verifyTried = true;
                    var retried = TryVerifyRetry(target, method, headers, form, timeout, group);
                    if (retried is not null) response = retried;
                }
                if (response.Status is 429 or 503)
                {
                    Penalize(url, group, 4, 5.0);
                    last = new ComicHttpException($"HTTP {response.Status}(访问过频/限流): {url}", response.Status);
                    continue;
                }
                if (response.Status >= 500)
                {
                    last = new ComicHttpException($"HTTP {response.Status}: {url}", response.Status);
                    if (i < retries) Thread.Sleep(TimeSpan.FromSeconds(1.5 * (i + 1)));
                    continue;
                }
                if (response.Status >= 400)
                {
                    // requests.raise_for_status() 的文案："{status} Client Error: {reason} for url: {含查询串的完整地址}"
                    var reason = response.Reason.Length > 0 ? response.Reason : ((HttpStatusCode)response.Status).ToString();
                    last = new ComicHttpException(
                        $"{response.Status} Client Error: {reason} for url: {target}", response.Status);
                    if (i < retries) Thread.Sleep(TimeSpan.FromSeconds(1.5 * (i + 1)));
                    continue;
                }
                return response;
            }
            catch (ComicHttpException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                last = ex;
                if (i < retries) Thread.Sleep(TimeSpan.FromSeconds(1.5 * (i + 1)));
            }
        }
        // 网络层异常原样抛出，PyErrorName 才能映射成 ConnectionError/ReadTimeout
        throw last ?? new ComicHttpException($"请求失败: {url}");
    }

    /// <summary>单次请求（不重试）：拷贝漫画 210/封禁判定需要拿到原始状态码自行处理。</summary>
    public ComicResponse SendRaw(
        string url,
        string method = "GET",
        IReadOnlyDictionary<string, string>? headers = null,
        IReadOnlyDictionary<string, string>? form = null,
        IReadOnlyDictionary<string, string>? query = null,
        int timeout = 20,
        string? group = null,
        double interval = 0.20,
        int concurrency = 4)
    {
        var target = query is { Count: > 0 } ? AppendQuery(url, query) : url;
        return SendOnce(target, method, headers, form, timeout, group, interval, concurrency);
    }

    /// <summary>_req_plain：lazy 分页用的裸请求，失败返回 null。</summary>
    public ComicResponse? GetPlain(
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        int timeout = 20,
        string? group = null)
    {
        try
        {
            var response = SendOnce(url, "GET", headers, null, timeout, group, interval: 0.25, concurrency: 3);
            if (response.Status is 429 or 503)
            {
                Penalize(url, group, 3, 5.0);
                return null;
            }
            if (response.Status >= 400) return null;
            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    /// <summary>fetch_bytes(expect_image=True)：图片下载，失败返回 null，不做静默错误页采信。</summary>
    public byte[]? FetchImage(
        string url,
        string referer,
        int timeout = 30,
        string? group = null,
        Func<CancellationToken>? cancellation = null)
    {
        var proxy = _proxyProvider();
        var client = ClientFor(proxy);
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            cancellation?.Invoke().ThrowIfCancellationRequested();
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Get, url);
                message.Headers.TryAddWithoutValidation("User-Agent", UaPool[Random.Shared.Next(UaPool.Length)]);
                message.Headers.TryAddWithoutValidation("Accept",
                    "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
                message.Headers.TryAddWithoutValidation("Referer", referer);
                var host = GateKey(url, group);
                var gate = Gates.GetOrAdd(host, _ => new HostGate(6));
                gate.Enter(0.15);
                try
                {
                    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
                    using var linked = cancellation is null
                        ? timeoutCts
                        : CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellation());
                    using var response = client.SendAsync(message, HttpCompletionOption.ResponseContentRead, linked.Token)
                        .GetAwaiter().GetResult();
                    HttpResponseMessage? verifyResponse = null;
                    try
                    {
                        var active = response;
                        if ((int)response.StatusCode is 401 or 403 && Verify is not null)
                        {
                            var saved = Verify.GetCookies(url);
                            if (saved is not null)
                            {
                                using var retryMessage = new HttpRequestMessage(HttpMethod.Get, url);
                                retryMessage.Headers.TryAddWithoutValidation("User-Agent", saved.Value.Ua);
                                retryMessage.Headers.TryAddWithoutValidation("Accept",
                                    "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
                                retryMessage.Headers.TryAddWithoutValidation("Referer", referer);
                                var cookie = Verify.CookieHeaderFor(url);
                                if (cookie.Length > 0)
                                {
                                    retryMessage.Headers.TryAddWithoutValidation("Cookie", cookie);
                                }
                                verifyResponse = client.SendAsync(retryMessage,
                                        HttpCompletionOption.ResponseContentRead, linked.Token)
                                    .GetAwaiter().GetResult();
                                if ((int)verifyResponse.StatusCode is 401 or 403)
                                {
                                    Verify.Remove(url);
                                    Verify.AddPending(url, PendingName(group));
                                }
                                else
                                {
                                    if ((int)verifyResponse.StatusCode < 400) Verify.MarkUsedOk(url);
                                    active = verifyResponse;
                                }
                            }
                            else
                            {
                                Verify.AddPending(url, PendingName(group));
                            }
                        }
                        if (active.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable ||
                            (int)active.StatusCode == 210)
                        {
                            gate.Penalty(5);
                            last = new ComicHttpException($"HTTP {(int)active.StatusCode}");
                            continue;
                        }
                        active.EnsureSuccessStatusCode();
                        var bytes = active.Content.ReadAsByteArrayAsync(linked.Token).GetAwaiter().GetResult();
                        if (!LooksLikeImage(bytes) || bytes.Length < 1000)
                        {
                            gate.Penalty(2);
                            last = new ComicHttpException($"非图片内容({bytes.Length}B,疑似限流/错误页)");
                            continue;
                        }
                        return bytes;
                    }
                    finally
                    {
                        verifyResponse?.Dispose();
                    }
                }
                finally
                {
                    gate.Exit();
                }
            }
            catch (OperationCanceledException) when (cancellation?.Invoke().IsCancellationRequested == true)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                last = ex;
                if (attempt < 3)
                {
                    Thread.Sleep(TimeSpan.FromSeconds(0.5 + Random.Shared.NextDouble() * 0.8));
                }
            }
        }
        return null;
    }

    public (byte[] Data, string ContentType)? FetchImageWithType(
        string url,
        string referer,
        int timeout = 30)
    {
        try
        {
            var client = ClientFor(_proxyProvider());
            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            message.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            message.Headers.TryAddWithoutValidation("Referer", referer);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
            using var response = client.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                throw new ComicHttpException($"HTTP {(int)response.StatusCode}");
            }
            var data = response.Content.ReadAsByteArrayAsync(timeoutCts.Token).GetAwaiter().GetResult();
            var ctype = response.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
            return (data, ctype);
        }
        catch (ComicHttpException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ComicHttpException(ex.Message);
        }
    }

    public static bool LooksLikeImage(byte[] data)
    {
        if (data.Length < 12) return false;
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A) return true;
        if (data[0] == 'G' && data[1] == 'I' && data[2] == 'F') return true;
        if (data[0] == 'B' && data[1] == 'M') return true;
        if (data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P') return true;
        if ((data[0] == 'I' && data[1] == 'I' && data[2] == 0x2A) ||
            (data[0] == 'M' && data[1] == 'M' && data[2] == 0x00 && data[3] == 0x2A)) return true;
        if (data.Length >= 12 && data[4] == 'f' && data[5] == 't' && data[6] == 'y' && data[7] == 'p')
        {
            var brand = Encoding.ASCII.GetString(data, 8, 4);
            if (brand is "avif" or "avis" or "heic" or "heix" or "heif" or "mif1" or "msf1") return true;
        }
        return false;
    }

    private ComicResponse SendOnce(
        string url,
        string method,
        IReadOnlyDictionary<string, string>? headers,
        IReadOnlyDictionary<string, string>? form,
        int timeout,
        string? group,
        double interval,
        int concurrency)
    {
        var client = ClientFor(_proxyProvider());
        var gate = Gates.GetOrAdd(GateKey(url, group), _ => new HostGate(concurrency));
        gate.Enter(interval);
        try
        {
        using var message = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), url);
        message.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    message.Headers.Remove("User-Agent");
                    message.Headers.TryAddWithoutValidation("User-Agent", value);
                }
                else if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    // Content-Type 由 FormUrlEncodedContent 自带
                }
                else
                {
                    message.Headers.Remove(key);
                    message.Headers.TryAddWithoutValidation(key, value);
                }
            }
        }
        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            message.Content = new FormUrlEncodedContent(form ?? new Dictionary<string, string>());
            if (headers is not null && headers.TryGetValue("Content-Type", out var formType))
            {
                message.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(formType);
            }
        }
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        using var response = client.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
            .GetAwaiter().GetResult();
        var body = response.Content.ReadAsByteArrayAsync(timeoutCts.Token).GetAwaiter().GetResult();
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
        var text = Decode(body, charset);
        var ctype = response.Content.Headers.ContentType?.MediaType ?? "";
        return new ComicResponse((int)response.StatusCode, body, text, ctype, response.ReasonPhrase ?? "");
        }
        finally
        {
            gate.Exit();
        }
    }

    private static string Decode(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrEmpty(charset))
        {
            var lower = charset.ToLowerInvariant();
            if (lower is not ("iso-8859-1" or "ascii"))
            {
                try
                {
                    return Encoding.GetEncoding(charset).GetString(bytes);
                }
                catch (ArgumentException)
                {
                }
            }
        }
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }

    public static void Penalize(string url, string? group, int concurrency, double seconds)
    {
        var gate = Gates.GetOrAdd(GateKey(url, group), _ => new HostGate(concurrency));
        gate.Penalty(seconds);
    }

    private static string AppendQuery(string url, IReadOnlyDictionary<string, string> query)
    {
        var parts = new List<string>(query.Count);
        foreach (var (key, value) in query)
        {
            parts.Add(WebUtility.UrlEncode(key) + "=" + WebUtility.UrlEncode(value));
        }
        return url + (url.Contains('?') ? "&" : "?") + string.Join("&", parts);
    }

    private static string GateKey(string url, string? group)
    {
        if (!string.IsNullOrEmpty(group)) return "g:" + group;
        try
        {
            return new Uri(url).Host.ToLowerInvariant();
        }
        catch (UriFormatException)
        {
            return "unknown";
        }
    }

    private static HttpClient ClientFor(string? proxy)
    {
        var normalized = string.IsNullOrWhiteSpace(proxy) ? "" : proxy.Trim();
        return Clients.GetOrAdd(normalized, key =>
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = key.Length > 0,
                Proxy = key.Length > 0 ? new WebProxy(key) : null,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(10),
            };
            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
            return client;
        });
    }

    private sealed class HostGate
    {
        private readonly object _lock = new();
        private readonly SemaphoreSlim _semaphore;
        private double _last;
        private double _penaltyUntil;

        public HostGate(int concurrency) => _semaphore = new SemaphoreSlim(concurrency, concurrency);

        public void Enter(double interval)
        {
            _semaphore.Wait();
            lock (_lock)
            {
                var now = Environment.TickCount64 / 1000.0;
                var wait = Math.Max(_penaltyUntil - now, interval - (now - _last));
                if (_last > 0 && wait > 0) Thread.Sleep(TimeSpan.FromSeconds(wait < 30 ? wait : 30));
                _last = Environment.TickCount64 / 1000.0;
            }
        }

        public void Exit() => _semaphore.Release();

        public void Penalty(double seconds)
        {
            lock (_lock)
            {
                _penaltyUntil = Math.Max(_penaltyUntil,
                    Environment.TickCount64 / 1000.0 + seconds);
            }
        }
    }
}