using System.Net;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend;

/// <summary>书源体检：并发探测启用源，失效源自动停用（对齐 gui_server 的 _health_state）。</summary>
public sealed class SourceHealth
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
        "AppleWebKit/537.36 (KHTML, like Gecko) " +
        "Chrome/120.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
                                 DecompressionMethods.Brotli,
    })
    {
        Timeout = TimeSpan.FromSeconds(6),
    };

    private readonly object _gate = new();
    private readonly ConfigStore _config;
    private JsonObject _state = new()
    {
        ["running"] = false,
        ["dead"] = new JsonArray(),
        ["total"] = 0,
    };

    public SourceHealth(ConfigStore config)
    {
        _config = config;
    }

    public JsonObject Status()
    {
        lock (_gate) return (JsonObject)_state.DeepClone();
    }

    public bool Running
    {
        get
        {
            lock (_gate) return JsonUtil.Truthy(_state["running"]);
        }
    }

    /// <summary>启动体检；已有体检在跑时返回 false。</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (JsonUtil.Truthy(_state["running"])) return false;
            _state = new JsonObject
            {
                ["running"] = true,
                ["dead"] = new JsonArray(),
                ["total"] = 0,
                ["error"] = "",
            };
        }
        _ = Task.Run(Run);
        return true;
    }

    private static bool Probe(JsonObject source)
    {
        var baseUrl = JsonUtil.Str(source["base"]).TrimEnd('/');
        if (baseUrl.Length == 0) return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var response = Client.Send(request, HttpCompletionOption.ResponseHeadersRead);
            return (int)response.StatusCode < 500;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void Run()
    {
        try
        {
            var sources = _config.AllSources()
                .OfType<JsonObject>()
                .Where(source => JsonUtil.Truthy(source["enabled"]))
                .ToList();
            var total = sources.Count;
            lock (_gate) _state["total"] = total;

            var dead = new List<string>();
            var deadGate = new object();
            Parallel.ForEach(sources, new ParallelOptions { MaxDegreeOfParallelism = 8 }, source =>
            {
                if (Probe(source)) return;
                lock (deadGate) dead.Add(JsonUtil.Str(source["name"]));
            });

            var stopped = new JsonArray();
            foreach (var name in dead)
            {
                var source = _config.AllSources()
                    .OfType<JsonObject>()
                    .FirstOrDefault(item => JsonUtil.Str(item["name"]) == name);
                if (source is null || !JsonUtil.Truthy(source["enabled"])) continue;
                if (JsonUtil.Truthy(source["custom"]))
                {
                    _config.UpdateCustomSource(name, new JsonObject { ["enabled"] = false });
                }
                else
                {
                    _config.SetSourceState(name, false);
                }
                stopped.Add(name);
            }
            lock (_gate)
            {
                _state["running"] = false;
                _state["dead"] = stopped;
                _state["total"] = total;
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _state["running"] = false;
                _state["error"] = ex.Message;
            }
        }
    }
}