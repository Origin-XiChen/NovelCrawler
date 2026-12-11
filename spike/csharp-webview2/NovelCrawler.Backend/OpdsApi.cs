using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Opds;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private const string DefaultOpdsUrl = "https://opds.wol.moe/zh_CN";

    private static readonly HttpClient OpdsCoverClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip |
                                 System.Net.DecompressionMethods.Deflate,
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    /// <summary>OPDS 站点队列（主源 + 子源）。</summary>
    private async Task<bool> OpdsSourcesAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, _opdsSources.Snapshot());
        return true;
    }

    private async Task<bool> OpdsSourcesSaveAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var bases = new List<string>();
        if (data["bases"] is JsonArray array)
        {
            foreach (var node in array) bases.Add(JsonUtil.Trimmed(node));
        }
        _opdsSources.Save(bases, JsonUtil.Trimmed(data["active"]));
        await WriteJsonAsync(context, 200, _opdsSources.Snapshot());
        return true;
    }

    /// <summary>测试单个站点：拉一次最近更新目录，返回耗时与条目数。</summary>
    private async Task<bool> OpdsSourcesTestAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var baseUrl = JsonUtil.Trimmed(data["base"]).TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = false, ["error"] = "地址不合法" });
            return true;
        }
        var started = DateTime.UtcNow;
        try
        {
            var text = OpdsClient.FetchAbsolute(baseUrl + "/lastUpdate.xml", 20, _paths.OpdsCookiesPath);
            var count = OpdsParser.ParseCatalog(text).Count;
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["items"] = count,
                ["ms"] = (int)(DateTime.UtcNow - started).TotalMilliseconds,
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = false,
                ["error"] = ex.Message,
                ["ms"] = (int)(DateTime.UtcNow - started).TotalMilliseconds,
            });
        }
        return true;
    }

    /// <summary>
    /// 代理 OPDS / 文库封面：手机常常连不上 opds.wol.moe（海外镜像），
    /// 但电脑能连，封面统一由电脑取回再转给手机。
    /// 只允许固定几个域名，避免变成通用 SSRF 代理。
    /// </summary>
    private async Task<bool> OpdsCoverAsync(HttpContext context)
    {
        var raw = FirstQuery(context, "url").Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https")
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "无效的封面地址" });
            return true;
        }
        var host = uri.Host.ToLowerInvariant();
        if (host != "opds.wol.moe" && !host.EndsWith(".wol.moe", StringComparison.Ordinal) &&
            !host.EndsWith("wenku8.net", StringComparison.Ordinal))
        {
            await WriteJsonAsync(context, 403, new JsonObject { ["error"] = "不支持的封面来源" });
            return true;
        }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            request.Headers.Referrer = new Uri("https://opds.wol.moe/");
            using var response = await OpdsCoverClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            var type = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!response.IsSuccessStatusCode || !type.StartsWith("image/", StringComparison.Ordinal))
            {
                await WriteJsonAsync(context, 502, new JsonObject
                {
                    ["error"] = $"封面获取失败 ({(int)response.StatusCode})",
                });
                return true;
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(context.RequestAborted);
            context.Response.StatusCode = 200;
            context.Response.ContentType = type;
            context.Response.Headers.CacheControl = "public, max-age=86400";
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 502, new JsonObject { ["error"] = $"封面获取失败: {ex.Message}" });
            return true;
        }
    }

    private async Task<bool> OpdsAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        if (url.Length == 0) url = OpdsClient.Sources?.Active ?? DefaultOpdsUrl;
        var isSearch = url.ToLowerInvariant().Contains("search") || url.Contains("?q=");
        try
        {
            var xml = OpdsClient.Fetch(url, timeoutSeconds: isSearch ? 35 : 20,
                cookiePath: _paths.OpdsCookiesPath);
            var items = new JsonArray();
            foreach (var item in OpdsParser.ParseCatalog(xml))
            {
                items.Add(new JsonObject
                {
                    ["title"] = item.Title,
                    ["id"] = item.Id,
                    ["author"] = item.Author,
                    ["updated"] = item.Updated,
                    ["href"] = OpdsParser.ResolveAbsolute(item.Href, url),
                    ["epub"] = item.Epub.Length > 0 ? OpdsParser.ResolveAbsolute(item.Epub, url) : "",
                    ["cover"] = item.Cover.Length > 0 ? OpdsParser.ResolveAbsolute(item.Cover, url) : "",
                    ["desc"] = item.Desc,
                    ["is_nav"] = item.IsNav,
                });
            }
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["url"] = url,
                ["items"] = items,
            });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 502, new JsonObject
            {
                ["error"] = $"OPDS 解析失败: {ex.Message}",
            });
            return true;
        }
    }

    private async Task<bool> OpdsDownloadAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var url = JsonUtil.Trimmed(data["url"]);
        var title = JsonUtil.Trimmed(data["title"]);
        if (title.Length == 0) title = "OPDS_book";
        var cover = JsonUtil.Trimmed(data["cover"]);
        var mode = JsonUtil.Trimmed(data["mode"]).ToLowerInvariant();
        if (mode is not ("server" or "local")) mode = "server";
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        var tid = _opdsTasks.Start(url, title, cover, mode);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["task_id"] = tid,
            ["mode"] = mode,
        });
        return true;
    }

    /// <summary>有头浏览器打开 OPDS 地址让用户完成验证，成功后写入 opds_cookies.json。</summary>
    private async Task<bool> OpdsChallengeAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        var url = JsonUtil.Trimmed(data["url"]);
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 url" });
            return true;
        }
        try
        {
            var capability = _browser.Capability();
            if (!JsonUtil.Truthy(capability["playwright"]))
            {
                var reason = JsonUtil.Str(capability["error"]);
                if (reason.Length == 0) reason = "未安装 playwright";
                await WriteJsonAsync(context, 501, new JsonObject
                {
                    ["ok"] = false,
                    ["need_manual"] = true,
                    ["error"] = "自动验证不可用:" + reason +
                                "。可到「设置 → 验证中心」用「系统浏览器打开 + 粘贴 Cookie」方式完成验证(免依赖)。",
                });
                return true;
            }
            string proxy = (JsonUtil.Trimmed(_config.LoadSettings()["proxy"]));
            JsonArray cookies;
            try
            {
                var solve = Task.Run(() => _browser.SolveCloudflare(url,
                    cookiePath: _paths.OpdsCookiesPath, timeout: 240,
                    proxy: proxy.Length > 0 ? proxy : null));
                if (!solve.Wait(TimeSpan.FromSeconds(260)))
                {
                    await WriteJsonAsync(context, 504, new JsonObject
                    {
                        ["ok"] = false,
                        ["error"] = "未检测到验证通过:请在浏览器窗口完成验证(页面可正常读取)后再点重试",
                    });
                    return true;
                }
                cookies = solve.Result.Cookies;
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, 504, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = ex.Message,
                });
                return true;
            }
            if (cookies.Count == 0)
            {
                await WriteJsonAsync(context, 504, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = "未检测到验证通过:请在浏览器窗口完成验证(页面可正常读取)后再点重试",
                });
                return true;
            }
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["cookies"] = cookies.Count,
            });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"无法打开浏览器窗口: {ex.Message}",
            });
            return true;
        }
    }
}