using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend;

public sealed class ShelfStore
{
    private static readonly object Gate = new();
    private static readonly Regex Illegal = new(@"[\\/:*?""<>|\r\n\t]+", RegexOptions.Compiled);
    private static readonly Regex ChapterMark = new(@"^【章节】第(\d+|[一二三四五六七八九十百千零两]+)章$", RegexOptions.Compiled);
    private static readonly Regex HeadMark = new(@"^==\s*(.+?)\s*==$", RegexOptions.Compiled);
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

    public (int Chapters, string File, bool Epub) LocalFile(string title)
    {
        var outDir = ResolveOutDir();
        var roots = new List<string> { outDir };
        var legacy = Path.Combine(_paths.DataDir, "downloads");
        if (!string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(outDir), StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(legacy))
        {
            roots.Add(legacy);
        }

        var prefix = SafeFilename(title) + "[";
        foreach (var root in roots)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root).OrderBy(name => name, StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(file);
                    if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
                    {
                        var isEpub = name.EndsWith(".epub", StringComparison.OrdinalIgnoreCase);
                        return (CountChapters(file, isEpub), name, isEpub);
                    }
                }
            }
            catch
            {
            }
        }
        return (0, "", false);
    }

    public static string SafeFilename(string name)
    {
        var cleaned = Illegal.Replace(name, "_").Trim(' ', '.');
        return string.IsNullOrEmpty(cleaned) ? "novel" : cleaned;
    }

    private static int CountChapters(string path, bool epub)
    {
        try
        {
            return epub ? CountEpubChapters(path) : CountTxtChapters(path);
        }
        catch
        {
            return 0;
        }
    }

    private static int CountTxtChapters(string path)
    {
        var count = 0;
        var hasText = false;
        using (var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true))
        {
            while (reader.ReadLine() is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line)) hasText = true;
                if (ChapterMark.IsMatch(line.Trim())) count++;
            }
        }
        return count > 0 ? count : hasText ? 1 : 0;
    }

    private static int CountEpubChapters(string path)
    {
        using var archive = ZipFile.OpenRead(path);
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