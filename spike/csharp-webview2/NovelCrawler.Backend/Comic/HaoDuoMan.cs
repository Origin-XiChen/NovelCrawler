using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;

namespace NovelCrawler.Backend.Comic;

/// <summary>
/// 好多漫（haoduoman.com）：静态搜索/目录 HTML；章节图片地址藏在页面 `params` 字符串里，
/// 为 Base64(AES-128-CBC) 密文（前 16 字节 IV + PKCS7 密文，密钥固定 16 字节 ASCII）。
/// </summary>
public static class HaoDuoMan
{
    private const string BaseUrl = "https://www.haoduoman.com";
    private const string SourceGroup = "haoduoman";
    private const string Ua =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private static readonly byte[] AesKey =
        Convert.FromHexString("355626526f52254a6640704a50796446");

    private static readonly Regex ParamsPattern =
        new(@"params\s*=\s*'((?:[^'\\]|\\.)*)'", RegexOptions.Singleline | RegexOptions.Compiled);

    private static Dictionary<string, string> Headers() => new(StringComparer.Ordinal)
    {
        ["User-Agent"] = Ua,
        ["Referer"] = BaseUrl + "/",
        ["Accept-Language"] = "zh-CN,zh;q=0.9",
    };

    public static List<ComicSearchHit> Search(ComicHttp http, string keyword, int limit = 20)
    {
        var url = $"{BaseUrl}/search?q={Uri.EscapeDataString(keyword ?? "")}";
        var response = http.Get(url, "GET", Headers(), null, timeout: 20, retries: 2, group: SourceGroup);
        if (response.Status != 200) throw new ComicSourceException($"好多漫 搜索失败 HTTP {response.Status}");
        var parser = new HtmlParser();
        var document = parser.ParseDocument(response.Text);
        var output = new List<ComicSearchHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.QuerySelectorAll("div.is-comic-list div.media"))
        {
            var link = item.QuerySelector("a.title") ?? item.QuerySelector("a.image") ?? item.QuerySelector("a[href*='/manhua/']");
            var href = (link?.GetAttribute("href") ?? "").Trim();
            var match = Regex.Match(href, @"/manhua/(\d+)");
            if (!match.Success || !seen.Add(match.Groups[1].Value)) continue;
            var title = (link?.TextContent ?? "").Trim();
            if (title.Length == 0)
            {
                var imgAlt = item.QuerySelector("a.image img")?.GetAttribute("alt");
                title = (imgAlt ?? "").Trim();
            }
            if (title.Length == 0) title = match.Groups[1].Value;
            var imageNode = item.QuerySelector("a.image");
            var cover = (imageNode?.GetAttribute("data-original") ??
                         item.QuerySelector("a.image img")?.GetAttribute("data-original") ??
                         item.QuerySelector("a.image img")?.GetAttribute("src") ?? "").Trim();
            if (cover.StartsWith("//", StringComparison.Ordinal)) cover = "https:" + cover;
            output.Add(new ComicSearchHit(match.Groups[1].Value, title, cover, "zh", ""));
            if (output.Count >= Math.Max(1, limit)) break;
        }
        return output;
    }

    public static List<ComicChapterHit> Chapters(ComicHttp http, string comicId)
    {
        var id = (comicId ?? "").Trim().Trim('/');
        if (id.Length == 0) throw new ComicSourceException("好多漫 缺少漫画 ID");
        var response = http.Get($"{BaseUrl}/manhua/{id}", "GET", Headers(), null,
            timeout: 20, retries: 2, group: SourceGroup);
        if (response.Status != 200) throw new ComicSourceException($"好多漫 目录获取失败 HTTP {response.Status}");
        var parser = new HtmlParser();
        var document = parser.ParseDocument(response.Text);
        var output = new List<ComicChapterHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in document.QuerySelectorAll("ul.comic-chapters li a[href]"))
        {
            var href = (anchor.GetAttribute("href") ?? "").Trim();
            var match = Regex.Match(href, @"/manhua/\d+/(\d+)\.html");
            if (!match.Success || !seen.Add(match.Groups[1].Value)) continue;
            var title = Regex.Replace(anchor.TextContent ?? "", @"\s+", " ").Trim();
            if (title.Length == 0) title = "第" + match.Groups[1].Value + "话";
            output.Add(new ComicChapterHit(match.Groups[1].Value, title, "", title, "zh"));
        }
        if (output.Count == 0) throw new ComicSourceException("好多漫 目录为空");
        return output;
    }

    public static List<string> Pages(ComicHttp http, string comicId, string epId)
    {
        var cid = (comicId ?? "").Trim();
        var ep = (epId ?? "").Trim();
        if (cid.Length == 0 || ep.Length == 0) throw new ComicSourceException("好多漫 漫画或章节 ID 为空");
        var url = $"{BaseUrl}/manhua/{cid}/{ep}.html";
        var response = http.Get(url, "GET", Headers(), null, timeout: 20, retries: 2, group: SourceGroup);
        if (response.Status != 200) throw new ComicSourceException($"好多漫 章节获取失败 HTTP {response.Status}");
        var match = ParamsPattern.Match(response.Text);
        if (!match.Success) throw new ComicSourceException("好多漫 章节页缺少加密参数");
        var token = UnescapeJsString(match.Groups[1].Value);
        var payload = DecryptParams(token, url);
        var images = payload["chapter_images"] as JsonArray;
        var host = JsonUtil.Str(payload["images_domain"]);
        if (host.Length == 0 && payload["images_hosts"] is JsonArray hosts && hosts.Count > 0)
        {
            host = JsonUtil.Str(hosts[0]);
        }
        if (host.Length == 0) host = JsonUtil.Str(payload["cdnurl"]);
        var output = new List<string>();
        if (images is not null)
        {
            foreach (var node in images)
            {
                var imageUrl = JsonUtil.Str(node).Trim();
                if (imageUrl.Length == 0) continue;
                if (imageUrl.StartsWith("//", StringComparison.Ordinal)) imageUrl = "https:" + imageUrl;
                else if (!imageUrl.StartsWith("http", StringComparison.Ordinal) && host.Length > 0)
                {
                    imageUrl = host.TrimEnd('/') + "/" + imageUrl.TrimStart('/');
                }
                if (imageUrl.StartsWith("http", StringComparison.Ordinal)) output.Add(imageUrl);
            }
        }
        if (output.Count == 0) throw new ComicSourceException("好多漫 章节没有图片");
        return output.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>解密好多漫页面 params 字符串（Base64 → [IV 16B][AES-128-CBC/PKCS7] → UTF-8 JSON）。</summary>
    internal static JsonObject DecryptParams(string token, string pageUrl = BaseUrl)
    {
        var cleaned = token.Trim();
        var pad = (4 - cleaned.Length % 4) % 4;
        if (pad > 0) cleaned += new string('=', pad);
        byte[] data;
        try
        {
            data = Convert.FromBase64String(cleaned);
        }
        catch (FormatException ex)
        {
            throw new ComicSourceException("好多漫 加密参数不是合法 Base64: " + ex.Message);
        }
        if (data.Length <= 32) throw new ComicSourceException("好多漫 加密参数长度异常");
        using var aes = Aes.Create();
        aes.KeySize = 128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = AesKey;
        aes.IV = data.AsSpan(0, 16).ToArray();
        byte[] plainBytes;
        try
        {
            using var decryptor = aes.CreateDecryptor();
            plainBytes = decryptor.TransformFinalBlock(data, 16, data.Length - 16);
        }
        catch (CryptographicException ex)
        {
            throw new ComicSourceException("好多漫 加密参数解密失败: " + ex.Message);
        }
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(Encoding.UTF8.GetString(plainBytes));
        }
        catch (JsonException ex)
        {
            throw new ComicSourceException("好多漫 解密结果不是合法 JSON: " + ex.Message);
        }
        if (node is not JsonObject obj) throw new ComicSourceException("好多漫 解密结果不是对象");
        var host = JsonUtil.Str(obj["host"]);
        if (host.Length > 0 && Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri) &&
            !string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase))
        {
            throw new ComicSourceException("好多漫 解密结果域名不匹配");
        }
        return obj;
    }

    private static string UnescapeJsString(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch != '\\' || i + 1 >= raw.Length)
            {
                builder.Append(ch);
                continue;
            }
            var next = raw[++i];
            switch (next)
            {
                case 'u' when i + 4 < raw.Length &&
                              int.TryParse(raw.AsSpan(i + 1, 4), NumberStyles.HexNumber,
                                  CultureInfo.InvariantCulture, out var code):
                    builder.Append((char)code);
                    i += 4;
                    break;
                case 'x' when i + 2 < raw.Length &&
                              int.TryParse(raw.AsSpan(i + 1, 2), NumberStyles.HexNumber,
                                  CultureInfo.InvariantCulture, out var xcode):
                    builder.Append((char)xcode);
                    i += 2;
                    break;
                case 'n':
                    builder.Append('\n');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 't':
                    builder.Append('\t');
                    break;
                default:
                    builder.Append(next);
                    break;
            }
        }
        return builder.ToString();
    }
}
