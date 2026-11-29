using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Reading;

namespace NovelCrawler.Backend;

/// <summary>静态页面、下载文件与宿主前端注入；与 Python Handler._do_get 的静态分支同语义。</summary>
public sealed partial class ApiRouter
{
    private static readonly Dictionary<string, string> StaticMime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".css"] = "text/css",
        [".js"] = "application/javascript",
        [".mjs"] = "application/javascript",
        [".map"] = "application/json",
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".json"] = "application/json",
        [".txt"] = "text/plain; charset=utf-8",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon",
        [".webmanifest"] = "application/manifest+json",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
    };

    private async Task<bool> HandleWebAsync(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            return false;
        }

        var path = context.Request.Path.Value ?? "";
        if (path is "/" or "/index.html" or "/static/index.html")
        {
            context.Response.Redirect("/app/");
            return true;
        }

        if (path == "/mobile")
        {
            return await ServeStaticFileAsync(context, _info.WebRoot, "mobile.html", "");
        }

        if (path == "/reader.html")
        {
            return await ServeStaticFileAsync(context, _info.WebRoot, "reader.html", "");
        }

        if (path == "/direct")
        {
            var attachment = HasTruthyQuery(context, "dl");
            return await ServeStaticFileAsync(context, _info.WebRoot, "direct.html",
                attachment ? "漫画+小说-远程直连.html" : "");
        }

        if (path == "/offline-mobile")
        {
            await WriteJsonAsync(context, 410, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "单文件离线 HTML 已不再支持，请用「离线手机包(ZIP)」",
                ["code"] = "offline_html_removed",
            });
            return true;
        }

        if (path.StartsWith("/static/", StringComparison.Ordinal))
        {
            return await ServeStaticFileAsync(context, _info.WebRoot, path["/static/".Length..], "");
        }

        if (path is "/m" or "/m/")
        {
            return await ServeStaticFileAsync(context, _info.WebRoot,
                Path.Combine("mobile-app", "index.html"), "");
        }

        if (path.StartsWith("/m/", StringComparison.Ordinal))
        {
            var rel = path["/m/".Length..];
            return await ServeStaticFileAsync(context, Path.Combine(_info.WebRoot, "mobile-app"),
                Path.HasExtension(rel) ? rel : "index.html", "");
        }

        if (path is "/app" or "/app/")
        {
            return await ServeAppIndexAsync(context);
        }

        if (path == "/app/__host_shim.js")
        {
            if (_info.HostShim is null)
            {
                return false;
            }

            context.Response.ContentType = "application/javascript; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(_info.HostShim(context), context.RequestAborted);
            return true;
        }

        if (path.StartsWith("/app/", StringComparison.Ordinal))
        {
            var rel = path["/app/".Length..];
            if (Path.HasExtension(rel))
            {
                return await ServeStaticFileAsync(context, Path.Combine(_info.WebRoot, "app"), rel, "");
            }

            return await ServeAppIndexAsync(context);
        }

        if (path.StartsWith("/icon/", StringComparison.Ordinal))
        {
            var rel = path["/icon/".Length..];
            var file = ResolveUnder(_info.IconRoot, rel);
            if (file is null)
            {
                return await NotFoundAsync(context);
            }

            var ctype = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".ico" => "image/x-icon",
                ".svg" => "image/svg+xml",
                _ => "application/octet-stream",
            };
            await SendFileAsync(context, file, ctype, "", false);
            return true;
        }

        if (path.StartsWith("/downloads/", StringComparison.Ordinal))
        {
            await ServeDownloadAsync(context, path["/downloads/".Length..]);
            return true;
        }

        return false;
    }

    private async Task<bool> ServeAppIndexAsync(HttpContext context)
    {
        var index = Path.Combine(_info.WebRoot, "app", "index.html");
        if (!File.Exists(index))
        {
            return await NotFoundAsync(context);
        }

        var html = await File.ReadAllTextAsync(index, context.RequestAborted);
        if (_info.TransformAppHtml is not null)
        {
            html = _info.TransformAppHtml(context, html);
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = System.Text.Encoding.UTF8.GetByteCount(html);
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.WriteAsync(html, context.RequestAborted);
        }
        return true;
    }

    private async Task<bool> ServeStaticFileAsync(HttpContext context, string root, string rel,
        string attachmentFilename)
    {
        var file = ResolveUnder(root, rel);
        if (file is null)
        {
            return await NotFoundAsync(context);
        }

        var ctype = StaticMime.TryGetValue(Path.GetExtension(file), out var mapped)
            ? mapped
            : "application/octet-stream";
        await SendFileAsync(context, file, ctype, attachmentFilename, attachmentFilename.Length > 0);
        return true;
    }

    private async Task ServeDownloadAsync(HttpContext context, string rel)
    {
        var bases = new List<string>();
        if (rel.StartsWith("comic/", StringComparison.OrdinalIgnoreCase))
        {
            bases.Add(Path.GetDirectoryName(Path.GetFullPath(_paths.ComicOutDir)) ?? _paths.DefaultOut);
        }
        else
        {
            bases.Add(Path.GetFullPath(_files.GetOutDir()));
            var legacy = Path.GetFullPath(Path.Combine(_paths.DataDir, "downloads"));
            if (!bases.Contains(legacy, StringComparer.OrdinalIgnoreCase)) bases.Add(legacy);
        }

        string? file = null;
        foreach (var root in bases)
        {
            file = ResolveUnder(root, rel);
            if (file is not null) break;
        }

        if (file is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "not found" });
            return;
        }

        var ctype = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".epub" => "application/epub+zip",
            ".pdf" => "application/pdf",
            _ => "text/plain; charset=utf-8",
        };
        var attachment = HasTruthyQuery(context, "dl");
        var sid = context.Request.Query["sid"].ToString().Trim();
        var filename = attachment ? Path.GetFileName(file) : "";
        await SendFileAsync(context, file, ctype, filename, attachment, sid);
    }

    private async Task SendFileAsync(HttpContext context, string path, string ctype, string attachmentFilename,
        bool attachment, string sid = "")
    {
        var total = new FileInfo(path).Length;
        var isPdf = ctype.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase);
        var isHtml = path.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
        long start = 0;
        long length = total;
        var partial = false;
        if (!attachment && isPdf && TryParseRange(context.Request.Headers.Range.ToString(), total,
                out var rangeStart, out var rangeEnd))
        {
            if (rangeStart >= total)
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers.ContentRange = $"bytes */{total}";
                context.Response.ContentLength = 0;
                return;
            }
            start = rangeStart;
            length = rangeEnd - rangeStart + 1;
            partial = true;
        }

        context.Response.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        context.Response.ContentType = ctype;
        if (partial)
        {
            context.Response.Headers.ContentRange = $"bytes {start}-{start + length - 1}/{total}";
        }
        else if (isPdf)
        {
            context.Response.Headers.AcceptRanges = "bytes";
        }
        if (attachment)
        {
            context.Response.Headers.ContentDisposition =
                "attachment; filename*=UTF-8''" + PyPath.Quote(
                    attachmentFilename.Length > 0 ? attachmentFilename : Path.GetFileName(path));
        }
        if (isHtml)
        {
            context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        }
        context.Response.ContentLength = length;

        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        var progress = attachment && sid.Length is > 0 and <= 64;
        if (progress)
        {
            _syncSessions.Touch(context, sid, Path.GetFileName(path), total, 0, "downloading");
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, useAsync: true);
        if (start > 0) stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[65536];
        long sent = 0;
        while (sent < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - sent)),
                context.RequestAborted);
            if (read <= 0) break;
            await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
            sent += read;
            if (progress)
            {
                _syncSessions.Touch(context, sid, Path.GetFileName(path), total, sent,
                    sent >= length ? "done" : "downloading");
            }
        }
    }

    private static bool TryParseRange(string header, long total, out long start, out long end)
    {
        start = 0;
        end = total - 1;
        var value = header.Trim();
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        value = value["bytes=".Length..].Trim();
        var dash = value.IndexOf('-');
        if (dash < 0) return false;
        var left = value[..dash].Trim();
        var right = value[(dash + 1)..].Trim();
        if (left.Length == 0)
        {
            if (right.Length == 0) return false;
            if (!long.TryParse(right, out var suffix) || suffix <= 0) return false;
            start = Math.Max(0, total - suffix);
            end = total - 1;
            return true;
        }

        if (!long.TryParse(left, out start) || start < 0) return false;
        if (right.Length == 0)
        {
            end = total - 1;
        }
        else if (!long.TryParse(right, out end) || end < start)
        {
            return false;
        }
        if (start >= total)
        {
            end = total - 1;
            return true;
        }
        if (end >= total) end = total - 1;
        return start <= end;
    }

    private static bool HasTruthyQuery(HttpContext context, string name)
    {
        return context.Request.Query.TryGetValue(name, out var value) &&
               value.ToString().Length > 0;
    }

    private static string? ResolveUnder(string root, string rel)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        var baseDir = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(baseDir, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (full != baseDir &&
            !full.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return File.Exists(full) ? full : null;
    }

    private static async Task<bool> NotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync("{\"error\":\"not found\"}", context.RequestAborted);
        return true;
    }
}
