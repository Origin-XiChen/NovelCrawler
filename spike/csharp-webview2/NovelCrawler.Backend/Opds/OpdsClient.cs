using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NovelCrawler.Backend.Download;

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

    private static HttpResponseMessage Send(string url, int timeoutSeconds, string? cookieHeader)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (!string.IsNullOrEmpty(cookieHeader))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }
        return Client.Send(request, cts.Token);
    }

    public static string Fetch(string url, int timeoutSeconds = 25, string? cookiePath = null)
    {
        HttpResponseMessage response;
        try
        {
            response = Send(url, timeoutSeconds, null);
            if ((int)response.StatusCode == 403 && cookiePath is not null)
            {
                var header = CookieHeader(cookiePath);
                response.Dispose();
                response = Send(url, timeoutSeconds, header);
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