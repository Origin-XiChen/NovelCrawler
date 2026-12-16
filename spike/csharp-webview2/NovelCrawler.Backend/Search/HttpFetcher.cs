using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using NovelCrawler.Backend.Verify;

namespace NovelCrawler.Backend.Search;

/// <summary>
/// 防封禁请求器，对齐 novel/fetcher.py 的文本链路：
/// UA 池轮换、随机间隔、源冷却、按域名限速、指数退避重试、编码兜底。
/// </summary>
public sealed class HttpFetcher
{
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

    private const string AcceptHeader =
        "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8";

    private const double TextInterval = 0.20;
    private const int TextConcurrency = 4;
    private const int GlobalLimit = 16;
    private const int RequestTimeoutSeconds = 12;

    private static readonly SemaphoreSlim Global = new(GlobalLimit, GlobalLimit);
    private static readonly ConcurrentDictionary<string, HostGate> Hosts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, HttpClient> Clients = new(StringComparer.Ordinal);

    static HttpFetcher()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly object _cooldownGate = new();
    private readonly Dictionary<string, Cooldown> _cooldowns = new(StringComparer.Ordinal);

    public string? Proxy { get; set; }
    public bool DefaultVerify { get; set; } = true;
    public TimeSpan MinDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(3.5);
    public int MaxRetries { get; set; } = 3;
    public VerifyStore? Verify { get; set; }

    public void SetInterval(string sourceName, double seconds)
    {
        lock (_cooldownGate)
        {
            GetCooldown(sourceName).Interval = Math.Max(0, seconds);
        }
    }

    public string Fetch(
        string url,
        string source = "",
        string method = "GET",
        IReadOnlyDictionary<string, string>? data = null,
        string? encoding = null,
        bool? verify = null,
        IReadOnlyDictionary<string, string>? headers = null,
        bool pace = true,
        Action<string>? onRateLimited = null)
    {
        if (pace && !string.IsNullOrEmpty(source)) WaitCooldown(source);
        var client = ClientFor(Proxy, verify ?? DefaultVerify);
        Exception? last = null;
        var verifyTried = false;
        var verifyStore = Verify;

        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            var retryAfter = 0.0;
            var rateNotified = false;
            try
            {
                if (pace && !string.IsNullOrEmpty(source)) Jitter();
                var response = Send(client, url, method, data, headers);
                try
                {
                    var status = (int)response.StatusCode;
                    if (status is 429 or 503)
                    {
                        // 记录 Retry-After 并通知调用方（下载自适应限速可立刻降速）
                        retryAfter = RetryAfterSeconds(response);
                        onRateLimited?.Invoke($"HTTP {status}");
                        rateNotified = true;
                    }
                    if (status is 401 or 403 && !verifyTried && verifyStore is not null)
                    {
                        verifyTried = true;
                        var saved = verifyStore.GetCookies(url);
                        if (saved is not null)
                        {
                            // cf_clearance 等验证 cookie 绑定验证时的 UA，重试必须用同一 UA
                            var retryHeaders = new Dictionary<string, string>(StringComparer.Ordinal);
                            if (headers is not null)
                            {
                                foreach (var (key, value) in headers) retryHeaders[key] = value;
                            }
                            retryHeaders["User-Agent"] = saved.Value.Ua;
                            var cookie = verifyStore.CookieHeaderFor(url);
                            if (cookie.Length > 0) retryHeaders["Cookie"] = cookie;
                            try
                            {
                                using var retry = Send(client, url, method, data, retryHeaders);
                                var retryStatus = (int)retry.StatusCode;
                                if (retryStatus < 400)
                                {
                                    verifyStore.MarkUsedOk(url);
                                    return ReadText(retry, encoding);
                                }
                                if (retryStatus is 401 or 403)
                                {
                                    verifyStore.Remove(url);
                                    verifyStore.AddPending(url, source.Length > 0 ? source : "小说");
                                }
                            }
                            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                            {
                                verifyStore.Remove(url);
                                verifyStore.AddPending(url, source.Length > 0 ? source : "小说");
                            }
                        }
                        else
                        {
                            verifyStore.AddPending(url, source.Length > 0 ? source : "小说");
                        }
                    }
                    response.EnsureSuccessStatusCode();
                    return ReadText(response, encoding);
                }
                finally
                {
                    response.Dispose();
                }
            }
            catch (Exception ex)
            {
                last = ex;
                if (!rateNotified && IsRateLimitedError(ex))
                {
                    onRateLimited?.Invoke(DescribeRateLimitError(ex));
                }
                if (attempt >= MaxRetries) break;
                var connectionIssue = ex is HttpRequestException { InnerException: System.Net.Sockets.SocketException };
                var waitSeconds = retryAfter > 0
                    ? Math.Min(retryAfter, 30.0)
                    : BackoffFor(attempt, connectionIssue);
                Thread.Sleep(TimeSpan.FromSeconds(waitSeconds));
            }
        }

        throw new HttpRequestException($"请求失败: {url}", last);
    }

    private static bool IsRateLimitedError(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException
                {
                    StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                        or HttpStatusCode.Forbidden
                })
            {
                return true;
            }
            if (cur is TaskCanceledException or TimeoutException) return true;
        }
        return false;
    }

    private static string DescribeRateLimitError(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException { StatusCode: { } code }) return $"HTTP {(int)code}";
            if (cur is TaskCanceledException or TimeoutException) return "请求超时";
        }
        return "请求失败";
    }

    private static double RetryAfterSeconds(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header is null) return 0;
        if (header.Delta is { } delta) return Math.Max(0, delta.TotalSeconds);
        if (header.Date is { } date) return Math.Max(0, (date - DateTimeOffset.UtcNow).TotalSeconds);
        return 0;
    }

    private static string ReadText(HttpResponseMessage response, string? encoding)
    {
        using var stream = response.Content.ReadAsStream();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Decode(buffer.ToArray(), response, encoding);
    }

    private static double BackoffFor(int attempt, bool connectionIssue)
    {
        return connectionIssue
            ? 0.5 + Random.Shared.NextDouble() * 0.8
            : Math.Pow(2, attempt - 1) + Random.Shared.NextDouble() * 1.5;
    }

    private static HttpResponseMessage Send(
        HttpClient client,
        string url,
        string method,
        IReadOnlyDictionary<string, string>? data,
        IReadOnlyDictionary<string, string>? headers)
    {
        var host = HostOf(url);
        var gate = Hosts.GetOrAdd(host, _ => new HostGate());
        Global.Wait();
        try
        {
            gate.Semaphore.Wait();
            try
            {
                gate.WaitInterval(TextInterval);
                using var message = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), url);
                message.Headers.TryAddWithoutValidation("User-Agent", UaPool[Random.Shared.Next(UaPool.Length)]);
                message.Headers.TryAddWithoutValidation("Accept", AcceptHeader);
                message.Headers.TryAddWithoutValidation("Referer", "https://www.bing.com/");
                if (headers is not null)
                {
                    foreach (var (key, value) in headers)
                    {
                        message.Headers.Remove(key);
                        message.Headers.TryAddWithoutValidation(key, value);
                    }
                }

                if (method.Equals("POST", StringComparison.OrdinalIgnoreCase))
                {
                    message.Content = new FormUrlEncodedContent(data ?? new Dictionary<string, string>());
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(RequestTimeoutSeconds));
                return client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .GetAwaiter().GetResult();
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            Global.Release();
        }
    }

    private void Jitter()
    {
        var lo = MinDelay.TotalSeconds;
        var hi = MaxDelay.TotalSeconds;
        if (hi <= 0 && lo <= 0) return;
        if (hi < lo) (lo, hi) = (hi, lo);
        var wait = lo + Random.Shared.NextDouble() * (hi - lo);
        if (wait > 0) Thread.Sleep(TimeSpan.FromSeconds(wait));
    }

    private void WaitCooldown(string sourceName)
    {
        Cooldown cooldown;
        lock (_cooldownGate) cooldown = GetCooldown(sourceName);
        lock (cooldown)
        {
            var now = Environment.TickCount64 / 1000.0;
            if (cooldown.Interval > 0 && cooldown.Last > 0)
            {
                var elapsed = now - cooldown.Last;
                if (elapsed < cooldown.Interval) Thread.Sleep(TimeSpan.FromSeconds(cooldown.Interval - elapsed));
            }
            cooldown.Last = Environment.TickCount64 / 1000.0;
        }
    }

    private Cooldown GetCooldown(string name)
    {
        if (!_cooldowns.TryGetValue(name, out var cooldown))
        {
            cooldown = new Cooldown();
            _cooldowns[name] = cooldown;
        }
        return cooldown;
    }

    private static HttpClient ClientFor(string? proxy, bool verify)
    {
        var normalized = string.IsNullOrWhiteSpace(proxy) ? "" : proxy.Trim();
        var key = $"{normalized}|{verify}";
        return Clients.GetOrAdd(key, _ =>
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = normalized.Length > 0,
                Proxy = normalized.Length > 0 ? new WebProxy(normalized) : null,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(10),
            };
            if (!verify)
            {
                handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            }
            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
            return client;
        });
    }

    private static string Decode(byte[] bytes, HttpResponseMessage response, string? encoding)
    {
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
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

        if (!string.IsNullOrEmpty(encoding))
        {
            try
            {
                return Encoding.GetEncoding(encoding).GetString(bytes);
            }
            catch (ArgumentException)
            {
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

    private static string HostOf(string url)
    {
        try
        {
            return new Uri(url).Host.ToLowerInvariant();
        }
        catch (UriFormatException)
        {
            return "unknown";
        }
    }

    private sealed class Cooldown
    {
        public double Interval;
        public double Last;
    }

    private sealed class HostGate
    {
        private readonly object _lock = new();
        private double _last;

        public SemaphoreSlim Semaphore { get; } = new(TextConcurrency, TextConcurrency);

        public void WaitInterval(double interval)
        {
            lock (_lock)
            {
                var wait = interval - (Environment.TickCount64 / 1000.0 - _last);
                if (_last > 0 && wait > 0) Thread.Sleep(TimeSpan.FromSeconds(wait));
                _last = Environment.TickCount64 / 1000.0;
            }
        }
    }
}