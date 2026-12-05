using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using NovelCrawler.Backend.Download;
using NovelCrawler.Backend.Opds;

namespace NovelCrawler.Backend;

public sealed partial class ApiRouter
{
    private static readonly Regex Wenku8BookHtmRe = new(@"/book/(\d+)\.htm", RegexOptions.Compiled);
    private static readonly Regex Wenku8NovelRe = new(@"/novel/\d+/(\d+)/", RegexOptions.Compiled);

    /// <summary>POST /api/shelf/refresh {url} → 重拉目录，对比本地已下载章节数。</summary>
    private async Task<bool> ShelfRefreshAsync(HttpContext context)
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
        var entry = _shelf.Load().OfType<JsonObject>()
            .FirstOrDefault(item => JsonUtil.Str(item["url"]) == url);
        if (entry is null)
        {
            await WriteJsonAsync(context, 404, new JsonObject { ["error"] = "不在书架中" });
            return true;
        }
        var title = JsonUtil.Str(entry["title"]);
        // OPDS 书架条目:EPUB 直链(/epub/{id}.epub)或 wenku8 书页链接走 wenku8 主站目录
        if (JsonUtil.Str(entry["source"]) == "OPDS" || url.Contains("/epub/", StringComparison.Ordinal) ||
            url.Contains("wenku8", StringComparison.Ordinal) || url.Contains("wol.moe", StringComparison.Ordinal))
        {
            try
            {
                var bookId = Wenku8.ExtractBookId(url);
                if (bookId is null)
                {
                    var match = Wenku8BookHtmRe.Match(url);
                    if (!match.Success) match = Wenku8NovelRe.Match(url);
                    if (match.Success) bookId = match.Groups[1].Value;
                }
                if (bookId is null)
                {
                    await WriteJsonAsync(context, 400, new JsonObject
                    {
                        ["error"] = "无法从该 OPDS 链接解析书 ID,请用 wenku8 书页链接收藏",
                    });
                    return true;
                }
                var toc = Wenku8.FetchToc(bookId);
                var total = toc.Count;
                var have = _shelf.LocalFile(title).Chapters;
                _shelf.Update(url, new JsonObject { ["checked_chapters"] = total, ["have"] = have });
                await WriteJsonAsync(context, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["title"] = title,
                    ["total"] = total,
                    ["have"] = have,
                    ["new"] = Math.Max(0, total - have),
                });
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"检查失败: {ex.Message}" });
            }
            return true;
        }
        try
        {
            var book = _bookDetail.BookFromUrl(url);
            if (book is null)
            {
                await WriteJsonAsync(context, 400, new JsonObject { ["error"] = "无法识别该 URL 的书源" });
                return true;
            }
            var toc = _downloader.FetchToc(book);
            var total = toc.Count;
            var have = _shelf.LocalFile(book.Title).Chapters;
            _shelf.Update(url, new JsonObject { ["checked_chapters"] = total, ["have"] = have });
            await WriteJsonAsync(context, 200, new JsonObject
            {
                ["ok"] = true,
                ["title"] = book.Title,
                ["total"] = total,
                ["have"] = have,
                ["new"] = Math.Max(0, total - have),
            });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(context, 500, new JsonObject { ["error"] = $"检查失败: {ex.Message}" });
        }
        return true;
    }
}
