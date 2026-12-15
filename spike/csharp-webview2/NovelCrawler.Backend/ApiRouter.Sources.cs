using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Search;
using NovelCrawler.Backend.Sources;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private static readonly Regex CommentLineRe = new(@"(?m)^\s*//.*$", RegexOptions.Compiled);
    private static readonly Regex TrailingCommaRe = new(@",(\s*[}\]])", RegexOptions.Compiled);
    private static readonly Regex HomeBookLinkRe = new(@"/book/\d+/");
    private static readonly Regex FirstBookHrefRe = new("href=\"(/book/\\d+/)\"");

    private async Task<bool> SourceImportAsync(HttpContext context)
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
        var text = JsonUtil.Str(data["text"]).Trim();
        if (text.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少书源 JSON 文本" });
            return true;
        }
        JsonNode? parsed;
        try
        {
            parsed = ParseSourceRuleText(text);
        }
        catch (System.Text.Json.JsonException ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = $"解析失败: {ex.Message}" });
            return true;
        }
        var rules = parsed is JsonArray array ? array.ToList() : new List<JsonNode?> { parsed };
        var imported = new List<string>();
        var errors = new List<string>();
        foreach (var node in rules)
        {
            if (node is not JsonObject rule)
            {
                errors.Add("?: 书源必须是 JSON 对象");
                continue;
            }
            var ruleName = JsonUtil.Str(rule["name"]).Trim();
            try
            {
                var source = ImportSourceRule(rule);
                _config.AddCustomSource(source);
                imported.Add(JsonUtil.Str(source["name"]));
            }
            catch (ArgumentException ex)
            {
                errors.Add($"{(ruleName.Length > 0 ? ruleName : "?")}: {ex.Message}");
            }
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["imported"] = new JsonArray(imported.Select(n => (JsonNode)n!).ToArray()),
            ["errors"] = new JsonArray(errors.Select(n => (JsonNode)n!).ToArray()),
        });
        return true;
    }

    /// <summary>容错解析书源 JSON 文本（去注释行与末尾逗号后重试）。</summary>
    private static JsonNode? ParseSourceRuleText(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            var cleaned = CommentLineRe.Replace(text, "");
            cleaned = TrailingCommaRe.Replace(cleaned, "$1");
            return JsonNode.Parse(cleaned);
        }
    }

    /// <summary>分享规则 → 内部书源 dict（对齐 config.import_source_rule）。</summary>
    private static JsonObject ImportSourceRule(JsonObject rule)
    {
        var name = JsonUtil.Str(rule["name"]).Trim();
        var baseUrl = JsonUtil.Str(rule["base"]).Trim();
        if (name.Length == 0) throw new ArgumentException("缺少书源名称(name)");
        if (!baseUrl.StartsWith("http", StringComparison.Ordinal))
        {
            throw new ArgumentException("base 必须是 http(s) 开头的地址");
        }
        var toc = rule["toc"] as JsonObject ?? new JsonObject();
        var book = rule["book"] as JsonObject ?? new JsonObject();
        var content = rule["content"] as JsonObject ?? new JsonObject();
        var interval = 0;
        try
        {
            interval = (int)JsonUtil.Double(rule["search_interval"]);
        }
        catch (Exception)
        {
        }
        return new JsonObject
        {
            ["name"] = name,
            ["base"] = baseUrl,
            ["charset"] = rule["charset"] is null ? "utf-8" : rule["charset"]!.DeepClone(),
            ["verify_ssl"] = rule["verify_ssl"] is null || JsonUtil.Truthy(rule["verify_ssl"]),
            ["search_interval"] = interval,
            ["search"] = rule["search"]?.DeepClone(),
            ["book_href_pattern"] = JsonUtil.Str(book["href_pattern"]),
            ["chapter_href_pattern"] = JsonUtil.Str(toc["chapter_pattern"]),
            ["toc_url_template"] = JsonUtil.Str(toc["url_template"]),
            ["toc_container"] = JsonUtil.Str(toc["container"]),
            ["toc_reverse"] = toc["reverse"] is not null && JsonUtil.Truthy(toc["reverse"]),
            ["content_selector"] = JsonUtil.Str(content["selector"]),
            ["enabled"] = true,
            ["custom"] = true,
        };
    }

    /// <summary>GET /api/test_source?name= → 首页 → 搜索 → 正文三段连通性报告。</summary>
    private async Task<bool> TestSourceAsync(HttpContext context)
    {
        var name = FirstQuery(context, "name").Trim();
        var src = _config.AllSources().OfType<JsonObject>()
            .FirstOrDefault(item => JsonUtil.Str(item["name"]) == name);
        if (src is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该书源" });
            return true;
        }
        var baseUrl = JsonUtil.Str(src["base"]).TrimEnd('/');
        var charset = src["charset"] is null ? "utf-8" : JsonUtil.Str(src["charset"]);
        var verify = src["verify_ssl"] is null || JsonUtil.Truthy(src["verify_ssl"]);
        var fetcher = new HttpFetcher
        {
            MinDelay = TimeSpan.FromSeconds(0.3),
            MaxDelay = TimeSpan.FromSeconds(0.5),
            Verify = _verify,
        };
        var report = new List<string>();
        var ok = true;
        try
        {
            string home;
            try
            {
                home = fetcher.Fetch(baseUrl + "/", encoding: charset, verify: verify);
                var hasBook = HomeBookLinkRe.IsMatch(home);
                report.Add($"✅ 首页可达({home.Length}字节)" + (hasBook ? "、含书籍链接" : ""));
            }
            catch (Exception ex)
            {
                report.Add($"❌ 首页访问失败: {ex.GetType().Name}");
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["ok"] = false,
                    ["report"] = new JsonArray(report.Select(n => (JsonNode)n!).ToArray()),
                });
                return true;
            }

            var sconf = src["search"] as JsonObject;
            if (sconf is not null)
            {
                try
                {
                    const string q = "大梦主";
                    var path = JsonUtil.Str(sconf["path"]);
                    var param = JsonUtil.Str(sconf["param"]);
                    string result;
                    if (JsonUtil.Str(sconf["method"]).ToUpperInvariant() == "POST")
                    {
                        var fields = new Dictionary<string, string> { [param] = q };
                        if (sconf["extra"] is JsonObject extra)
                        {
                            foreach (var (key, value) in extra) fields[key] = JsonUtil.Str(value);
                        }
                        result = fetcher.Fetch(baseUrl + path, method: "POST", data: fields,
                            encoding: charset, verify: verify);
                    }
                    else
                    {
                        var fields = new Dictionary<string, string> { [param] = q };
                        if (sconf["extra"] is JsonObject extra)
                        {
                            foreach (var (key, value) in extra) fields[key] = JsonUtil.Str(value);
                        }
                        var query = string.Join("&", fields.Select(pair =>
                            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
                        result = fetcher.Fetch(baseUrl + path + "?" + query, encoding: charset,
                            verify: verify);
                    }
                    var hits = CountOccurrences(result, q);
                    if (result.Contains("间隔", StringComparison.Ordinal) && hits == 0)
                    {
                        report.Add("⚠️ 搜索接口存在但被频率限制(稍后重试)");
                    }
                    else
                    {
                        report.Add($"✅ 搜索接口可用(命中{hits}处)");
                    }
                }
                catch (Exception)
                {
                    report.Add("⚠️ 搜索接口异常(不影响直连下载)");
                }
            }
            else
            {
                report.Add("ℹ️ 该源未配置搜索接口");
            }

            try
            {
                var match = FirstBookHrefRe.Match(home);
                if (match.Success)
                {
                    var bookHtml = fetcher.Fetch(baseUrl + match.Groups[1].Value, encoding: charset,
                        verify: verify);
                    var chapters = HtmlBookParser.ParseToc(bookHtml, baseUrl,
                        JsonUtil.Str(src["chapter_href_pattern"]) is { Length: > 0 } pattern ? pattern : null,
                        null);
                    if (chapters.Count > 0)
                    {
                        var got = false;
                        foreach (var chapter in chapters.Take(5))
                        {
                            try
                            {
                                var chapterHtml = fetcher.Fetch(chapter.Url, encoding: charset,
                                    verify: verify);
                                var text = HtmlBookParser.ParseContent(chapterHtml, null);
                                if (text.Length > 100)
                                {
                                    got = true;
                                    report.Add($"✅ 正文可抓({text.Length}字,共{chapters.Count}章)");
                                    break;
                                }
                            }
                            catch (Exception)
                            {
                            }
                        }
                        if (!got)
                        {
                            ok = false;
                            report.Add("❌ 正文疑似 JS 加载或解析失败");
                        }
                    }
                    else
                    {
                        report.Add("ℹ️ 未能解析出章节(页面结构特殊)");
                    }
                }
                else
                {
                    report.Add("ℹ️ 首页未发现书籍链接");
                }
            }
            catch (Exception ex)
            {
                report.Add($"⚠️ 正文验证失败: {ex.GetType().Name}");
            }
        }
        catch (Exception)
        {
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = ok,
            ["report"] = new JsonArray(report.Select(n => (JsonNode)n!).ToArray()),
        });
        return true;
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private async Task<bool> SourceCandidatesAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject { ["candidates"] = _registry.CandidatesStatus() });
        return true;
    }

    private async Task<bool> SourceCandidatesImportAsync(HttpContext context)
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
        var names = (data["names"] as JsonArray ?? new JsonArray())
            .Select(JsonUtil.Str)
            .ToHashSet(StringComparer.Ordinal);
        var candidates = _registry.LoadCandidates();
        var existingNames = _config.AllSources().OfType<JsonObject>()
            .Select(item => JsonUtil.Str(item["name"]))
            .ToHashSet(StringComparer.Ordinal);
        var imported = new List<string>();
        var errors = new List<string>();
        foreach (var node in candidates)
        {
            if (node is not JsonObject candidate) continue;
            var candidateName = JsonUtil.Str(candidate["name"]);
            if (!names.Contains(candidateName)) continue;
            try
            {
                var name = candidateName;
                var baseName = name;
                var suffix = 2;
                while (existingNames.Contains(name))
                {
                    name = baseName + suffix;
                    suffix++;
                }
                var source = new JsonObject
                {
                    ["name"] = name,
                    ["base"] = JsonUtil.Str(candidate["base"]),
                    ["charset"] = candidate["charset"] is null ? "utf-8" : candidate["charset"]!.DeepClone(),
                    ["verify_ssl"] = candidate["verify_ssl"] is not null && JsonUtil.Truthy(candidate["verify_ssl"]),
                    ["search"] = candidate["search"]?.DeepClone(),
                    ["book_href_pattern"] = JsonUtil.Str(candidate["book_href_pattern"]),
                    ["chapter_href_pattern"] = JsonUtil.Str(candidate["chapter_href_pattern"]),
                    ["toc_reverse"] = candidate["toc_reverse"] is not null && JsonUtil.Truthy(candidate["toc_reverse"]),
                    ["enabled"] = true,
                };
                _config.AddCustomSource(source);
                existingNames.Add(name);
                imported.Add(name);
            }
            catch (ArgumentException ex)
            {
                errors.Add($"{candidateName}: {ex.Message}");
            }
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["imported"] = new JsonArray(imported.Select(n => (JsonNode)n!).ToArray()),
            ["errors"] = new JsonArray(errors.Select(n => (JsonNode)n!).ToArray()),
        });
        return true;
    }

    /// <summary>POST /api/source_cleanup：停用近 30 分钟内搜索失败 ≥3 次的源。</summary>
    private async Task<bool> SourceCleanupAsync(HttpContext context)
    {
        var all = _config.AllSources().OfType<JsonObject>()
            .ToDictionary(item => JsonUtil.Str(item["name"]), item => item, StringComparer.Ordinal);
        var disabled = new List<string>();
        foreach (var name in SourceFailureCache.OverThreshold())
        {
            if (!all.TryGetValue(name, out var src)) continue;
            if (!JsonUtil.Truthy(src["enabled"])) continue;
            if (src["custom"] is not null && JsonUtil.Truthy(src["custom"]))
            {
                _config.UpdateCustomSource(name, new JsonObject { ["enabled"] = false });
            }
            else
            {
                _config.SetSourceState(name, false);
            }
            disabled.Add(name);
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["disabled"] = new JsonArray(disabled.Select(n => (JsonNode)n!).ToArray()),
            ["note"] = "停用后可随时在书源管理重新启用",
        });
        return true;
    }

    private async Task<bool> SourceSyncAsync(HttpContext context)
    {
        JsonObject data;
        try
        {
            data = await ReadBodyAllowEmptyAsync(context);
        }
        catch (BodyException)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "请求体非法" });
            return true;
        }
        if (_registry.State.Running)
        {
            await WriteJsonAsync(context, 409, new JsonObject { ["error"] = "同步正在进行中,请稍候" });
            return true;
        }
        int? limit = null;
        if (data["limit"] is not null)
        {
            var parsed = (int)JsonUtil.Double(data["limit"]);
            if (parsed > 0) limit = parsed;
        }
        var minContent = data["min_content"] is null ? 100 : (int)JsonUtil.Double(data["min_content"]);
        _registry.State.Reset("fetching");
        _ = Task.Run(async () =>
        {
            try
            {
                await _registry.SyncAsync(limit, minContent);
            }
            catch (Exception ex)
            {
                _registry.State.Update(running: false, error: ex.Message);
            }
        });
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["status"] = _registry.State.Snapshot(),
        });
        return true;
    }

    private async Task<bool> SourceFixSearchAsync(HttpContext context)
    {
        if (_registry.State.Running)
        {
            await WriteJsonAsync(context, 409, new JsonObject { ["error"] = "有任务正在进行中,请稍候" });
            return true;
        }
        _registry.State.Reset("fixing");
        _ = Task.Run(async () =>
        {
            try
            {
                var candidates = _registry.LoadCandidates();
                await _registry.FixSearchConfigsAsync(candidates,
                    (done, total) => _registry.State.Update(stage: "fixing", processed: done, ok: total));
                _registry.SaveCandidates(candidates);
                _registry.State.Update(stage: "done", running: false, message: "搜索接口修正完成");
            }
            catch (Exception ex)
            {
                _registry.State.Update(running: false, error: ex.Message);
            }
        });
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["status"] = _registry.State.Snapshot(),
        });
        return true;
    }

    private async Task<bool> SubscriptionsListAsync(HttpContext context)
    {
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["subscriptions"] = _registry.LoadSubscriptions(),
        });
        return true;
    }

    private async Task<bool> SubscriptionsAddAsync(HttpContext context)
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
        var url = JsonUtil.Str(data["url"]).Trim();
        if (url.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "缺少 GitHub 仓库地址或书源直链" });
            return true;
        }
        try
        {
            var sub = _registry.AddSubscription(JsonUtil.Str(data["name"]), url,
                JsonUtil.Str(data["file"]).Trim(), JsonUtil.Str(data["remark"]));
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["subscription"] = sub,
            });
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
        }
        return true;
    }

    private async Task<bool> SubscriptionsDeleteAsync(HttpContext context)
    {
        var url = FirstQuery(context, "url").Trim();
        var removed = _registry.RemoveSubscription(url);
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = removed,
            ["error"] = removed ? null : "未找到该订阅",
        });
        return true;
    }

    private async Task<bool> SubscriptionsRefreshAsync(HttpContext context)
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
        var url = JsonUtil.Str(data["url"]).Trim();
        var sub = _registry.LoadSubscriptions().OfType<JsonObject>()
            .FirstOrDefault(item => JsonUtil.Str(item["url"]) == url);
        if (sub is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "未找到该订阅" });
            return true;
        }
        if (_registry.State.Running)
        {
            await WriteJsonAsync(context, 409, new JsonObject { ["error"] = "有任务正在进行中,请稍候" });
            return true;
        }
        var resolved = JsonUtil.Str(sub["resolved"]);
        if (resolved.Length == 0)
        {
            try
            {
                resolved = _registry.ResolveRepoFile(url, JsonUtil.Str(sub["file"]));
            }
            catch (ArgumentException ex)
            {
                await WriteJsonAsync(context, 400, new JsonObject { ["error"] = ex.Message });
                return true;
            }
        }
        var subName = JsonUtil.Str(sub["name"]);
        _registry.State.Reset("fetching", subName);
        _ = Task.Run(async () =>
        {
            var failed = false;
            try
            {
                await _registry.SyncAsync(null, 100, resolved);
            }
            catch (Exception ex)
            {
                failed = true;
                _registry.State.Update(running: false, error: ex.Message);
            }
            var okCount = _registry.State.OkCount;
            var candidateCount = _registry.State.CandidateCount;
            try
            {
                var subs = _registry.LoadSubscriptions();
                foreach (var node in subs)
                {
                    if (node is not JsonObject item || JsonUtil.Str(item["url"]) != url) continue;
                    item["last_sync"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                    item["count"] = okCount;
                    item["status"] = failed ? "已同步(失败,0 候选)" : $"已同步({candidateCount} 候选)";
                    _registry.SaveSubscriptions(subs);
                    break;
                }
            }
            catch (Exception)
            {
            }
            _registry.State.Update(stage: "done", running: false);
        });
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["status"] = _registry.State.Snapshot(),
        });
        return true;
    }
}
