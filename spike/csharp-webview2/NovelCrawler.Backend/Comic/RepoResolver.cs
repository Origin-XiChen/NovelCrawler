using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Comic;

/// <summary>GitHub 仓库地址 → 书源 JSON 直链，对齐 novel/source_registry.resolve_repo_file。</summary>
public static class RepoResolver
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36";

    private static readonly string[] RepoFileCandidates =
    {
        "sources/legado/main/full.json",
        "sources/legado/full.json",
        "shuyuan.json",
        "full.json",
        "sources/shuyuan.json",
        "legado/bookSource.json",
        "bookSource.json",
    };

    private static readonly string[] RankKeywords =
    {
        "legado/main/full", "full.json", "shuyuan", "booksource", "legado/", "sources/",
    };

    private static readonly Regex GitHubRepo = new(@"https?://(?:www\.)?github\.com/[^/]+/[^/]+");
    private static readonly Regex GitHubOwnerRepo = new(@"https?://(?:www\.)?github\.com/([^/]+)/([^/#?]+)");

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    });
    private static readonly object InitGate = new();
    private static bool _initialized;

    public static string Resolve(string url, string hint = "")
    {
        EnsureClient();
        var text = url.Trim();
        if (text.Contains("/blob/", StringComparison.Ordinal))
        {
            return text.Replace("github.com", "raw.githubusercontent.com", StringComparison.Ordinal)
                .Replace("/blob/", "/", StringComparison.Ordinal);
        }
        if (!GitHubRepo.IsMatch(text)) return text;
        if (text.EndsWith(".json", StringComparison.Ordinal)) return text;
        var match = GitHubOwnerRepo.Match(text);
        if (!match.Success) return text;
        var owner = match.Groups[1].Value;
        var repo = match.Groups[2].Value;

        if (!string.IsNullOrEmpty(hint))
        {
            foreach (var branch in new[] { "master", "main" })
            {
                var candidate = $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{branch}/{hint}";
                if (Probe(candidate)) return candidate;
            }
        }

        try
        {
            var repoInfo = GetJson($"https://api.github.com/repos/{owner}/{repo}", 15);
            var branch = "master";
            if (repoInfo is JsonElement root && root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("default_branch", out var branchNode) &&
                branchNode.ValueKind == JsonValueKind.String)
            {
                var value = branchNode.GetString();
                if (!string.IsNullOrEmpty(value)) branch = value;
            }
            var tree = GetJson($"https://api.github.com/repos/{owner}/{repo}/git/trees/{branch}?recursive=1", 20);
            if (tree is JsonElement treeRoot && treeRoot.ValueKind == JsonValueKind.Object &&
                treeRoot.TryGetProperty("tree", out var treeArray) && treeArray.ValueKind == JsonValueKind.Array)
            {
                var blobs = new List<(string Path, int Rank)>();
                foreach (var item in treeArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (item.TryGetProperty("type", out var type) && type.GetString() != "blob") continue;
                    if (!item.TryGetProperty("path", out var pathNode) || pathNode.GetString() is not { } path)
                    {
                        continue;
                    }
                    if (!path.ToLowerInvariant().EndsWith(".json", StringComparison.Ordinal)) continue;
                    blobs.Add((path, Rank(path)));
                }
                if (blobs.Count > 0)
                {
                    var ordered = blobs.OrderBy(item => item.Rank).ToList();
                    var take = hint.Length > 0 ? 6 : 3;
                    foreach (var (path, _) in ordered.Take(take))
                    {
                        var candidate = $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{branch}/{path}";
                        if (Probe(candidate)) return candidate;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or JsonException or InvalidOperationException)
        {
        }

        var files = hint.Length > 0 ? new[] { hint } : RepoFileCandidates;
        foreach (var branch in new[] { "master", "main" })
        {
            foreach (var file in files)
            {
                if (file.Length == 0) continue;
                var candidate = $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{branch}/{file}";
                if (Probe(candidate)) return candidate;
            }
        }
        throw new ArgumentException("仓库中未找到书源 JSON,可填写文件路径或直链");
    }

    private static void EnsureClient()
    {
        lock (InitGate)
        {
            if (_initialized) return;
            Client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            Client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
            _initialized = true;
        }
    }

    private static int Rank(string path)
    {
        var low = path.ToLowerInvariant();
        for (var i = 0; i < RankKeywords.Length; i++)
        {
            if (low.Contains(RankKeywords[i], StringComparison.Ordinal)) return i;
        }
        return 9;
    }

    private static bool Probe(string url)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using (var response = Client.Send(head, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
            {
                if ((int)response.StatusCode == 200) return true;
            }
            using var get = new HttpRequestMessage(HttpMethod.Get, url);
            using var streamed = Client.Send(get, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return (int)streamed.StatusCode == 200;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return false;
        }
    }

    private static JsonElement? GetJson(string url, int timeoutSeconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = Client.Send(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
        if (!response.IsSuccessStatusCode) return null;
        var text = response.Content.ReadAsStringAsync(timeout.Token).GetAwaiter().GetResult();
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}