using System.Text.Json;

namespace NovelCrawler.Host;

internal static class HostPaths
{
    public static string FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "static", "app", "index.html")) &&
                    File.Exists(Path.Combine(directory.FullName, "package.json")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }

        return Directory.GetCurrentDirectory();
    }

    public static bool IsInstalledLayout()
    {
        return File.Exists(Path.Combine(AppContext.BaseDirectory, "web", "app", "index.html"));
    }

    public static string ReadVersion(string repoRoot)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "package.json")));
            if (document.RootElement.TryGetProperty("version", out var version) &&
                version.GetString() is { Length: > 0 } value)
            {
                return value;
            }
        }
        catch
        {
        }

        var informational = typeof(HostPaths).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational.Split('+')[0];
        }

        return "0.0.0";
    }

    /// <summary>返回 static 根目录（含 app/、mobile-app/ 与经典页面）。</summary>
    public static string ResolveWebRoot(string repoRoot, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = Path.GetFullPath(configured);
            if (Directory.Exists(Path.Combine(path, "app")) &&
                File.Exists(Path.Combine(path, "app", "index.html")))
            {
                return path;
            }

            // 兼容把 static/app 直接传给 --web-root 的旧用法。
            if (File.Exists(Path.Combine(path, "index.html")) &&
                Directory.Exists(Path.Combine(path, "assets")))
            {
                return Directory.GetParent(path)?.FullName ?? path;
            }

            return path;
        }

        var besideExe = Path.Combine(AppContext.BaseDirectory, "web");
        if (File.Exists(Path.Combine(besideExe, "app", "index.html")))
        {
            return besideExe;
        }

        return Path.Combine(repoRoot, "static");
    }

    public static string ResolveIconRoot(string repoRoot)
    {
        var besideExe = Path.Combine(AppContext.BaseDirectory, "icon");
        return Directory.Exists(besideExe) ? besideExe : Path.Combine(repoRoot, "icon");
    }
}
