using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Opds;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private const string DefaultOpdsUrl = "https://opds.wol.moe/zh_CN";

    private async Task<bool> OpdsAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        if (url.Length == 0) url = DefaultOpdsUrl;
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