namespace NovelCrawler.Backend.Sources;

/// <summary>
/// 近期搜索失败缓存（对应 gui_server.Handler._src_fail_cache）：
/// 30 分钟窗口内失败 ≥3 次的源可被「一键清理」停用。
/// </summary>
public static class SourceFailureCache
{
    public const double FailWindow = 1800;
    public const int FailMax = 3;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, List<double>> Cache = new(StringComparer.Ordinal);

    public static void Record(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (Gate)
        {
            if (!Cache.TryGetValue(name, out var list))
            {
                list = new List<double>();
                Cache[name] = list;
            }
            list.Add(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        }
    }

    /// <summary>清理过期时间戳，返回窗口内失败次数达到阈值的源名。</summary>
    public static List<string> OverThreshold()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var bad = new List<string>();
        lock (Gate)
        {
            foreach (var (name, stamps) in Cache.ToList())
            {
                var keep = stamps.Where(t => now - t < FailWindow).ToList();
                Cache[name] = keep;
                if (keep.Count >= FailMax) bad.Add(name);
            }
        }
        return bad;
    }
}
