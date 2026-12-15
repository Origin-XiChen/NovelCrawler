using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Verify;

namespace NovelCrawler.Backend.Opds;

/// <summary>OPDS 请求，对齐 novel/opds.py fetch：403 带已保存 cookies 重试、按响应 charset 解码。</summary>
public static class OpdsClient
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
                                 DecompressionMethods.Brotli,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>加载 OPDS cookies 文件（list[{name,value}]），拼成 Cookie 头；失败返回空串。</summary>
    public static string CookieHeader(string? path)
    {
        if (path is null || path.Length == 0 || !File.Exists(path)) return "";
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (JsonNode.Parse(text) is not JsonArray list) return "";
            var pairs = new List<string>();
            foreach (var node in list)
            {
                if (node is not JsonObject cookie) continue;
                var name = JsonUtil.Str(cookie["name"]);
                if (name.Length == 0) continue;
                pairs.Add(name + "=" + JsonUtil.Str(cookie["value"]));
            }
            return string.Join("; ", pairs);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static HttpResponseMessage Send(string url, int timeoutSeconds, string? cookieHeader,
        string? userAgent = null)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent",
            string.IsNullOrEmpty(userAgent) ? UserAgent : userAgent);
        if (!string.IsNullOrEmpty(cookieHeader))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }
        return Client.Send(request, cts.Token);
    }

    /// <summary>站点队列；由 ApiRouter 构造时注入，测试或工具场景可为 null。</summary>
    public static OpdsSourcesStore? Sources { get; set; }

    /// <summary>验证中心 cookie 存储；OPDS 401/403 自动带已验证 cookies（同验证时 UA）重试。</summary>
    public static VerifyStore? Verify { get; set; }

    /// <summary>
    /// 按「主源 + 子源」队列依次尝试，成功的站点记为 active。
    /// url 可以是绝对地址，也可以是相对 OPDS 根的路径（如 /lastUpdate.xml）。
    /// </summary>
    public static string Fetch(string url, int timeoutSeconds = 25, string? cookiePath = null)
    {
        var sources = Sources;
        var ordered = sources?.Ordered() ?? new List<string> { OpdsSourcesStore.DefaultBase };
        var known = sources?.Bases ?? new List<string> { OpdsSourcesStore.DefaultBase };
        var absolute = url.StartsWith("/", StringComparison.Ordinal)
            ? (sources?.Active ?? OpdsSourcesStore.DefaultBase) + url
            : url;

        Exception? last = null;
        foreach (var baseUrl in ordered)
        {
            var target = Rebase(absolute, baseUrl, known);
            try
            {
                var text = FetchOnce(target, timeoutSeconds, cookiePath);
                sources?.SetActive(baseUrl);
                return text;
            }
            catch (Exception ex) when (ex is OpdsFetchException)
            {
                last = ex;
            }
        }
        throw last ?? new OpdsFetchException("没有可用的 OPDS 站点");
    }

    /// <summary>直接请求指定完整地址，不走站点队列（用于「测试这个源」）。</summary>
    public static string FetchAbsolute(string url, int timeoutSeconds = 20, string? cookiePath = null)
        => FetchOnce(url, timeoutSeconds, cookiePath);

    /// <summary>把 URL 改写到指定站点：先按已知源前缀替换，退而按域名替换。</summary>
    private static string Rebase(string url, string baseUrl, IReadOnlyList<string> known)
    {
        foreach (var from in known)
        {
            if (from.Length > 0 && url.StartsWith(from, StringComparison.OrdinalIgnoreCase))
            {
                return baseUrl + url[from.Length..];
            }
        }
        if (Uri.TryCreate(url, UriKind.Absolute, out var target) &&
            Uri.TryCreate(baseUrl, UriKind.Absolute, out var root))
        {
            return new UriBuilder(target)
            {
                Scheme = root.Scheme,
                Host = root.Host,
                Port = root.Port,
            }.Uri.ToString();
        }
        return url;
    }

    private static string FetchOnce(string url, int timeoutSeconds, string? cookiePath)
    {
        HttpResponseMessage response;
        try
        {
            response = Send(url, timeoutSeconds, null);
            var status = (int)response.StatusCode;
            if (status is 401 or 403)
            {
                if (cookiePath is not null)
                {
                    var header = CookieHeader(cookiePath);
                    if (header.Length > 0)
                    {
                        response.Dispose();
                        response = Send(url, timeoutSeconds, header);
                        status = (int)response.StatusCode;
                    }
                }
            }
            if (status is 401 or 403 && Verify is not null)
            {
                var verify = Verify;
                var saved = verify.GetCookies(url);
                if (saved is not null)
                {
                    response.Dispose();
                    var cookie = verify.CookieHeaderFor(url);
                    response = Send(url, timeoutSeconds, cookie, saved.Value.Ua);
                    status = (int)response.StatusCode;
                    if (status < 400) verify.MarkUsedOk(url);
                    else if (status is 401 or 403)
                    {
                        verify.Remove(url);
                        verify.AddPending(url, "OPDS");
                    }
                }
                else
                {
                    verify.AddPending(url, "OPDS");
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            throw new OpdsFetchException($"{ex.GetType().Name}: {ex.Message}", ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status >= 400)
            {
                throw new OpdsFetchException($"HTTP {status}: {url}");
            }
            byte[] bytes;
            try
            {
                bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                throw new OpdsFetchException($"{ex.GetType().Name}: {ex.Message}", ex);
            }
            var charset = CharsetOf(response.Content.Headers.ContentType?.CharSet);
            if (charset.Length > 0 && charset is not ("utf-8" or "utf8" or "UTF-8" or "UTF8"))
            {
                try
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    return Encoding.GetEncoding(charset, EncoderFallback.ReplacementFallback,
                        DecoderFallback.ReplacementFallback).GetString(bytes);
                }
                catch (ArgumentException)
                {
                    // 未知编码：退回 UTF-8，与 Python 解码失败后回退 r.text 一致
                }
            }
            return Encoding.UTF8.GetString(bytes);
        }
    }

    private static string CharsetOf(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return "";
        return charset.Trim().Trim('"').ToLowerInvariant();
    }
}

public sealed class OpdsFetchException : Exception
{
    public OpdsFetchException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}