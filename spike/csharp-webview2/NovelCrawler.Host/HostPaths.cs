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
                if (File.Exists(Path.Combine(directory.FullName, "gui_server.py")) &&
                    Directory.Exists(Path.Combine(directory.FullName, "static")))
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
        return File.Exists(Path.Combine(AppContext.BaseDirectory, "web", "index.html"));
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

    public static string ResolveWebRoot(string repoRoot, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = Path.GetFullPath(configured);
            if (File.Exists(Path.Combine(path, "gui_server.py")))
            {
                return Path.Combine(path, "static", "app");
            }

            if (Directory.Exists(Path.Combine(path, "static", "app")) &&
                !File.Exists(Path.Combine(path, "index.html")))
            {
                return Path.Combine(path, "static", "app");
            }

            return path;
        }

        var besideExe = Path.Combine(AppContext.BaseDirectory, "web");
        if (File.Exists(Path.Combine(besideExe, "index.html")))
        {
            return besideExe;
        }

        return Path.Combine(repoRoot, "static", "app");
    }
}
