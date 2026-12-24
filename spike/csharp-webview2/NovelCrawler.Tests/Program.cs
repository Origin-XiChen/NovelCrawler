using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using NovelCrawler.Backend;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Runtime;
using NovelCrawler.Backend.Search;

var root = Directory.CreateTempSubdirectory("novel-tests-");
try
{
    Environment.SetEnvironmentVariable("NOVEL_DATA_DIR", root.FullName);
    Environment.SetEnvironmentVariable("NOVEL_USER_DATA_DIR", root.FullName);
    return await RunTests(new BackendPaths(root.FullName));
}
finally
{
    root.Delete(recursive: true);
}

static async Task<int> RunTests(BackendPaths paths)
{
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    await using var app = builder.Build();
    var fail = false;
    var blank = 0;
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var blocked = 0;
    app.MapGet("/toc", async () =>
    {
        if (Interlocked.Exchange(ref blocked, 0) == 1)
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        return Enumerable.Range(1, 3).Select(i => new { id = i, title = $"Chapter {i}" });
    });
    app.MapGet("/{source}/{id:int}", (string source, int id) =>
        Results.Json(new { text = fail ? null : blank == id ? "   " : $"Body {source}/{id}" }));
    await using var runtime = new BackendRuntime(paths, 0, "127.0.0.1");
    var router = new ApiRouter(paths, runtime);
    app.MapGet("/api/shelf", async (HttpContext context) => { await router.HandleAsync(context); });
    await app.StartAsync();
    var url = app.Urls.Single();
    using var client = new HttpClient { BaseAddress = new Uri(url) };
    var config = new ConfigStore(paths);
    var files = new BookFiles(paths, config);
    var covers = new CoverStore(paths, files);
    var shelf = new ShelfStore(paths);
    var fetcher = new HttpFetcher { MinDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero, MaxRetries = 1 };
    var downloader = new Downloader(config, files, covers, fetcher);
    var dir = files.GetOutDir();
    foreach (var name in new[] { "alpha", "beta" })
    {
        config.AddCustomSource(new JsonObject
        {
            ["name"] = name, ["base"] = url,
            ["api_rules"] = new JsonObject
            {
                ["toc"] = new JsonObject
                {
                    ["url"] = url + "/toc", ["name"] = "title", ["id"] = "id",
                    ["chapter_url"] = url + "/" + name + "/{cid}",
                },
                ["content"] = new JsonObject { ["rule"] = "text" },
            },
        });
        fetcher.SetInterval(name, 0);
    }

    DownloadOutcome Download(string title, string name, string format = "epub", int start = 1, int? end = null,
        Action<int, int, string, bool>? progress = null, string suffix = "") =>
        downloader.DownloadBook(new DownloadBook { Title = title, Source = name, Url = $"{url}/{name}{suffix}" },
            new DownloadOptions { Delay = 0, Format = format, Start = start, End = end },
            _ => { }, progress ?? ((_, _, _, _) => { }), () => { });

    var failures = 0;
    void Test(string name, Action body)
    {
        try
        {
            body();
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAIL {name}: {e.Message}");
            failures++;
        }
    }

    Test("same title, separate EPUB checkpoints", () =>
    {
        Download("Shared", "alpha", end: 1);
        var other = Download("Shared", "beta");
        Check(Body(other.OutPath, 1) == "Body beta/1", "chapter came from another source");
        var resumed = new List<int>();
        Download("Shared", "alpha", progress: (n, _, _, _) => resumed.Add(n));
        Check(resumed.Count == 2, "wrong source consumed the checkpoint");
    });

    foreach (var format in new[] { "txt", "epub" })
    {
        Test($"same source and title, distinct URLs retain both {format} books", () =>
        {
            var title = "Twin-" + format;
            var first = Download(title, "alpha", format, end: 1, suffix: "/1");
            var bytes = File.ReadAllBytes(first.OutPath);
            var second = Download(title, "alpha", format, start: 2, end: 2, suffix: "/2");
            Check(second.OutPath != first.OutPath && bytes.SequenceEqual(File.ReadAllBytes(first.OutPath)),
                "overwrote the first book");
            foreach (var (suffix, path) in new[] { ("/1", first.OutPath), ("/2", second.OutPath) })
            {
                var count = 0;
                var resumed = Download(title, "alpha", format, progress: (_, _, _, _) => count++, suffix: suffix);
                Check(count == 2 && resumed.Written == 3 && resumed.OutPath == path, "wrong checkpoint");
                var local = shelf.LocalFile(new JsonObject
                {
                    ["title"] = title, ["source"] = "alpha", ["url"] = url + "/alpha" + suffix, ["dl_format"] = format,
                });
                Check(local.File == Path.GetFileName(path) && local.Chapters == 3, "wrong book on shelf");
            }
        });
    }

    Test("EPUB checkpoint ownership survives loss of the output file", () =>
    {
        var first = Download("Pending", "alpha", end: 1);
        File.Delete(first.OutPath);
        var other = Download("Pending", "alpha", suffix: "/other");
        Check(other.OutPath != first.OutPath && File.Exists(first.OutPath + ".partial.json"), "checkpoint consumed");
        var count = 0;
        var resumed = Download("Pending", "alpha", progress: (_, _, _, _) => count++);
        Check(count == 2 && resumed.OutPath == first.OutPath, "original could not resume");
    });

    Test("concurrent same-name EPUB downloads reserve different files", () =>
    {
        using var arrived = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var first = Task.Run(() => Download("Parallel", "alpha", progress: (_, _, _, _) =>
        {
            arrived.Set();
            Check(resume.Wait(TimeSpan.FromSeconds(10)), "overlapping download timed out");
        }));
        DownloadOutcome other;
        try
        {
            Check(arrived.Wait(TimeSpan.FromSeconds(5)), "first download did not begin");
            other = Download("Parallel", "alpha", suffix: "/other");
        }
        finally
        {
            resume.Set();
            first.GetAwaiter().GetResult();
        }
        Check(other.OutPath != first.Result.OutPath, "two workers used the same file");
    });

    Test("failed refresh keeps last EPUB", () =>
    {
        var path = Download("Keep", "alpha").OutPath;
        var original = File.ReadAllBytes(path);
        fail = true;
        try { Download("Keep", "alpha"); }
        catch (DownloadFailureException) { }
        finally { fail = false; }
        Check(original.SequenceEqual(File.ReadAllBytes(path)), "all failures replaced an existing book");
    });

    Test("range must intersect catalog", () =>
    {
        try { Download("Invalid", "alpha", start: 4); }
        catch (DownloadFailureException) { return; }
        throw new Exception("out-of-range start produced an empty book");
    });

    Test("empty chapter is retried without replacing a good EPUB", () =>
    {
        var path = Download("Refresh", "alpha").OutPath;
        var bytes = File.ReadAllBytes(path);
        blank = 2;
        try
        {
            var result = Download("Refresh", "alpha");
            Check(result.Written == 2 && result.Failed.SequenceEqual([2]), "empty chapter counted as complete");
            Check(bytes.SequenceEqual(File.ReadAllBytes(path)), "partial update replaced the original");
        }
        finally { blank = 0; }
        var count = 0;
        Download("Refresh", "alpha", progress: (_, _, _, _) => count++);
        Check(count == 1 && Body(path, 2) == "Body alpha/2" && !File.Exists(path + ".partial.json"), "bad retry");
    });

    Test("legacy EPUB checkpoint requires matching source and body", () =>
    {
        var path = Download("Legacy", "alpha", end: 1).OutPath;
        var legacy = Path.Combine(dir, "Legacy.partial.json");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update)) zip.Comment = "";
        var chapters = JsonNode.Parse(File.ReadAllText(path + ".partial.json"))!.AsArray();
        chapters[0]!.AsObject().Remove("bookKey");
        File.WriteAllText(legacy, chapters.ToJsonString());
        File.Delete(path + ".partial.json");
        var other = Download("Legacy", "beta");
        Check(Body(other.OutPath, 1) == "Body beta/1" && File.Exists(legacy), "legacy checkpoint hijacked");
        var count = 0;
        Download("Legacy", "alpha", progress: (_, _, _, _) => count++);
        Check(count == 2, "verified checkpoint not reused");
    });

    Test("locked EPUB fails cleanly and can be retried", () =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Download("Locked", "alpha").OutPath;
        var original = File.ReadAllBytes(path);
        var refused = false;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { Download("Locked", "alpha"); }
            catch (DownloadFailureException ex) when (ex.Message.Contains("断点已保留")) { refused = true; }
        }
        Check(refused && original.SequenceEqual(File.ReadAllBytes(path)), "original changed");
        Check(!Directory.EnumerateFiles(dir, "Locked*.tmp").Any(), "temp file leaked");
        Download("Locked", "alpha", progress: (_, _, _, _) => throw new Exception("checkpoint ignored"));
    });

    Test("TXT progress counts written chapters", () =>
    {
        var counts = new List<int>();
        var result = Download("Range", "alpha", "txt", 2, 3, (n, _, _, _) => counts.Add(n));
        Check(counts.SequenceEqual([1, 2]) && result.Written == 2, "chapter number was used as count");
        Download("Range", "alpha", "txt");
        var text = File.ReadAllText(result.OutPath);
        Check(text.IndexOf("Body alpha/1", StringComparison.Ordinal) < text.IndexOf("Body alpha/2", StringComparison.Ordinal),
            "gap was appended at end");
    });

    Test("TXT conversion preserves tail after 500 paragraphs", () =>
    {
        var input = Path.Combine(dir, "Long.txt");
        File.WriteAllText(input, string.Join("\n\n", Enumerable.Range(1, 501).Select(i => $"Paragraph {i}")));
        var result = new Converter(files, covers).Convert("Long.txt");
        var last = (int)result.Body["chapters"]!;
        Check(result.Status == 200 && Body(Path.ChangeExtension(input, ".epub"), last).EndsWith("Paragraph 501"), "tail lost");
    });

    Test("TXT interruption discards only an incomplete tail", () =>
    {
        var path = Download("Interrupted", "alpha", "txt", end: 1).OutPath;
        File.AppendAllText(path, "【章节】第2章\r\n== Broken ==\r\npartial");
        var result = Download("Interrupted", "alpha", "txt");
        var text = File.ReadAllText(path);
        Check(result.Written == 3 && text.Contains("Body alpha/2") && !text.Contains("Broken"), "truncated chapter retained");
        Check(!File.Exists(path + ".chapters.json"), "stale checkpoint");
    });

    Test("TXT gap merge under file lock never appends out of order", () =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Download("Gap", "alpha", "txt", start: 2).OutPath;
        var original = File.ReadAllBytes(path);
        var refused = false;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            try { Download("Gap", "alpha", "txt"); }
            catch (DownloadFailureException) { refused = true; }
        }
        Check(refused && original.SequenceEqual(File.ReadAllBytes(path)), "gap appended or reported complete");
        Download("Gap", "alpha", "txt");
        var text = File.ReadAllText(path);
        Check(text.Contains("Body alpha/1") && text.IndexOf("alpha/1", StringComparison.Ordinal) <
            text.IndexOf("alpha/2", StringComparison.Ordinal), "retry did not fix ordering");
    });

    Test("TXT conversion does not repeat titles", () =>
    {
        var txt = Download("Marked", "alpha", "txt").OutPath;
        new Converter(files, covers).Convert(Path.GetFileName(txt));
        Check(Body(Path.ChangeExtension(txt, ".epub"), 1) == "Body alpha/1", "heading copied into paragraph");
    });

    Test("shelf selects source, format and local uploads", () =>
    {
        Download("Shelf", "alpha");
        Download("Shelf", "beta");
        Download("Shelf", "beta", "txt");
        shelf.Add("Shelf", url + "/beta", "beta", "");
        shelf.Update(url + "/beta", new JsonObject { ["dl_format"] = "txt" });
        shelf.Add("Shelf", "file:Long.txt", "local", "");
        var items = client.GetFromJsonAsync<JsonObject>("/api/shelf").GetAwaiter().GetResult()!["shelf"]!.AsArray();
        string? Local(string key) => items.OfType<JsonObject>().Single(b => (string?)b["url"] == key)["local_file"]?.GetValue<string>();
        Check(Local(url + "/beta") == "Shelf[beta].txt", "wrong local book");
        Check(Local("file:Long.txt") == "Long.txt", "wrong upload");
    });

    Test("older device cannot regress position, title or catalog", () =>
    {
        var store = new ReadingProgressStore(paths);
        store.Save("novel:sample", new JsonObject
        {
            ["total"] = 12, ["ch"] = 9, ["chapterTitle"] = "Nine", ["scroll"] = .99,
            ["chapters"] = new JsonObject { ["9"] = 1 },
        }, false);
        store.Save("novel:sample", new JsonObject
        {
            ["total"] = 5, ["ch"] = 2, ["chapterTitle"] = "Two", ["scroll"] = .7,
            ["chapters"] = new JsonObject { ["2"] = .7 },
        }, false);
        var saved = store.GetMany(null)["novel:sample"]!;
        Check((int)saved["ch"]! == 9 && (int)saved["total"]! == 12 && (string?)saved["chapterTitle"] == "Nine",
            "mismatched position and title");
        Check(saved["chapters"]!["2"] != null && saved["chapters"]!["9"] != null, "lost chapter data");
    });

    Test("replaced and stopped downloads cannot return after restart", () =>
    {
        var state = new DownloadStateStore(paths);
        var jobs = new DownloadTasks(downloader, shelf, new TaskLogStore(paths), state);
        var book = new DownloadBook { Title = "Chain", Source = "beta", Url = url + "/chain" };
        string Start() => jobs.Start(book, new JsonObject { ["delay"] = 0 });
        Interlocked.Exchange(ref blocked, 1);
        var first = Start();
        string last;
        try
        {
            Check(waiting.Task.Wait(TimeSpan.FromSeconds(5)), "worker did not start");
            var middle = Start();
            jobs.Control(middle, "stop");
            Check(state.LoadAll().Count == 0, "stop left a restore record");
            last = Start();
            Check(jobs.Status(first) is null && jobs.Status(middle) is null, "superseded task still registered");
            Check(state.LoadAll().Count == 1 && state.LoadAll()[last] != null, "unexpected restore records");
            jobs.Control(last, "pause");
            Check((string?)state.LoadAll()[last]?["state"] == "paused", "pause not persisted");
        }
        finally { release.TrySetResult(); }
        jobs.Control(last, "resume");
        Check(SpinWait.SpinUntil(() => (string?)jobs.Status(last)?["state"] == "done" && state.LoadAll().Count == 0,
            TimeSpan.FromSeconds(12)), "last worker failed to finish");
        jobs.Control(last, "stop");
        jobs.Prune();
        Check((string?)jobs.Status(last)?["state"] == "done", "late stop rewrote completed task");
        Check(jobs.RestorePersisted() == 0, "finished tasks resurrected");
    });
    await app.StopAsync();
    return failures == 0 ? 0 : 1;
}

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}

static string Body(string path, int chapter)
{
    using var zip = ZipFile.OpenRead(path);
    using var stream = (zip.GetEntry($"OEBPS/chap{chapter}.xhtml") ?? throw new Exception($"missing chapter {chapter}")).Open();
    return string.Join("\n", XDocument.Load(stream).Descendants().Where(node => node.Name.LocalName == "p").Select(node => node.Value));
}
