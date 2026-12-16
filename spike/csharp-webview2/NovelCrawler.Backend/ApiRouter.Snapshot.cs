using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using NovelCrawler.Backend.Comic;
using NovelCrawler.Backend.Reading;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private sealed class SnapshotJob
    {
        public string Status = "packing";
        public int Progress;
        public long Est;
        public string Tmp = "";
        public List<string> Favs = new();
        public List<(string Title, List<string> Pdfs)> Comics = new();
        public bool WithFiles;
        public string Sid = "";
        public string Error = "";
        public double T0;
    }

    private static readonly object SnapshotGate = new();
    private static readonly Dictionary<string, SnapshotJob> SnapshotJobs = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions SnapJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex AssetTagRe =
        new("(?:src|poster)\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>POST /api/snapshot_start {favs, comics, with_files, sid} → {job_id, est}</summary>
    private async Task<bool> SnapshotStartAsync(HttpContext context)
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
        var favs = (data["favs"] as JsonArray ?? new JsonArray())
            .Select(JsonUtil.Str)
            .Where(name => name.Trim().Length > 0)
            .ToList();
        var comics = (data["comics"] as JsonArray ?? new JsonArray())
            .Select(JsonUtil.Str)
            .Where(name => name.Trim().Length > 0)
            .ToList();
        var withFiles = data["with_files"] is null || JsonUtil.Truthy(data["with_files"]);
        var sid = JsonUtil.Str(data["sid"]);
        if (sid.Length > 64) sid = sid[..64];

        var goodFavs = new List<string>();
        foreach (var fname in favs)
        {
            if (_files.ResolveBookFile(fname) is not null) goodFavs.Add(fname);
        }
        var goodComics = new List<(string Title, List<string> Pdfs)>();
        foreach (var title in comics)
        {
            if (title.Contains("..", StringComparison.Ordinal) ||
                title.Contains('/') || title.Contains('\\')) continue;
            var dir = Path.Combine(_paths.ComicOutDir, title);
            if (!Directory.Exists(dir)) continue;
            var pdfs = ListPdfs(dir);
            if (pdfs.Count > 0) goodComics.Add((title, pdfs));
        }
        if (goodFavs.Count == 0 && goodComics.Count == 0)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["error"] = "没有可打包的内容" });
            return true;
        }

        var now = JsonUtil.NowSeconds();
        lock (SnapshotGate)
        {
            foreach (var (jid, old) in SnapshotJobs.ToList())
            {
                if (now - old.T0 <= 7200) continue;
                SnapshotJobs.Remove(jid);
                TryDelete(old.Tmp);
            }
        }
        var jobId = "snap" + Guid.NewGuid().ToString("N")[..12];
        var tmp = Path.Combine(_paths.DataDir, $"novelist_snap_{jobId}.zip");
        var est = 250000L;
        foreach (var fname in goodFavs)
        {
            try
            {
                var fp = _files.ResolveBookFile(fname);
                if (fp is not null) est += (long)(new FileInfo(fp).Length * 2.1);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        foreach (var comic in goodComics)
        {
            foreach (var pdf in comic.Pdfs)
            {
                try
                {
                    est += new FileInfo(Path.Combine(_paths.ComicOutDir, comic.Title, pdf)).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        var job = new SnapshotJob
        {
            Est = est,
            Tmp = tmp,
            Favs = goodFavs,
            Comics = goodComics,
            WithFiles = withFiles,
            Sid = sid,
            T0 = now,
        };
        lock (SnapshotGate)
        {
            SnapshotJobs[jobId] = job;
        }
        _ = Task.Run(() => RunSnapshotAsync(jobId, context));
        await WriteJsonAsync(context, 200, new JsonObject { ["job_id"] = jobId, ["est"] = est });
        return true;
    }

    /// <summary>后台线程：生成 ZIP 快照，按文件粒度累计进度并上报手机会话。</summary>
    private async Task RunSnapshotAsync(string jobId, HttpContext context)
    {
        SnapshotJob? job;
        lock (SnapshotGate)
        {
            SnapshotJobs.TryGetValue(jobId, out job);
        }
        if (job is null) return;
        var est = Math.Max(1, job.Est);
        var done = 0L;

        void Report(bool final = false)
        {
            var progress = (int)Math.Min(100, done * 100 / est);
            lock (SnapshotGate)
            {
                job.Progress = progress;
            }
            try
            {
                _syncSessions.Touch(context, job.Sid, "打包快照", est, done,
                    final ? "done" : "packing");
            }
            catch (Exception)
            {
            }
        }

        try
        {
            await Task.Yield();
            var metaBooks = new JsonArray();
            using (var archive = ZipFile.Open(job.Tmp, ZipArchiveMode.Create))
            {
                foreach (var fname in job.Favs)
                {
                    var fp = _files.ResolveBookFile(fname);
                    if (fp is null) continue;
                    var chapters = new JsonArray();
                    try
                    {
                        if (fname.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
                        {
                            using var epub = ZipFile.OpenRead(fp);
                            foreach (var chapter in EpubReader.Parse(fp))
                            {
                                chapters.Add(new JsonObject
                                {
                                    ["title"] = chapter.Title,
                                    ["html"] = InlineAssets(chapter.Html, epub),
                                });
                            }
                        }
                        else
                        {
                            foreach (var chapter in TxtBookReader.ParseTxt(fp))
                            {
                                chapters.Add(new JsonObject
                                {
                                    ["title"] = chapter.Title.Length > 0
                                        ? chapter.Title
                                        : $"第{chapter.Idx}章",
                                    ["text"] = chapter.Text,
                                });
                            }
                        }
                    }
                    catch (Exception)
                    {
                        chapters = new JsonArray();
                    }
                    var dataName = PyPath.Quote(fname, "");
                    var payload = new JsonObject { ["chapters"] = chapters };
                    var js = "window.__SNAP_DATA__ = window.__SNAP_DATA__ || {};" +
                             "window.__SNAP_DATA__[" + JsonSerializer.Serialize(fname, SnapJson) +
                             "] = " + JsonSerializer.Serialize(payload, SnapJson) + ";";
                    var jsBytes = Encoding.UTF8.GetBytes(js);
                    WriteZipEntry(archive, $"data/{fname}.js", jsBytes, CompressionLevel.Optimal);
                    done += jsBytes.Length;

                    var coverArc = "";
                    try
                    {
                        var coverPath = _covers.EnsureCover(fp);
                        if (coverPath.Length > 0)
                        {
                            var coverBytes = File.ReadAllBytes(coverPath);
                            if (coverBytes.Length > 0)
                            {
                                coverArc = $"covers/{dataName}";
                                WriteZipEntry(archive, coverArc, coverBytes, CompressionLevel.NoCompression);
                                done += coverBytes.Length;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        coverArc = "";
                    }
                    metaBooks.Add(new JsonObject
                    {
                        ["name"] = fname,
                        ["size"] = new FileInfo(fp).Length,
                        ["chs"] = chapters.Count,
                        ["has_body"] = chapters.Count > 0,
                        ["data"] = $"data/{dataName}.js",
                        ["cover"] = coverArc,
                    });
                    Report();
                }

                if (job.WithFiles)
                {
                    foreach (var fname in job.Favs)
                    {
                        var fp = _files.ResolveBookFile(fname);
                        if (fp is null) continue;
                        using (var source = File.OpenRead(fp))
                        using (var target = archive.CreateEntry($"files/{fname}", CompressionLevel.Optimal)
                                   .Open())
                        {
                            source.CopyTo(target);
                        }
                        done += new FileInfo(fp).Length;
                        Report();
                    }
                }

                var comicEntries = new JsonArray();
                foreach (var comic in job.Comics)
                {
                    var arcDir = "comics/" + PyPath.Quote(comic.Title, "");
                    var pages = 0;
                    var chapters = new JsonArray();
                    var bookDir = Path.Combine(_paths.ComicOutDir, comic.Title);
                    foreach (var pdf in comic.Pdfs)
                    {
                        if (!PdfImages.TryReadPages(Path.Combine(bookDir, pdf), out var pageList)) continue;
                        var label = Path.GetFileNameWithoutExtension(pdf);
                        var start = pages + 1;
                        foreach (var page in pageList)
                        {
                            pages++;
                            WriteZipEntry(archive, $"{arcDir}/pages/{pages:0000}.jpg", page,
                                CompressionLevel.NoCompression);
                        }
                        chapters.Add(new JsonObject
                        {
                            ["label"] = label,
                            ["from"] = start,
                            ["pages"] = pageList.Count,
                        });
                    }
                    if (pages > 0)
                    {
                        comicEntries.Add(new JsonObject
                        {
                            ["title"] = comic.Title,
                            ["dir"] = arcDir,
                            ["pages"] = pages,
                            ["chapters"] = chapters,
                        });
                    }
                    Report();
                }

                var byTitle = comicEntries.OfType<JsonObject>()
                    .ToDictionary(item => JsonUtil.Str(item["title"]), item => item, StringComparer.Ordinal);
                var metaComics = new JsonArray();
                foreach (var comic in job.Comics)
                {
                    byTitle.TryGetValue(comic.Title, out var entry);
                    metaComics.Add(new JsonObject
                    {
                        ["title"] = comic.Title,
                        ["files"] = new JsonArray(comic.Pdfs.Select(name => (JsonNode)name).ToArray()),
                        ["dir"] = "files/" + PyPath.Quote(comic.Title, ""),
                        ["pages_dir"] = entry is null ? "" : JsonUtil.Str(entry["dir"]),
                        ["pages"] = entry is null ? 0 : JsonUtil.Int(entry["pages"]),
                        ["chapters"] = entry is null ? new JsonArray() : entry["chapters"]!.DeepClone(),
                    });
                }

                var meta = new JsonObject
                {
                    ["gen_time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                    ["format"] = "zip",
                    ["with_files"] = job.WithFiles,
                    ["books"] = metaBooks.DeepClone(),
                    ["comics"] = metaComics,
                };
                var snapshotHtml = Path.Combine(_info.WebRoot, "snapshot.html");
                string html;
                try
                {
                    html = await File.ReadAllTextAsync(snapshotHtml);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("snapshot.html 不存在");
                }
                const string marker = "const SNAP_RAW = null;";
                var metaJson = JsonSerializer.Serialize(meta, SnapJson).Replace("</", "<\\/");
                var inject = "const SNAP_RAW = " + metaJson + ";";
                html = html.Contains(marker, StringComparison.Ordinal)
                    ? html.Replace(marker, inject)
                    : html.Replace("</head>", "<script>" + inject + "</script></head>");
                var htmlBytes = Encoding.UTF8.GetBytes(html);
                WriteZipEntry(archive, "index.html", htmlBytes, CompressionLevel.Optimal);
                done += htmlBytes.Length;

                var manifest = new JsonObject
                {
                    ["bundle_version"] = 1,
                    ["kind"] = "snapshot",
                    ["id"] = "snapshot:" + DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                    ["title"] = "NovelCrawler 离线包",
                    ["file"] = "",
                    ["generated"] = (long)JsonUtil.NowSeconds(),
                    ["total"] = metaBooks.Count,
                    ["comics"] = comicEntries.DeepClone(),
                    ["books"] = new JsonArray(metaBooks.OfType<JsonObject>().Select(book =>
                        (JsonNode)new JsonObject
                        {
                            ["file"] = JsonUtil.Str(book["name"]),
                            ["title"] = Path.GetFileNameWithoutExtension(JsonUtil.Str(book["name"])),
                            ["size"] = JsonUtil.Int(book["size"]),
                            ["chapters"] = JsonUtil.Int(book["chs"]),
                            ["has_body"] = JsonUtil.Truthy(book["has_body"]),
                            ["data"] = JsonUtil.Str(book["data"]),
                            ["cover"] = JsonUtil.Str(book["cover"]),
                        }).ToArray()),
                };
                WriteZipEntry(archive, "manifest.json",
                    JsonSerializer.SerializeToUtf8Bytes(manifest, SnapJson), CompressionLevel.Optimal);
            }

            Report(final: true);
            lock (SnapshotGate)
            {
                job.Status = "ready";
                job.Progress = 100;
            }
        }
        catch (Exception ex)
        {
            lock (SnapshotGate)
            {
                job.Status = "error";
                job.Error = ex.Message;
            }
            TryDelete(job.Tmp);
            try
            {
                _syncSessions.Touch(context, job.Sid, "打包快照", est, done, "error");
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>把 html 中 /api/epub_asset 引用的资源替换为 data URI（离线可显示）。</summary>
    private static string InlineAssets(string html, ZipArchive archive)
    {
        if (html.Length == 0) return html;
        return AssetTagRe.Replace(html, match =>
        {
            var src = match.Groups[1].Value;
            if (!src.StartsWith("/api/", StringComparison.Ordinal)) return match.Value;
            var q = src.IndexOf('?');
            var pathPart = q >= 0 ? src[..q] : src;
            if (pathPart != "/api/epub_asset") return match.Value;
            string assetPath;
            try
            {
                var query = QueryHelpers.ParseQuery(q >= 0 ? src[(q + 1)..] : "");
                assetPath = query.TryGetValue("path", out var values) ? values.FirstOrDefault() ?? "" : "";
            }
            catch (Exception)
            {
                return match.Value;
            }
            if (assetPath.Length == 0 || assetPath.Split('/').Contains("..")) return match.Value;
            var entry = archive.GetEntry(assetPath);
            if (entry is null) return match.Value;
            byte[] raw;
            try
            {
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                raw = buffer.ToArray();
            }
            catch (Exception)
            {
                return match.Value;
            }
            var ext = Path.GetExtension(assetPath).ToLowerInvariant();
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
                _ => "image/jpeg",
            };
            return "src=\"data:" + ctype + ";base64," + Convert.ToBase64String(raw) + "\"";
        });
    }

    private static void WriteZipEntry(ZipArchive archive, string name, byte[] data,
        CompressionLevel level)
    {
        var entry = archive.CreateEntry(name, level);
        using var stream = entry.Open();
        stream.Write(data);
    }

    /// <summary>GET /api/snapshot_status?job= → {status: packing/ready/error/not_found, progress, est, error}</summary>
    private async Task<bool> SnapshotStatusAsync(HttpContext context)
    {
        var jid = FirstQuery(context, "job").Trim();
        string? status = null;
        var progress = 0;
        var est = 0L;
        var error = "";
        lock (SnapshotGate)
        {
            if (SnapshotJobs.TryGetValue(jid, out var job))
            {
                status = job.Status;
                progress = job.Progress;
                est = job.Est;
                error = job.Error;
            }
        }
        if (status is null)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["status"] = "not_found" });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["status"] = status,
            ["progress"] = progress,
            ["est"] = est,
            ["error"] = error,
        });
        return true;
    }

    /// <summary>GET /api/snapshot_download?job= → ZIP 附件(带时间戳文件名)，发送后清理任务。</summary>
    private async Task<bool> SnapshotDownloadAsync(HttpContext context)
    {
        var jid = FirstQuery(context, "job").Trim();
        SnapshotJob? job;
        string status;
        lock (SnapshotGate)
        {
            SnapshotJobs.TryGetValue(jid, out job);
            status = job?.Status ?? "";
        }
        if (job is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "任务不存在" });
            return true;
        }
        if (status != "ready")
        {
            await WriteJsonAsync(context, 409, new JsonObject { ["error"] = "任务尚未完成" });
            return true;
        }
        var filename = "NovelCrawler-Offline-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".zip";
        await SendAttachmentAsync(context, job.Tmp, "application/zip", filename);
        lock (SnapshotGate)
        {
            SnapshotJobs.Remove(jid);
        }
        TryDelete(job.Tmp);
        return true;
    }
}
