using System.Text.Json.Nodes;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Verify;

namespace NovelCrawler.Backend.Opds;

/// <summary>OPDS 下载任务（服务端轮询 / 本地直抓），逐键复刻 gui_server 的 _tasks 字典形态。</summary>
public sealed class OpdsTasks
{
    private const int LogCap = 200;
    private const double PruneAfterReadSeconds = 30;
    private const int PollInterval = 30;
    private const int MaxWait = 1200;
    private const int SlowWarnAfter = 5;
    private const string RequestUserAgent = "Mozilla/5.0";

    private static readonly HttpClient PollClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip |
                                 System.Net.DecompressionMethods.Deflate |
                                 System.Net.DecompressionMethods.Brotli,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, JsonObject> _tasks = new(StringComparer.Ordinal);
    private readonly DownloadTasks _ids;
    private readonly ShelfStore _shelf;
    private readonly CoverStore _covers;
    private readonly TaskLogStore _taskLog;
    private readonly BackendPaths _paths;
    private readonly VerifyStore _verify;

    public OpdsTasks(
        DownloadTasks ids,
        ShelfStore shelf,
        CoverStore covers,
        TaskLogStore taskLog,
        BackendPaths paths,
        VerifyStore verify)
    {
        _ids = ids;
        _shelf = shelf;
        _covers = covers;
        _taskLog = taskLog;
        _paths = paths;
        _verify = verify;
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public string Start(string url, string title, string cover, string mode)
    {
        var tid = _ids.NextId();
        var state = new JsonObject
        {
            ["id"] = tid,
            ["kind"] = "opds_download",
            ["url"] = url,
            ["title"] = title,
            ["mode"] = mode,
            ["cover"] = cover,
            ["state"] = "running",
            ["done"] = 0,
            ["total"] = 100,
            ["current"] = "已加入下载队列…",
            ["logs"] = new JsonArray(),
            ["error"] = "",
            ["out_path"] = "",
            ["http_status"] = 0,
            ["poll_count"] = 0,
            ["slow_warn"] = false,
            ["added"] = Now(),
        };
        lock (_gate) _tasks[tid] = state;
        _ = Task.Run(() => RunDownload(state, tid, url, title, mode));
        return tid;
    }

    public JsonObject? Find(string tid)
    {
        lock (_gate)
        {
            return _tasks.TryGetValue(tid, out var state) ? state : null;
        }
    }

    public JsonObject? Status(string tid)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var state)) return null;
            state["_last_read"] = Now();
            return (JsonObject)state.DeepClone();
        }
    }

    public List<JsonObject> PanelItems()
    {
        lock (_gate)
        {
            return _tasks.Values.Select(state => (JsonObject)state.DeepClone()).ToList();
        }
    }

    public (int Count, JsonObject Kinds) CountActive()
    {
        lock (_gate)
        {
            var active = _tasks.Values
                .Where(state => GetStr(state, "state") is "running" or "downloading" or "paused")
                .ToList();
            var kinds = new JsonObject();
            foreach (var group in active.GroupBy(state => GetStr(state, "kind"), StringComparer.Ordinal))
            {
                kinds[group.Key] = group.Count();
            }
            return (active.Count, kinds);
        }
    }

    public (int Status, JsonObject Body) Control(string tid, string action)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(tid, out var state))
            {
                return (404, new JsonObject { ["error"] = "任务不存在或已结束" });
            }
            if (action == "stop")
            {
                state["state"] = "cancelled";
                state["current"] = "已请求停止…";
            }
            else if (action == "switch_local")
            {
                if (GetStr(state, "kind") != "opds_download" || GetStr(state, "mode") == "local")
                {
                    return (400, new JsonObject { ["error"] = "仅服务端轮询中的 OPDS 任务可切换" });
                }
                if (GetStr(state, "state") is not ("running" or "downloading"))
                {
                    return (400, new JsonObject { ["error"] = "任务已结束,无法切换" });
                }
                state["mode"] = "local";
                state["current"] = "已请求切换本地直抓…";
            }
            else if (action == "pause")
            {
                return (400, new JsonObject { ["error"] = "该任务不支持暂停" });
            }
            else if (action == "resume")
            {
                if (GetStr(state, "state") == "paused")
                {
                    state["state"] = "running";
                    state["current"] = "继续下载…";
                }
            }
            return (200, new JsonObject { ["ok"] = true, ["state"] = GetStr(state, "state") });
        }
    }

    public void Prune()
    {
        lock (_gate)
        {
            var now = Now();
            var stale = _tasks
                .Where(pair => GetStr(pair.Value, "state") is "done" or "error" or "cancelled")
                .Where(pair => now - JsonUtil.Double(pair.Value["_last_read"]) > PruneAfterReadSeconds)
                .Select(pair => pair.Key)
                .ToList();
            foreach (var tid in stale) _tasks.Remove(tid);
        }
    }

    private static string GetStr(JsonObject state, string key) => JsonUtil.Str(state[key]);

    private void Log(JsonObject state, string message)
    {
        lock (_gate)
        {
            if (state["logs"] is not JsonArray logs)
            {
                logs = new JsonArray();
                state["logs"] = logs;
            }
            logs.Add(message);
            while (logs.Count > LogCap) logs.RemoveAt(0);
            state["current"] = message;
        }
    }

    private bool IsCancelled(JsonObject state)
    {
        lock (_gate) return GetStr(state, "state") == "cancelled";
    }

    private string GetMode(JsonObject state)
    {
        lock (_gate) return GetStr(state, "mode");
    }

    private void RunDownload(JsonObject state, string tid, string url, string title, string mode)
    {
        try
        {
            if (mode == "local")
            {
                RunLocal(state, tid, url, title);
                return;
            }
            RunServer(state, tid, url, title);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                state["error"] = ex.Message;
                state["state"] = "error";
            }
            Log(state, "✗ " + ex.Message);
        }
    }

    private void RunLocal(JsonObject state, string tid, string url, string title)
    {
        var bookId = Wenku8.ExtractBookId(url);
        if (string.IsNullOrEmpty(bookId))
        {
            lock (_gate)
            {
                state["error"] = "无法从链接解析书 ID,本地直抓不可用(请改用服务端模式)";
                state["state"] = "error";
            }
            return;
        }
        Log(state, "▶ 本地直抓模式:直接从 wenku8 主站抓取,进度真实");
        try
        {
            var outDir = _shelf.ResolveOutDir();
            Directory.CreateDirectory(outDir);
            void Progress(int idx, int total, string chapterTitle, bool err)
            {
                lock (_gate)
                {
                    state["done"] = idx;
                    state["total"] = total;
                    state["indeterminate"] = false;
                    state["current"] = $"第 {idx}/{total} 章 {(chapterTitle.Length > 20 ? chapterTitle[..20] : chapterTitle)}";
                }
            }
            var path = Wenku8.DownloadLocalEpub(bookId, title, outDir,
                onLog: message => Log(state, message),
                onProgress: Progress,
                cancelCheck: () =>
                {
                    if (IsCancelled(state)) throw new DownloadCancelledException("用户已停止任务");
                },
                delay: 0.1, workers: 4, imgWorkers: 4);
            long size = 0;
            try
            {
                if (File.Exists(path)) size = new FileInfo(path).Length;
            }
            catch (IOException)
            {
            }
            FinalizeSuccess(state, tid, url, title, path, size, "wenku8本地", "local");
        }
        catch (DownloadCancelledException)
        {
            lock (_gate) state["state"] = "cancelled";
            lock (_gate) state["error"] = "用户已停止任务";
            Log(state, "⏹ 用户已停止任务");
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                state["error"] = "本地直抓失败: " + ex.Message;
                state["state"] = "error";
            }
            Log(state, "✗ " + GetStr(state, "error"));
        }
    }

    private void FinalizeSuccess(
        JsonObject state,
        string tid,
        string url,
        string title,
        string path,
        long size,
        string sourceName,
        string mode)
    {
        lock (_gate)
        {
            state["out_path"] = path;
            state["done"] = 100;
            state["total"] = 100;
            state["indeterminate"] = false;
            state["state"] = "done";
        }
        var fname = Path.GetFileName(path);
        Log(state, $"✓ 已保存: {fname} ({size / 1024} KB)");
        _taskLog.LogTask("OPDS下载", title, "ok", "EPUB 下载完成",
            file: fname, size: size, source: sourceName,
            extra: new JsonObject { ["url"] = url, ["task_id"] = tid, ["mode"] = mode });
        try
        {
            _shelf.Add(title, url, "OPDS", GetStrLocked(state, "cover"));
            _shelf.Update(url, new JsonObject { ["dl_file"] = fname });
        }
        catch (Exception)
        {
            // 与 Python 一致：加入书架失败不影响下载结果
        }
        try
        {
            _covers.EnsureCover(path, GetStrLocked(state, "cover"));
        }
        catch (Exception)
        {
            // 与 Python 一致：封面缓存失败不影响下载结果
        }
    }

    private string GetStrLocked(JsonObject state, string key)
    {
        lock (_gate) return GetStr(state, key);
    }

    private void RunServer(JsonObject state, string tid, string url, string title)
    {
        var startTs = Now();
        var opdsCookieHeader = OpdsClient.CookieHeader(_paths.OpdsCookiesPath);
        var pollCount = 0;
        while (!IsCancelled(state))
        {
            var elapsed = (int)(Now() - startTs);
            if (elapsed > MaxWait)
            {
                var err = $"服务端生成超时(已等 {elapsed}s)," +
                          "请改用【本地直抓】模式重试(更快,约 1-2 分钟)";
                lock (_gate)
                {
                    state["error"] = err;
                    state["state"] = "error";
                    state["indeterminate"] = false;
                }
                _taskLog.LogTask("OPDS下载", title, "fail", err, source: "OPDS",
                    extra: new JsonObject { ["url"] = url, ["task_id"] = tid, ["mode"] = "server" });
                Log(state, "✗ " + err);
                return;
            }
            if (GetMode(state) == "local")
            {
                Log(state, "⏩ 用户已切换为本地直抓模式,重新开始…");
                lock (_gate) state["mode"] = "server";
                RunDownload(state, tid, url, title, "local");
                return;
            }
            pollCount += 1;
            lock (_gate)
            {
                state["done"] = 0;
                state["total"] = 0;
                state["indeterminate"] = true;
                state["poll_count"] = pollCount;
                state["elapsed"] = (int)(Now() - startTs);
            }
            if (pollCount >= SlowWarnAfter)
            {
                lock (_gate) state["slow_warn"] = true;
                Log(state, $"⏳ 已等待 {(int)(Now() - startTs)}s,服务端仍未生成完毕;" +
                           "可点进任务详情切换「本地直抓」(更快,约 1-2 分钟)");
            }
            else
            {
                Log(state, $"⏳ 第 {pollCount} 次检查(已等 {(int)(Now() - startTs)}s,服务端可能仍需 1-5 分钟)…");
            }

            int status = 0;
            byte[] content = Array.Empty<byte>();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
                var verifySaved = _verify.GetCookies(url);
                var verifyCookie = verifySaved is not null ? _verify.CookieHeaderFor(url) : "";
                var combinedCookie = opdsCookieHeader.Length > 0 && verifyCookie.Length > 0
                    ? opdsCookieHeader + "; " + verifyCookie
                    : opdsCookieHeader.Length > 0 ? opdsCookieHeader : verifyCookie;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent",
                    verifySaved is not null && verifySaved.Value.Ua.Length > 0
                        ? verifySaved.Value.Ua
                        : RequestUserAgent);
                if (combinedCookie.Length > 0)
                {
                    request.Headers.TryAddWithoutValidation("Cookie", combinedCookie);
                }
                using var response = PollClient.Send(request, cts.Token);
                status = (int)response.StatusCode;
                content = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                lock (_gate) state["http_status"] = status;
                if (status == 200 && content.Length > 100 &&
                    content.Length >= 2 && content[0] == 'P' && content[1] == 'K')
                {
                    if (verifySaved is not null) _verify.MarkUsedOk(url);
                    var outDir = _shelf.ResolveOutDir();
                    Directory.CreateDirectory(outDir);
                    var fname = ShelfStore.SafeFilename(title) + ".epub";
                    var path = Path.Combine(outDir, fname);
                    File.WriteAllBytes(path, content);
                    FinalizeSuccess(state, tid, url, title, path, content.LongLength, "OPDS", "server");
                    return;
                }
                if (status is 401 or 403)
                {
                    try
                    {
                        if (verifySaved is not null)
                        {
                            // 带了验证 cookies 仍被拒：判为失效，清理后重新进入待验证
                            _verify.Remove(url);
                        }
                        _verify.AddPending(url, "OPDS " + (title.Length > 20 ? title[..20] : title));
                    }
                    catch (Exception)
                    {
                        // 与 Python 一致：待验证登记失败不影响任务
                    }
                    var err = "被反爬拦截(403),请到验证中心手动验证该站点后再试";
                    lock (_gate)
                    {
                        state["error"] = err;
                        state["state"] = "error";
                        state["indeterminate"] = false;
                    }
                    _taskLog.LogTask("OPDS下载", title, "fail", err, source: "OPDS",
                        extra: new JsonObject { ["url"] = url, ["task_id"] = tid, ["mode"] = "server" });
                    Log(state, "✗ " + err);
                    return;
                }
                if (status == 202)
                {
                    Log(state, "  服务端生成中(202),继续等待…");
                }
                else if (status is >= 200 and < 300)
                {
                    Log(state, $"  HTTP {status},但内容非 EPUB 格式({content.Length} 字节),继续检查");
                }
                else if (status is >= 400 and < 600)
                {
                    var errMsg = $"服务端异常 HTTP {status}(已检查 {pollCount} 次,已等 {(int)(Now() - startTs)}s),请稍后重试";
                    lock (_gate)
                    {
                        state["error"] = errMsg;
                        state["state"] = "error";
                        state["indeterminate"] = false;
                    }
                    _taskLog.LogTask("OPDS下载", title, "fail", errMsg, source: "OPDS",
                        extra: new JsonObject { ["url"] = url, ["task_id"] = tid, ["mode"] = "server" });
                    Log(state, "✗ " + errMsg);
                    return;
                }
                else
                {
                    Log(state, $"  HTTP {status},继续检查");
                }
            }
            catch (Exception ex)
            {
                var reason = $"{ex.GetType().Name}: {ex.Message}";
                Log(state, $"  请求异常: {(reason.Length > 80 ? reason[..80] : reason)},继续检查");
            }
            if (IsCancelled(state))
            {
                Log(state, "已取消");
                return;
            }
            for (var i = 0; i < PollInterval; i++)
            {
                if (IsCancelled(state))
                {
                    Log(state, "已取消");
                    return;
                }
                if (GetMode(state) == "local")
                {
                    Log(state, "⏩ 用户已切换为本地直抓模式,重新开始…");
                    RunDownload(state, tid, url, title, "local");
                    return;
                }
                Thread.Sleep(1000);
            }
        }
    }
}
