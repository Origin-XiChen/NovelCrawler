using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Download;

/// <summary>下载目录解析与已下载文件定位，对齐 config.get_out_dir / gui_server._resolve_book_file。</summary>
public sealed class BookFiles
{
    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;

    public BookFiles(BackendPaths paths, ConfigStore config)
    {
        _paths = paths;
        _config = config;
    }

    public string GetOutDir()
    {
        var settings = _config.LoadSettings();
        return ResolveOutDir(JsonUtil.Str(settings["out_dir"]));
    }

    public string ResolveOutDir(string configured)
    {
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

    public string? ResolveBookFile(string fname)
    {
        if (string.IsNullOrEmpty(fname) || fname.Contains("..") || fname.Contains('/') || fname.Contains('\\'))
        {
            return null;
        }
        var roots = new List<string> { Path.GetFullPath(GetOutDir()) };
        var legacy = Path.GetFullPath(Path.Combine(_paths.DataDir, "downloads"));
        if (legacy != roots[0]) roots.Add(legacy);
        foreach (var root in roots)
        {
            var full = Path.GetFullPath(Path.Combine(root, fname));
            if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(full))
            {
                return full;
            }
        }
        return null;
    }
}