using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Opds;
using NovelCrawler.Backend.Reading;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private sealed class EpubOnlineEntry
    {
        public string Path = "";
        public double Ts;
        public List<TocChapter>? Wenku8Toc;
    }

    private static readonly object EpubOnlineGate = new();
    private static readonly Dictionary<string, EpubOnlineEntry> EpubOnlineCache = new(StringComparer.Ordinal);

    private const double EpubOnlineTtl = 1800;

    private static readonly Regex EpubAssetRewriteRe =
        new(@"/api/epub_asset\?file=[^&\s]*&path=", RegexOptions.Compiled);

    private static readonly HttpClient EpubOnlineClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
                                 DecompressionMethods.Brotli,
        UseCookies = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    /// <summary>下载远程 EPUB 到临时缓存(30 分钟 TTL)，返回 (路径, 错误)。</summary>
    private (string? Path, string Error) EpubOnlineFetch(string url)
    {
        var denied = RemoteUrlError(url, "EPUB 地址");
        if (denied is not null) return (null, denied);
        var now = JsonUtil.NowSeconds();
        lock (EpubOnlineGate)
        {
            if (EpubOnlineCache.TryGetValue(url, out var hit) &&
                now - hit.Ts < EpubOnlineTtl && hit.Path.Length > 0 && File.Exists(hit.Path))
            {
                return (hit.Path, "");
            }
        }

        var host = "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) host = uri.Host;
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] =
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36",
            ["Referer"] = host.Length > 0 ? $"https://{host}/" : "",
            ["Accept"] = "application/epub+zip, application/octet-stream, */*",
        };

        HttpResponseMessage response;
        try
        {
            response = SendEpubOnline(url, headers).GetAwaiter().GetResult();
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                var saved = _verify.GetCookies(url);
                if (saved is not null)
                {
                    response.Dispose();
                    var retryHeaders = new Dictionary<string, string>(headers)
                    {
                        ["User-Agent"] = saved.Value.Ua,
                    };
                    var cookieHeader = _verify.CookieHeaderFor(url);
                    if (cookieHeader.Length > 0) retryHeaders["Cookie"] = cookieHeader;
                    response = SendEpubOnline(url, retryHeaders).GetAwaiter().GetResult();
                }
            }
        }
        catch (Exception ex)
        {
            return (null, $"网络请求失败: {ex.GetType().Name}");
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                return (null, "源服务端异步生成中");
            }
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return (null, $"源返回 HTTP {(int)response.StatusCode}(可能需要验证或源不稳定)");
            }
            byte[] content;
            try
            {
                content = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                return (null, $"网络请求失败: {ex.GetType().Name}");
            }
            if (content.Length < 2 || content[0] != (byte)'P' || content[1] != (byte)'K')
            {
                return (null, "下载内容不是有效 EPUB 文件");
            }
            var key = Convert.ToHexString(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(url)))
                .ToLowerInvariant()[..16];
            var fname = $"nc_epub_online_{key}.epub";
            foreach (var dir in new[] { Path.GetTempPath(), Path.Combine(_paths.DataDir, "epub_cache") })
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    var path = Path.Combine(dir, fname);
                    File.WriteAllBytes(path, content);
                    lock (EpubOnlineGate)
                    {
                        EpubOnlineCache[url] = new EpubOnlineEntry
                        {
                            Path = path,
                            Ts = JsonUtil.NowSeconds(),
                        };
                    }
                    return (path, "");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            return (null, "本地写入失败");
        }
    }

    private static async Task<HttpResponseMessage> SendEpubOnline(string url,
        IReadOnlyDictionary<string, string> headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (name, value) in headers)
        {
            if (name == "Cookie")
            {
                request.Headers.TryAddWithoutValidation("Cookie", value);
            }
            else if (value.Length > 0)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }
        return await EpubOnlineClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    /// <summary>GET /api/epub_online?url= → 远程 EPUB 目录(只回标题，不夹带正文)。</summary>
    private async Task<bool> EpubOnlineAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        if (!url.StartsWith("http", StringComparison.Ordinal))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法 EPUB 地址" });
            return true;
        }
        var (path, err) = EpubOnlineFetch(url);
        if (path is null)
        {
            // wol.moe 异步生成慢 → 回退 wenku8 主站直抓
            if (url.Contains("wol.moe", StringComparison.Ordinal) ||
                url.Contains("wenku8", StringComparison.Ordinal))
            {
                var bookId = Wenku8.ExtractBookId(url);
                if (bookId is not null)
                {
                    try
                    {
                        var toc = Wenku8.FetchToc(bookId);
                        if (toc.Count > 0)
                        {
                            lock (EpubOnlineGate)
                            {
                                EpubOnlineCache[url] = new EpubOnlineEntry
                                {
                                    Ts = JsonUtil.NowSeconds(),
                                    Wenku8Toc = toc,
                                };
                            }
                            var chapters = new JsonArray();
                            foreach (var chapter in toc)
                            {
                                var item = new JsonObject
                                {
                                    ["idx"] = chapters.Count + 1,
                                    ["title"] = chapter.Title,
                                    ["url"] = chapter.Url,
                                };
                                if (chapter.Volume is not null) item["volume"] = chapter.Volume;
                                chapters.Add(item);
                            }
                            await WriteJsonAsync(context, 200, new JsonObject
                            {
                                ["ok"] = true,
                                ["mode"] = "wenku8",
                                ["title"] = "",
                                ["chapters"] = chapters,
                            });
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        err = $"{err};wenku8 回退也失败: {ex.Message}";
                    }
                }
            }
            await WriteJsonAsync(context, 502, new JsonObject { ["error"] = $"EPUB 下载失败: {err}" });
            return true;
        }
        try
        {
            var parsed = EpubReader.Parse(path);
            var toc = new JsonArray();
            for (var i = 0; i < parsed.Count; i++)
            {
                var chapter = parsed[i];
                toc.Add(new JsonObject
                {
                    ["idx"] = chapter.Idx > 0 ? chapter.Idx : i + 1,
                    ["title"] = chapter.Title.Length > 0 ? chapter.Title : $"第{i + 1}章",
                    ["volume"] = chapter.Volume,
                });
            }
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["mode"] = "epub",
                ["title"] = parsed.Count > 0 ? parsed[0].Title : "",
                ["count"] = toc.Count,
                ["chapters"] = toc,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"EPUB 解析失败: {ex.Message}" });
        }
        return true;
    }

    /// <summary>GET /api/epub_online_read?url=&ch= → 章节内容。</summary>
    private async Task<bool> EpubOnlineReadAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        var ch = QueryInt(context, "ch");
        if (!url.StartsWith("http", StringComparison.Ordinal))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法 EPUB 地址" });
            return true;
        }
        EpubOnlineEntry? cached;
        lock (EpubOnlineGate)
        {
            EpubOnlineCache.TryGetValue(url, out cached);
        }
        if (cached?.Wenku8Toc is not null)
        {
            var toc = cached.Wenku8Toc;
            if (ch < 1 || ch > toc.Count)
            {
                await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "章节序号越界" });
                return true;
            }
            try
            {
                var text = Wenku8.FetchChapterText(toc[ch - 1].Url);
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["title"] = toc[ch - 1].Title,
                    ["text"] = text,
                    ["html"] = "",
                });
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, 502, new JsonObject { ["error"] = $"wenku8 章节抓取失败: {ex.Message}" });
            }
            return true;
        }
        var (path, err) = EpubOnlineFetch(url);
        if (path is null)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["error"] = $"EPUB 下载失败: {err}" });
            return true;
        }
        try
        {
            var (title, text, html) = EpubReader.ReadChapter(path, ch);
            if (html.Length > 0)
            {
                html = EpubAssetRewriteRe.Replace(html,
                    "/api/epub_online_asset?url=" + PyPath.Quote(url, "") + "&path=");
            }
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["title"] = title,
                ["text"] = text,
                ["html"] = html,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"章节读取失败: {ex.Message}" });
        }
        return true;
    }

    /// <summary>GET /api/epub_online_asset?url=&path= → EPUB 内嵌资源。</summary>
    private async Task<bool> EpubOnlineAssetAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        var asset = FirstQuery(context, "path").Trim();
        if (!url.StartsWith("http", StringComparison.Ordinal) || asset.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url/path" });
            return true;
        }
        var (path, err) = EpubOnlineFetch(url);
        if (path is null)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["error"] = $"EPUB 下载失败: {err}" });
            return true;
        }
        byte[] data;
        try
        {
            data = EpubReader.ReadAsset(path, asset);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = $"资源读取失败: {ex.Message}" });
            return true;
        }
        var ext = Path.GetExtension(asset).ToLowerInvariant();
        var ctype = ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".bmp" => "image/bmp",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".css" => "text/css",
            _ => "application/octet-stream",
        };
        await WriteBytesAsync(context, 200, ctype, data, "max-age=3600");
        return true;
    }
}
