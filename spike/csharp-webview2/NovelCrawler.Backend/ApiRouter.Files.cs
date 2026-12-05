using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Reading;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private static readonly Regex BoundaryRe = new("boundary=([^;]+)", RegexOptions.Compiled);
    private static readonly Regex FilenameRe = new("filename=\"([^\"]*)\"", RegexOptions.Compiled);

    private const long UploadLimit = 500L * 1024 * 1024;

    /// <summary>DELETE /api/file?name= → 删除下载目录中的书文件。</summary>
    private async Task<bool> FileDeleteAsync(HttpContext context)
    {
        var fname = FirstQuery(context, "name").Trim();
        var path = _files.ResolveBookFile(fname);
        if (path is null)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = false, ["error"] = "文件不存在" });
            return true;
        }
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = false, ["error"] = ex.Message });
            return true;
        }
        await WriteJsonAsync(context, 200, new JsonObject { ["ok"] = true });
        return true;
    }

    /// <summary>POST /api/upload(multipart 字段 file)→ 保存 .txt/.epub 到下载目录并默认入书架。</summary>
    private async Task<bool> UploadAsync(HttpContext context)
    {
        var ctype = context.Request.ContentType ?? "";
        var boundaryMatch = BoundaryRe.Match(ctype);
        if (!ctype.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            !boundaryMatch.Success)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "需要 multipart/form-data 上传" });
            return true;
        }
        var boundary = boundaryMatch.Groups[1].Value.Trim().Trim('"');
        var length = context.Request.ContentLength ?? 0;
        if (length <= 0 || length > UploadLimit)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "非法文件大小" });
            return true;
        }
        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = UploadLimit + 1024 * 1024;
        }

        var fname = "";
        byte[] payload = Array.Empty<byte>();
        var reader = new MultipartReader(boundary, context.Request.Body);
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync()) is not null)
        {
            var disposition = section.ContentDisposition ?? "";
            if (!disposition.Contains("name=\"file\"", StringComparison.Ordinal)) continue;
            var filenameMatch = FilenameRe.Match(disposition);
            if (!filenameMatch.Success) continue;
            fname = filenameMatch.Groups[1].Value;
            using var buffer = new MemoryStream();
            await section.Body.CopyToAsync(buffer);
            payload = buffer.ToArray();
            break;
        }
        if (fname.Length == 0)
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "未选择文件" });
            return true;
        }
        fname = PyPath.BaseName(fname.Replace('\\', '/'));
        if (!fname.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
            !fname.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "仅支持 .txt / .epub 文件" });
            return true;
        }
        var outDir = _files.GetOutDir();
        Directory.CreateDirectory(outDir);
        var safe = Downloader.SafeFileName(fname);
        var path = Path.Combine(outDir, safe);
        var n = 1;
        while (File.Exists(path))
        {
            var stem = Path.GetFileNameWithoutExtension(safe);
            var ext = Path.GetExtension(safe);
            path = Path.Combine(outDir, $"{stem}({n}){ext}");
            n++;
        }
        try
        {
            File.WriteAllBytes(path, payload);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"写入失败: {ex.Message}" });
            return true;
        }
        var savedName = Path.GetFileName(path);
        var size = new FileInfo(path).Length;
        try
        {
            var title = ShelfStore.SafeFilename(Path.GetFileNameWithoutExtension(safe));
            _shelf.Add(title, "file:" + savedName, "本地上传", "");
        }
        catch (Exception)
        {
        }
        await WriteJsonAsync(context, 200, new JsonObject
        {
            ["ok"] = true,
            ["file"] = savedName,
            ["size"] = size,
        });
        return true;
    }
}
