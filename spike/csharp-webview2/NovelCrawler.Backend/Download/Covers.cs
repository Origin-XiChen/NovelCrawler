using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Reading;
using NovelCrawler.Backend.Verify;
using SkiaSharp;

namespace NovelCrawler.Backend.Download;

/// <summary>封面缓存，对齐 novel/covers.py 的 find/save/ensure/cover_bytes_for。</summary>
public sealed class CoverStore
{
    private static readonly string[] ImageExts = { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp" };
    private const long MaxBytes = 8 * 1024 * 1024;
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly ConcurrentDictionary<string, object> Locks = new(StringComparer.Ordinal);

    private readonly BookFiles _files;
    private readonly BackendPaths _paths;
    private readonly VerifyStore? _verify;

    public CoverStore(BackendPaths paths, BookFiles files, VerifyStore? verify = null)
    {
        _paths = paths;
        _files = files;
        _verify = verify;
    }

    public string CacheDir(bool create = true)
    {
        var path = Path.Combine(_files.GetOutDir(), ".covers");
        if (!create) return path;
        try
        {
            Directory.CreateDirectory(path);
            return path;
        }
        catch (IOException)
        {
            return "";
        }
    }

    public static string Key(string fileName)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(fileName)));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string ContentType(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/jpeg",
        };
    }

    /// <summary>列表页用：不联网，只判断缓存 / EPUB 内嵌 / 书架里是否有封面地址。</summary>
    public bool HasCover(string src)
    {
        var name = Path.GetFileName(src);
        if (FindCover(name).Length > 0) return true;
        return EpubEmbeddedCover(src).Length > 0 || ShelfCoverUrl(name).Length > 0;
    }

    /// <summary>没有缓存时从 EPUB 声明的 cover-image 抽出来回填缓存。</summary>
    private string EpubEmbeddedCover(string src)
    {
        if (!src.EndsWith(".epub", StringComparison.OrdinalIgnoreCase) || !File.Exists(src)) return "";
        try
        {
            var rel = EpubReader.EpubCoverPath(src);
            if (rel.Length == 0) return "";
            var data = EpubReader.ReadAsset(src, rel);
            return SaveCover(Path.GetFileName(src), data);
        }
        catch (Exception)
        {
            return "";
        }
    }

    public string FindCover(string fileName)
    {
        var baseDir = CacheDir(create: false);
        if (baseDir.Length == 0) return "";
        var key = Key(fileName);
        foreach (var ext in ImageExts)
        {
            var path = Path.Combine(baseDir, key + ext);
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            }
            catch (IOException)
            {
                // 与 Python 一致：单个扩展名读失败继续尝试下一个
            }
        }
        return "";
    }

    public string SaveCover(string fileName, byte[] data, string ctype = "")
    {
        if (data.Length == 0 || data.Length > MaxBytes) return "";
        var baseDir = CacheDir();
        if (baseDir.Length == 0) return "";
        var key = Key(fileName);
        var ext = ExtFor(data, ctype);
        var path = Path.Combine(baseDir, key + ext);
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, path, overwrite: true);
            foreach (var old in ImageExts)
            {
                if (old == ext) continue;
                try
                {
                    File.Delete(Path.Combine(baseDir, key + old));
                }
                catch (IOException)
                {
                    // 旧图清理失败不影响主流程
                }
            }
        }
        catch (IOException)
        {
            return "";
        }
        return path;
    }

    public (byte[] Data, string Ctype) FetchCover(string url)
    {
        url = (url ?? "").Trim();
        if (!url.StartsWith("http", StringComparison.Ordinal)) return (Array.Empty<byte>(), "");
        var referer = Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority) + "/"
            : "";
        HttpRequestMessage Build(string userAgent, string cookie)
        {
            var message = new HttpRequestMessage(HttpMethod.Get, url);
            message.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            if (referer.Length > 0) message.Headers.TryAddWithoutValidation("Referer", referer);
            if (cookie.Length > 0) message.Headers.TryAddWithoutValidation("Cookie", cookie);
            return message;
        }
        try
        {
            using var response = Client.Send(Build(UserAgent, ""));
            var activeResponse = response;
            if ((int)response.StatusCode is 401 or 403 && _verify is not null)
            {
                var saved = _verify.GetCookies(url);
                if (saved is not null)
                {
                    var cookie = _verify.CookieHeaderFor(url);
                    using var retry = Client.Send(Build(saved.Value.Ua, cookie));
                    if ((int)retry.StatusCode < 400)
                    {
                        _verify.MarkUsedOk(url);
                        return ReadCover(retry);
                    }
                    if ((int)retry.StatusCode is 401 or 403)
                    {
                        _verify.Remove(url);
                        _verify.AddPending(url, "封面");
                    }
                    return (Array.Empty<byte>(), "");
                }
                _verify.AddPending(url, "封面");
            }
            if (!activeResponse.IsSuccessStatusCode) return (Array.Empty<byte>(), "");
            return ReadCover(activeResponse);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return (Array.Empty<byte>(), "");
        }
    }

    private static (byte[] Data, string Ctype) ReadCover(HttpResponseMessage response)
    {
        var ctype = response.Content.Headers.ContentType?.ToString() ?? "";
        if (ctype.Length > 0 && !ctype.ToLowerInvariant().StartsWith("image", StringComparison.Ordinal))
        {
            return (Array.Empty<byte>(), "");
        }
        using var stream = response.Content.ReadAsStream();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var data = buffer.ToArray();
        if (data.Length == 0 || data.Length > MaxBytes) return (Array.Empty<byte>(), "");
        return (data, ctype);
    }

    public string EnsureCover(string src, string coverUrl = "")
    {
        var name = Path.GetFileName(src);
        var cached = FindCover(name);
        if (cached.Length > 0) return cached;
        var gate = Locks.GetOrAdd(Key(name), _ => new object());
        lock (gate)
        {
            cached = FindCover(name);
            if (cached.Length > 0) return cached;
            var embedded = EpubEmbeddedCover(src);
            if (embedded.Length > 0) return embedded;
            var url = (coverUrl ?? "").Trim();
            if (url.Length == 0) url = ShelfCoverUrl(name);
            if (url.Length > 0)
            {
                var (data, ctype) = FetchCover(url);
                if (data.Length > 0)
                {
                    var saved = SaveCover(name, data, ctype);
                    if (saved.Length > 0) return saved;
                }
            }
            // 最后一级：没有网络封面/EPUB 内嵌封面时本地生成占位封面（纯 TXT 主要靠这里）
            var generated = RenderPlaceholder(name);
            if (generated.Length > 0)
            {
                var saved = SaveCover(name, generated, "image/png");
                if (saved.Length > 0) return saved;
            }
        }
        return "";
    }

    /// <summary>本地生成 300x420 PNG 占位封面：书名首字 + 最多 3 行书名，配色由书名哈希决定。</summary>
    private static byte[] RenderPlaceholder(string fileName)
    {
        try
        {
            var title = TitleOf(fileName);
            if (title.Length == 0) title = Path.GetFileNameWithoutExtension(fileName);
            if (title.Length == 0) title = "Book";
            const int width = 300;
            const int height = 420;
            // FNV-1a 取色相，同一本书每次生成颜色稳定
            uint hash = 2166136261;
            foreach (var ch in title) hash = (hash ^ ch) * 16777619;
            var hue = (float)(hash % 360);
            var top = SKColor.FromHsl(hue, 42, 36);
            var bottom = SKColor.FromHsl((hue + 24) % 360, 46, 22);

            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surface is null) return Array.Empty<byte>();
            var canvas = surface.Canvas;
            using (var bg = new SKPaint { IsAntialias = true })
            {
                bg.Shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0), new SKPoint(width, height), new[] { top, bottom }, SKShaderTileMode.Clamp);
                canvas.DrawRect(0, 0, width, height, bg);
            }
            using (var frame = new SKPaint
                   {
                       IsAntialias = true,
                       Style = SKPaintStyle.Stroke,
                       StrokeWidth = 1.5f,
                       Color = new SKColor(255, 255, 255, 46),
                   })
            {
                canvas.DrawRoundRect(SKRect.Create(12, 12, width - 24, height - 24), 10, 10, frame);
            }

            SKTypeface typeface;
            try
            {
                typeface = SKFontManager.Default.MatchFamily("Microsoft YaHei")
                           ?? SKFontManager.Default.MatchCharacter('中')
                           ?? SKTypeface.Default;
            }
            catch (Exception)
            {
                typeface = SKTypeface.Default;
            }

            using var textPaint = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 238) };
            using var subPaint = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 200) };
            var initial = StringInfo.GetNextTextElement(title).ToUpperInvariant();
            using (var glyph = new SKFont(typeface, 148f))
            {
                glyph.Edging = SKFontEdging.Antialias;
                canvas.DrawText(initial, width / 2f, 206f, SKTextAlign.Center, glyph, textPaint);
            }

            // 底部书名：按像素宽度折行，最多 3 行，超出以 … 截断
            var lines = WrapTitle(title, typeface, 23f, width - 52f, 3);
            using (var titleFont = new SKFont(typeface, 23f))
            {
                titleFont.Edging = SKFontEdging.Antialias;
                var startY = height - 38f - (lines.Count - 1) * 31f;
                for (var i = 0; i < lines.Count; i++)
                {
                    var line = lines[i];
                    canvas.DrawText(line, width / 2f, startY + i * 31f, SKTextAlign.Center, titleFont, subPaint);
                }
            }

            using var image = surface.Snapshot();
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 92);
            return encoded?.ToArray() ?? Array.Empty<byte>();
        }
        catch (Exception)
        {
            return Array.Empty<byte>();
        }
    }

    private static List<string> WrapTitle(string title, SKTypeface typeface, float fontSize, float maxWidth, int maxLines)
    {
        var lines = new List<string>();
        using var font = new SKFont(typeface, fontSize);
        var current = new System.Text.StringBuilder();
        var index = 0;
        while (index < title.Length && lines.Count < maxLines)
        {
            var element = StringInfo.GetNextTextElement(title, index);
            index += element.Length;
            if (current.Length == 0)
            {
                current.Append(element);
                continue;
            }
            var candidate = current + element;
            if (font.MeasureText(candidate) <= maxWidth)
            {
                current.Append(element);
                continue;
            }
            lines.Add(current.ToString());
            current.Clear();
            if (lines.Count == maxLines) break;
            current.Append(element);
        }
        if (lines.Count < maxLines && current.Length > 0) lines.Add(current.ToString());
        if (index < title.Length && lines.Count > 0)
        {
            var last = lines[^1];
            while (last.Length > 1 && font.MeasureText(last + "…") > maxWidth) last = last[..^1];
            lines[^1] = last + "…";
        }
        return lines;
    }

    public byte[] CoverBytesFor(string fileName, string coverUrl = "")
    {
        var cached = FindCover(fileName);
        if (cached.Length > 0)
        {
            try
            {
                return File.ReadAllBytes(cached);
            }
            catch (IOException)
            {
                return Array.Empty<byte>();
            }
        }
        var url = (coverUrl ?? "").Trim();
        if (url.Length == 0) return Array.Empty<byte>();
        var (data, ctype) = FetchCover(url);
        if (data.Length > 0) SaveCover(fileName, data, ctype);
        return data;
    }

    private string ShelfCoverUrl(string fileName)
    {
        var title = TitleOf(fileName);
        try
        {
            foreach (var node in JsonFiles.ReadArray(Path.Combine(_paths.DataDir, "bookshelf.json")))
            {
                if (node is not JsonObject entry) continue;
                if (JsonUtil.Str(entry["title"]).Trim() == title) return JsonUtil.Str(entry["cover"]).Trim();
            }
        }
        catch (IOException)
        {
            // 与 Python 一致：书架不可读时视为无封面
        }
        return "";
    }

    private static string TitleOf(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return Regex.Replace(stem, @"\[[^\]]*\]$", "").Trim();
    }

    private static string ExtFor(byte[] data, string ctype)
    {
        if (data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ".png";
        if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P') return ".webp";
        if (data.Length >= 6 && (Encoding.ASCII.GetString(data, 0, 6) == "GIF87a" ||
                                 Encoding.ASCII.GetString(data, 0, 6) == "GIF89a")) return ".gif";
        if (data.Length >= 2 && data[0] == 'B' && data[1] == 'M') return ".bmp";
        var header = (ctype ?? "").Split(';')[0].Trim().ToLowerInvariant();
        return header switch
        {
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "image/bmp" => ".bmp",
            _ => ".jpg",
        };
    }
}