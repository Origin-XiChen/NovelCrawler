using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Opds;

/// <summary>
/// OPDS 站点队列：一个主源 + 若干子源（镜像/备用入口）。
///
/// 抓目录/搜索时按队列依次尝试，成功的站点记为 active，下次优先用它。
/// 队列配置存在数据目录的 opds_sources.json，手机与电脑共用同一份。
/// </summary>
public sealed class OpdsSourcesStore
{
    /// <summary>内置备用站点：带 /zh_CN 的是标准入口，根入口在同站故障时可兜底。</summary>
    public static readonly string[] DefaultBases =
    {
        "https://opds.wol.moe/zh_CN",
        "https://opds.wol.moe",
    };

    public static readonly string DefaultBase = DefaultBases[0];
    public const int MaxSources = 12;

    private readonly string _path;
    private readonly object _gate = new();
    private List<string> _bases = DefaultBases.ToList();
    private string _active = DefaultBase;

    public OpdsSourcesStore(BackendPaths paths)
    {
        _path = Path.Combine(paths.DataDir, "opds_sources.json");
        Load();
    }

    public string Active
    {
        get
        {
            lock (_gate) return _active;
        }
    }

    public List<string> Bases
    {
        get
        {
            lock (_gate) return _bases.ToList();
        }
    }

    /// <summary>当前可用站点排最前，其余按用户配置顺序。</summary>
    public List<string> Ordered()
    {
        lock (_gate)
        {
            var list = new List<string>();
            if (_bases.Contains(_active)) list.Add(_active);
            foreach (var item in _bases)
            {
                if (item != _active) list.Add(item);
            }
            if (list.Count == 0) list.AddRange(DefaultBases);
            return list;
        }
    }

    public void SetActive(string baseUrl)
    {
        var normalized = Normalize(baseUrl);
        lock (_gate)
        {
            if (normalized.Length == 0 || _active == normalized) return;
            if (!_bases.Contains(normalized)) return;
            _active = normalized;
            SaveLocked();
        }
    }

    /// <summary>保存队列；active 不在队列里时取第一个。</summary>
    public void Save(IEnumerable<string> bases, string? active)
    {
        var clean = bases
            .Select(Normalize)
            .Where(item => item.Length > 0 && Uri.TryCreate(item, UriKind.Absolute, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxSources)
            .ToList();
        if (clean.Count == 0) clean.AddRange(DefaultBases);
        lock (_gate)
        {
            _bases = clean;
            var preferred = Normalize(active ?? "");
            _active = preferred.Length > 0 && clean.Contains(preferred) ? preferred : clean[0];
            SaveLocked();
        }
    }

    public JsonObject Snapshot()
    {
        lock (_gate)
        {
            return new JsonObject
            {
                ["active"] = _active,
                ["bases"] = new JsonArray(_bases.Select(item => (JsonNode?)item).ToArray()),
                ["default"] = DefaultBase,
            };
        }
    }

    private static string Normalize(string url) =>
        (url ?? "").Trim().TrimEnd('/');

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            if (JsonNode.Parse(File.ReadAllText(_path, Encoding.UTF8)) is not JsonObject data) return;
            var bases = new List<string>();
            if (data["bases"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    var value = Normalize(node?.GetValue<string>() ?? "");
                    if (value.Length > 0 && Uri.TryCreate(value, UriKind.Absolute, out _)) bases.Add(value);
                }
            }
            if (bases.Count == 0) return;
            var active = Normalize(data["active"]?.GetValue<string>() ?? "");
            lock (_gate)
            {
                _bases = bases.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxSources).ToList();
                _active = _bases.Contains(active) ? active : _bases[0];
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException
                                       or InvalidOperationException or FormatException)
        {
            // 配置损坏就用默认源，不影响启动
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var payload = new JsonObject
            {
                ["active"] = _active,
                ["bases"] = new JsonArray(_bases.Select(item => (JsonNode?)item).ToArray()),
            };
            File.WriteAllText(_path, payload.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 写不了配置只影响下次启动，不影响本次会话
        }
    }
}
