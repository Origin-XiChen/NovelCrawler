using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Verify;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private async Task<bool> VerifyStatusAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject { ["verified"] = _verify.ListVerified() });
        return true;
    }

    private async Task<bool> VerifyPendingAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject { ["pending"] = _verify.ListPending() });
        return true;
    }

    /// <summary>对已验证记录逐条发起真实请求复查 cookies 是否仍有效；失效的重新进入待验证列表。</summary>
    private async Task<bool> VerifyCheckAsync(HttpContext context)
    {
        var proxy = JsonUtil.Trimmed(_config.LoadSettings()["proxy"]);
        try
        {
            var result = _verify.CheckAll((url, cookies, ua) =>
                BrowserService.DetectChallenge(url, cookies, ua, proxy.Length > 0 ? proxy : null));
            result["ok"] = true;
            await WriteJsonAsync(context, 200, result);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"体检失败: {ex.Message}",
            });
        }
        return true;
    }

    private async Task<bool> VerifyDeleteAsync(HttpContext context)
    {
        var host = FirstQuery(context, "host").Trim();
        var ok = _verify.Remove(host);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该验证记录",
        });
        return true;
    }

    private async Task<bool> VerifyPendingDeleteAsync(HttpContext context)
    {
        var host = FirstQuery(context, "host").Trim();
        var ok = _verify.ClearPending(host);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["error"] = ok ? null : "未找到该待验证条目",
        });
        return true;
    }

    private async Task<bool> VerifyCapabilityAsync(HttpContext context)
    {
        var capability = _browser.Capability();
        var body = new JsonObject { ["ok"] = true };
        foreach (var (key, value) in capability) body[key] = value?.DeepClone();
        await WriteJsonAsync(context, 200, body);
        return true;
    }

    /// <summary>自动验证组件（Playwright node 驱动）状态；前端轮询进度。</summary>
    private async Task<bool> VerifyDriverAsync(HttpContext context)
    {
        var status = _playwrightDriver.Status();
        status["ok"] = true;
        await WriteJsonAsync(context, 200, status);
        return true;
    }

    private async Task<bool> VerifyDriverInstallAsync(HttpContext context)
    {
        var started = _playwrightDriver.Start();
        var status = _playwrightDriver.Status();
        status["ok"] = true;
        status["started"] = started;
        await WriteJsonAsync(context, 200, status);
        return true;
    }

    private async Task<bool> VerifyOpenAsync(HttpContext context)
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
        if (!url.StartsWith("http", StringComparison.Ordinal))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少合法的 url" });
            return true;
        }
        try
        {
            var ok = BrowserService.OpenInDefaultBrowser(url);
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = ok,
                ["error"] = ok ? "" : "系统未能打开浏览器,请手动复制网址访问",
            });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"打开浏览器失败: {ex.Message}",
            });
            return true;
        }
    }

    /// <summary>校验并保存手动粘贴的 Cookie（免 Playwright 兜底流程）。</summary>
    private async Task<bool> VerifyCookieAsync(HttpContext context)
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
        var name = JsonUtil.Trimmed(data["name"]);
        var cookieText = JsonUtil.Str(data["cookie"]);
        var ua = JsonUtil.Trimmed(data["ua"]);
        if (!url.StartsWith("http", StringComparison.Ordinal))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少合法的 url" });
            return true;
        }
        if (cookieText.Trim().Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请粘贴 Cookie 内容" });
            return true;
        }
        try
        {
            var effectiveUa = ua.Length > 0 ? ua : BrowserService.Ua;
            var proxy = JsonUtil.Trimmed(_config.LoadSettings()["proxy"]);
            var (cookies, bad) = VerifyStore.ParseCookieText(cookieText);
            if (cookies.Count == 0)
            {
                await WriteJsonAsync(context, 400, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = bad.Length > 0 ? bad : "没有解析到任何 cookie,请粘贴 name=value; name2=value2 形式的内容",
                });
                return true;
            }
            var array = new JsonArray();
            foreach (var cookie in cookies) array.Add(cookie.DeepClone());
            var (ok, reason) = BrowserService.DetectChallenge(url, array, effectiveUa,
                proxy.Length > 0 ? proxy : null);
            if (!ok)
            {
                await WriteJsonAsync(context, 400, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = $"Cookie 未能通过验证:{reason}(可能复制不完整或已过期)",
                });
                return true;
            }
            var host = _verify.SaveCookies(url, array, name, effectiveUa);
            if (host.Length == 0)
            {
                await WriteJsonAsync(context, 400, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = "未能识别该网址的域名",
                });
                return true;
            }
            _verify.ClearPending(host);
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["host"] = host,
                ["cookies"] = array.Count,
            });
            return true;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"保存失败: {ex.Message}",
            });
            return true;
        }
    }

    private async Task<bool> SourceHealthStartAsync(HttpContext context)
    {
        if (!_health.Start())
        {
            await WriteJsonAsync(context, 409, new JsonObject { ["error"] = "已有任务进行中,请稍候" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true });
        return true;
    }

    private async Task<bool> SourceHealthStatusAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, _health.Status());
        return true;
    }

    /// <summary>通用验证中心：有头浏览器打开 URL，用户手动完成验证后保存 cookies。</summary>
    private async Task<bool> VerifyAsync(HttpContext context)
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
        var name = JsonUtil.Trimmed(data["name"]);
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
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["ok"] = false,
                    ["need_manual"] = true,
                    ["error"] = "自动验证不可用:" + reason +
                                "。请改用「系统浏览器打开验证页 + 粘贴 Cookie」方式(无需任何额外依赖),或安装 playwright 后重试。",
                });
                return true;
            }
            var proxy = JsonUtil.Trimmed(_config.LoadSettings()["proxy"]);
            (JsonArray Cookies, string Ua) solved;
            try
            {
                var solve = Task.Run(() => _browser.SolveCloudflare(url, timeout: 300,
                    proxy: proxy.Length > 0 ? proxy : null));
                if (!solve.Wait(TimeSpan.FromSeconds(320)))
                {
                    solved = (new JsonArray(), BrowserService.Ua);
                }
                else
                {
                    solved = solve.Result;
                }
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
            if (solved.Cookies.Count > 0)
            {
                var host = _verify.SaveCookies(url, solved.Cookies, name, solved.Ua);
                if (host.Length > 0) _verify.ClearPending(host);
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["host"] = host,
                    ["cookies"] = solved.Cookies.Count,
                });
                return true;
            }
            await WriteJsonAsync(context, 504, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "未检测到验证通过:请在浏览器窗口里确认页面已能正常打开(不再显示验证页)" +
                            "后再点重试;若页面已正常但仍提示失败,说明该站不下发可用 cookie," +
                            "请改用「手动方式 → 粘贴 Cookie」或直接在设置里配置代理",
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