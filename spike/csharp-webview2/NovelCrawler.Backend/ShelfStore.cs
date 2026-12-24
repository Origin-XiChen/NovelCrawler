using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovelCrawler.Backend.Download;

namespace NovelCrawler.Backend;

public sealed class ShelfStore
{
    private static readonly object Gate = new();
    private static readonly Regex Illegal = new(@"[\\/:*?""<>|\r\n\t]+", RegexOptions.Compiled);
    private static readonly Regex ChapterMark = new(@"^【章节】第(\d+|[一二三四五六七八九十百千零两]+)章$", RegexOptions.Compiled);
    private readonly BackendPaths _paths;

    public ShelfStore(BackendPaths paths) => _paths = paths;

    public JsonArray Load()
    {
        lock (Gate)
        {
            var shelf = JsonFiles.ReadArray(_paths.ShelfPath);
            return new JsonArray(shelf
                .Select(node => node?.DeepClone())
                .OrderByDescending(node => JsonUtil.Double(node is JsonObject o ? o["added"] : null))
                .ToArray());
        }
    }

    public JsonArray Backup() => Load();

    public JsonObject Add(string title, string url, string source, string cover)
    {
        if (cover.StartsWith("//", StringComparison.Ordinal)) cover = "https:" + cover;
        lock (Gate)
        {
            var shelf = JsonFiles.ReadArray(_paths.ShelfPath);
            foreach (var node in shelf)
            {
                if (node is JsonObject existing && JsonUtil.Str(existing["url"]) == url)
                {
                    return (JsonObject)existing.DeepClone();
                }
            }
            var entry = new JsonObject
            {
                ["title"] = title,
                ["url"] = url,
                ["source"] = source,
                ["cover"] = cover,
                ["added"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                ["checked_chapters"] = 0,
                ["have"] = 0,
            };
            shelf.Add(entry);
            JsonFiles.Write(_paths.ShelfPath, shelf);
            return (JsonObject)entry.DeepClone();
        }
    }

    public JsonObject? Update(string url, JsonObject fields)
    {
        lock (Gate)
        {
            var shelf = JsonFiles.ReadArray(_paths.ShelfPath);
            foreach (var node in shelf)
            {
                if (node is not JsonObject entry || JsonUtil.Str(entry["url"]) != url) continue;
                foreach (var (key, value) in fields)
                {
                    entry[key] = value?.DeepClone();
                }
                JsonFiles.Write(_paths.ShelfPath, shelf);
                return (JsonObject)entry.DeepClone();
            }
            return null;
        }
    }

    public (int Added, int Total) Merge(JsonArray incoming)
    {
        lock (Gate)
        {
            var shelf = JsonFiles.ReadArray(_paths.ShelfPath);
            var urls = shelf.OfType<JsonObject>()
                .Select(entry => JsonUtil.Str(entry["url"]))
                .ToHashSet(StringComparer.Ordinal);
            var added = 0;
            foreach (var node in incoming)
            {
                if (node is not JsonObject source) continue;
                var url = JsonUtil.Str(source["url"]);
                if (string.IsNullOrEmpty(url) || urls.Contains(url)) continue;
                var entry = (JsonObject)source.DeepClone();
                if (!entry.ContainsKey("added"))
                {
                    entry["added"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                }
                shelf.Add(entry);
                urls.Add(url);
                added++;
            }
            if (added > 0) JsonFiles.Write(_paths.ShelfPath, shelf);
            return (added, shelf.Count);
        }
    }

    public bool Remove(string url)
    {
        lock (Gate)
        {
            var shelf = JsonFiles.ReadArray(_paths.ShelfPath);
            var rest = new JsonArray();
            var removed = false;
            foreach (var node in shelf)
            {
                if (node is JsonObject entry && JsonUtil.Str(entry["url"]) == url)
                {
                    removed = true;
                    continue;
                }
                rest.Add(node?.DeepClone());
            }
            if (!removed) return false;
            JsonFiles.Write(_paths.ShelfPath, rest);
            return true;
        }
    }

    public string ResolveOutDir()
    {
        var settings = new ConfigStore(_paths).LoadSettings();
        var configured = JsonUtil.Str(settings["out_dir"]);
        if (string.IsNullOrEmpty(configured) || configured == "downloads")
        {
            Directory.CreateDirectory(_paths.NovelOutDir);
            return _paths.NovelOutDir;
        }
        var path = Path.IsPathRooted(configured)
            ? Path.GetFullPath(configured)
            : Path.GetFullPath(Path.Combine(_paths.DataDir, configured));
        Directory.CreateDirectory(path);
        return path;
    }

    public Dictionary<string, string> LocalFiles()
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roots = new[] { ResolveOutDir(), _paths.DefaultOut };
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root))
                {
                    if (file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                        file.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
                        index.TryAdd(Path.GetFileName(file), file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return index;
    }

    public (int Chapters, string File, bool Epub) LocalFile(JsonObject entry, Dictionary<string, string>? index = null)
    {
        index ??= LocalFiles();
        var url = JsonUtil.Str(entry["url"]);
        var title = SafeFilename(JsonUtil.Str(entry["title"]));
        var source = JsonUtil.Str(entry["source"]);
        var key = url.Length > 0 && !url.StartsWith("file:", StringComparison.Ordinal) && source != "OPDS"
            ? DownloadTarget.KeyFor(url) : null;
        IEnumerable<string> Candidates()
        {
            if (url.StartsWith("file:", StringComparison.Ordinal))
            {
                yield return url[5..];
                yield break;
            }
            if (source == "OPDS")
            {
                yield return JsonUtil.Str(entry["dl_file"]);
                yield return title + ".epub";
                yield return title + "[wenku8本地].epub";
            }
            if (source.Length > 0)
            {
                var stem = $"{title}[{SafeFilename(source)}]";
                var txt = JsonUtil.Str(entry["dl_format"]) == "txt";
                foreach (var ext in txt ? new[] { ".txt", ".epub" } : new[] { ".epub", ".txt" })
                {
                    if (key is not null) yield return DownloadTarget.Alternate(stem, key, ext);
                    yield return stem + ext;
                }
                yield break;
            }
            // 旧收藏缺少来源时，只在归属唯一的情况下沿用按标题匹配。
            var matches = index.Keys.Where(name => name.StartsWith(title + "[", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (matches.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                yield return matches[0];
        }
        foreach (var candidate in Candidates())
        {
            if (!index.TryGetValue(candidate, out var path)) continue;
            var epub = path.EndsWith(".epub", StringComparison.OrdinalIgnoreCase);
            var count = CountChapters(path, epub, key);
            if (count.HasValue) return (count.Value, Path.GetFileName(path), epub);
        }
        return (0, "", false);
    }

    public static string SafeFilename(string name)
    {
        var cleaned = Illegal.Replace(name, "_").Trim(' ', '.');
        return string.IsNullOrEmpty(cleaned) ? "novel" : cleaned;
    }

    // 读取目录时一并校验归属；null 表示这是另一本书，继续尝试下一个候选文件。
    private static int? CountChapters(string path, bool epub, string? key)
    {
        try
        {
            return epub ? CountEpubChapters(path, key) : CountTxtChapters(path, key);
        }
        catch
        {
            return 0;
        }
    }

    private static int? CountTxtChapters(string path, string? key)
    {
        var count = 0;
        var lineNumber = 0;
        var hasText = false;
        using (var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true))
        {
            while (reader.ReadLine() is { } line)
            {
                if (++lineNumber == 2 && key is not null && !DownloadTarget.MatchesTxt(line, key)) return null;
                if (!string.IsNullOrWhiteSpace(line)) hasText = true;
                if (ChapterMark.IsMatch(line.Trim())) count++;
            }
        }
        return count > 0 ? count : hasText && !File.Exists(path + ".chapters.json") ? 1 : 0;
    }

    private static int? CountEpubChapters(string path, string? key)
    {
        using var archive = ZipFile.OpenRead(path);
        if (key is not null && !DownloadTarget.MatchesEpub(archive, key)) return null;
        var container = archive.GetEntry("META-INF/container.xml");
        if (container is null) return 0;
        using var containerStream = container.Open();
        var containerDoc = System.Xml.Linq.XDocument.Load(containerStream);
        var rootfile = containerDoc.Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "rootfile");
        var opfPath = rootfile?.Attribute("full-path")?.Value;
        if (string.IsNullOrWhiteSpace(opfPath)) return 0;
        var opfEntry = archive.GetEntry(opfPath);
        if (opfEntry is null) return 0;
        using var opfStream = opfEntry.Open();
        var opf = System.Xml.Linq.XDocument.Load(opfStream);
        var manifest = opf.Descendants()
            .Where(element => element.Name.LocalName == "item")
            .Where(element => element.Attribute("id") is not null)
            .ToDictionary(
                element => element.Attribute("id")!.Value,
                element => element.Attribute("href")?.Value ?? "");
        var baseDir = Path.GetDirectoryName(opfPath)?.Replace('\\', '/') ?? "";
        var count = 0;
        foreach (var itemref in opf.Descendants().Where(element => element.Name.LocalName == "itemref"))
        {
            var idref = itemref.Attribute("idref")?.Value;
            if (idref is null || !manifest.TryGetValue(idref, out var href) || string.IsNullOrEmpty(href)) continue;
            var full = string.IsNullOrEmpty(baseDir) ? href : baseDir + "/" + href;
            full = full.Replace("\\", "/");
            if (archive.GetEntry(full) is not null) count++;
        }
        return count;
    }
}
