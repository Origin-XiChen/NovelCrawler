using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NovelCrawler.Backend.Download;

/// <summary>同名同源的不同链接共用默认文件名，只有冲突的一方追加稳定的链接摘要。</summary>
internal sealed class DownloadTarget : IDisposable
{
    private const string CommentPrefix = "NovelCrawler:";
    private static readonly Dictionary<string, string> Writers = new(StringComparer.OrdinalIgnoreCase);

    public string FilePath { get; }
    public string Key { get; }

    public static string KeyFor(string url) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16];

    public static string Alternate(string stem, string key, string extension) => $"{stem}[{key}]{extension}";

    public DownloadTarget(string dir, string title, string source, string url, bool epub)
    {
        Key = KeyFor(url);
        var stem = $"{Downloader.SafeFileName(title)}[{Downloader.SafeFileName(source)}]";
        var extension = epub ? ".epub" : ".txt";
        var preferred = Path.GetFullPath(Path.Combine(dir, stem + extension));
        var alternate = Path.GetFullPath(Path.Combine(dir, Alternate(stem, Key, extension)));
        // 还没有首章/断点时，先在进程内占住路径，避免两个任务同时选到默认名。
        lock (Writers)
        {
            var path = preferred;
            if (File.Exists(alternate) || (epub && File.Exists(alternate + ".partial.json")) ||
                (Writers.TryGetValue(preferred, out var writer) && writer != Key) ||
                !Matches(preferred, epub, Key))
            {
                path = alternate;
                if (!Matches(path, epub, Key))
                    throw new DownloadFailureException("同名文件属于其他书籍，请检查下载目录");
            }
            if (!Writers.TryAdd(path, Key))
                throw new DownloadFailureException("已有任务在写入此文件，请稍后重试");
            FilePath = path;
        }
    }

    public void Dispose()
    {
        lock (Writers) Writers.Remove(FilePath);
    }

    public static string EpubComment(string key) => CommentPrefix + key;

    public static bool MatchesEpub(ZipArchive zip, string key) =>
        !zip.Comment.StartsWith(CommentPrefix, StringComparison.Ordinal) || zip.Comment == EpubComment(key);

    public static bool MatchesTxt(string? line, string key)
    {
        if (line is null || !line.StartsWith("来源: ", StringComparison.Ordinal)) return true;
        var pos = line.LastIndexOf(" | ", StringComparison.Ordinal);
        return pos < 0 || KeyFor(line[(pos + 3)..]) == key;
    }

    private static bool Matches(string path, bool epub, string key)
    {
        try
        {
            if (File.Exists(path))
            {
                if (!epub)
                {
                    using var reader = File.OpenText(path);
                    reader.ReadLine();
                    return MatchesTxt(reader.ReadLine(), key);
                }
                using var zip = ZipFile.OpenRead(path);
                if (!MatchesEpub(zip, key)) return false;
            }
            if (epub && File.Exists(path + ".partial.json"))
            {
                // 新断点的第一个属性固定为 bookKey，只在正式恢复时读取整本正文。
                using var stream = File.OpenRead(path + ".partial.json");
                Span<byte> buffer = stackalloc byte[128];
                var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                var reader = new Utf8JsonReader(buffer[..length], isFinalBlock: false, state: default);
                if (reader.Read() && reader.TokenType == JsonTokenType.StartArray &&
                    reader.Read() && reader.TokenType == JsonTokenType.StartObject &&
                    reader.Read() && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("bookKey"u8))
                    return reader.Read() && reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(key);
            }
            // 旧版 EPUB 无链接标识，继续沿用来源和章节校验。
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            throw new DownloadFailureException($"无法核对已有文件，原件未改动：{ex.Message}");
        }
    }
}
