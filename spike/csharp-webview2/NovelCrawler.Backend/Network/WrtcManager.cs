using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIPSorcery.Net;

namespace NovelCrawler.Backend.Network;

/// <summary>WebRTC 扫码直连：每会话独立 PeerConnection，DataChannel 上转发本机 HTTP 请求。</summary>
public sealed class WrtcManager : IDisposable
{
    public static readonly string[] StunServers =
    {
        "stun:stun.l.google.com:19302",
        "stun:stun1.l.google.com:19302",
        "stun:stun.miwifi.com:3478",
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex FileNameRe =
        new("filename\\*?=(?:UTF-8''|\"?)([^\";]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient BridgeClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly SemaphoreSlim BridgeSlots = new(8, 8);

    private static readonly object EventGate = new();
    private static readonly Queue<string> Events = new();

    private readonly ConfigStore _config;
    private readonly object _gate = new();
    private readonly Dictionary<string, WrtcSession> _sessions = new(StringComparer.Ordinal);
    private int _targetPort;
    private Thread? _cleaner;
    private bool _disposed;

    public WrtcManager(ConfigStore config)
    {
        _config = config;
    }

    public static bool Available => true;

    public static void Note(string line)
    {
        var text = $"[{DateTime.Now:HH:mm:ss}] {line}";
        lock (EventGate)
        {
            Events.Enqueue(text);
            while (Events.Count > 200) Events.Dequeue();
        }
    }

    public static JsonObject PhoneIceHints(ConfigStore config)
    {
        var hints = new JsonObject
        {
            ["stun"] = new JsonArray(StunServers.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
        };
        try
        {
            var settings = config.LoadSettings();
            var turnUrl = JsonUtil.Str(settings["webrtc_turn_url"]).Trim();
            if (turnUrl.Length > 0)
            {
                var urls = new JsonArray();
                foreach (var part in turnUrl.Split(','))
                {
                    var value = part.Trim();
                    if (value.Length > 0) urls.Add(value);
                }
                hints["turn"] = new JsonObject
                {
                    ["urls"] = urls,
                    ["user"] = JsonUtil.Str(settings["webrtc_turn_user"]).Trim(),
                    ["pass"] = JsonUtil.Str(settings["webrtc_turn_pass"]).Trim(),
                };
            }
        }
        catch (Exception)
        {
            // 设置读失败只影响 TURN，STUN 仍可下发
        }
        return hints;
    }

    public static string EncodePhoneHints(JsonObject hints) =>
        Base64Url(Encoding.UTF8.GetBytes(hints.ToJsonString()));

    public static string EncodeSdp(string sdp)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(sdp);
            zlib.Write(bytes, 0, bytes.Length);
        }
        return Base64Url(output.ToArray());
    }

    public static string? DecodeSdp(string b64)
    {
        try
        {
            using var input = new MemoryStream(FromBase64Url(b64));
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return Encoding.UTF8.GetString(output.ToArray());
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string text)
    {
        var value = text.Replace('-', '+').Replace('_', '/');
        switch (value.Length % 4)
        {
            case 2:
                value += "==";
                break;
            case 3:
                value += "=";
                break;
        }
        return Convert.FromBase64String(value);
    }

    public void SetPort(int port)
    {
        lock (_gate)
        {
            _targetPort = port;
            if (_cleaner is null)
            {
                _cleaner = new Thread(CleanLoop)
                {
                    IsBackground = true,
                    Name = "wrtc-cleaner",
                };
                _cleaner.Start();
            }
        }
    }

    public JsonObject CreateOffer()
    {
        if (!Available)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "未安装 aiortc(WebRTC 库)。请在程序目录执行: pip install aiortc",
            };
        }
        int port;
        lock (_gate) port = _targetPort;
        if (port <= 0)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "服务端口未初始化" };
        }
        Cleanup();
        DropWaiting();
        var session = new WrtcSession(this, port);
        try
        {
            var offerB64 = session.CreateOffer();
            lock (_gate) _sessions[session.Sid] = session;
            var offer = "novelist-wrtc://v1/" + offerB64;
            return new JsonObject
            {
                ["ok"] = true,
                ["session"] = session.Sid,
                ["offer"] = offer,
                ["qr_text"] = offer,
            };
        }
        catch (Exception ex)
        {
            session.Stop();
            return new JsonObject { ["ok"] = false, ["error"] = $"创建连接失败: {ex.Message}" };
        }
    }

    public JsonObject SubmitAnswer(string session, string answerB64)
    {
        var target = GetSession(session);
        if (target is null)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "会话不存在或已过期,请重新生成" };
        }
        if (target.Connected)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "该会话已连接,无需重复提交应答码" };
        }
        if (answerB64.Contains("://")) answerB64 = answerB64[(answerB64.LastIndexOf('/') + 1)..];
        if (target.SubmitAnswer(answerB64)) return new JsonObject { ["ok"] = true };
        return new JsonObject { ["ok"] = false, ["error"] = target.Error.Length > 0 ? target.Error : "提交失败" };
    }

    public JsonObject Status()
    {
        CleanupAsync();
        var items = new JsonArray();
        var connected = 0;
        var now = NowSeconds();
        lock (_gate)
        {
            foreach (var session in _sessions.Values)
            {
                if (session.Connected) connected++;
                items.Add(new JsonObject
                {
                    ["session"] = session.Sid,
                    ["connected"] = session.Connected,
                    ["answer_ok"] = session.AnswerOk,
                    ["age"] = Math.Round(now - session.CreatedAt, 1, MidpointRounding.ToEven),
                    ["activity"] = Math.Round(now - session.LastActivity, 1, MidpointRounding.ToEven),
                });
            }
        }
        string[] events;
        lock (EventGate) events = Events.ToArray();
        return new JsonObject
        {
            ["available"] = Available,
            ["sessions"] = items,
            ["connected_count"] = connected,
            ["events"] = new JsonArray(events.Skip(Math.Max(0, events.Length - 60))
                .Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
        };
    }

    public JsonObject Drop(string session)
    {
        var target = GetSession(session);
        if (target is null) return new JsonObject { ["ok"] = false, ["error"] = "会话不存在" };
        lock (_gate) _sessions.Remove(session);
        target.Stop();
        return new JsonObject { ["ok"] = true };
    }

    public JsonObject DropAll()
    {
        List<WrtcSession> items;
        lock (_gate)
        {
            items = _sessions.Values.ToList();
            _sessions.Clear();
        }
        foreach (var session in items)
        {
            try
            {
                session.Stop();
            }
            catch (Exception)
            {
                // ignore
            }
        }
        Note($"已断开全部会话({items.Count} 个)");
        return new JsonObject { ["ok"] = true, ["dropped"] = items.Count };
    }

    public async Task<JsonObject> ForwardAsync(int port, JsonObject request)
    {
        var method = (JsonUtil.Str(request["method"]).Trim().Length > 0
            ? JsonUtil.Str(request["method"]).Trim()
            : "GET").ToUpperInvariant();
        var path = JsonUtil.Str(request["path"]);
        var query = JsonUtil.Str(request["query"]);
        if (path.Length == 0) path = "/";
        if (!path.StartsWith('/')) path = "/" + path;
        var url = $"http://127.0.0.1:{port}{path}";
        if (query.Length > 0) url += (url.Contains('?') ? "&" : "?") + query;

        using var message = new HttpRequestMessage(new HttpMethod(method), url);
        message.Headers.TryAddWithoutValidation("User-Agent", "novelist-wrtc/1.0");
        var token = JsonUtil.Str(request["token"]).Trim();
        if (token.Length > 0)
        {
            message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }
        var bodyB64 = JsonUtil.Str(request["body_b64"]);
        if (method == "POST" && bodyB64.Length > 0)
        {
            var content = new ByteArrayContent(FromBase64UrlOrStandard(bodyB64));
            var contentType = JsonUtil.Str(request["content_type"]);
            if (contentType.Length == 0) contentType = "application/json";
            try
            {
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }
            catch (FormatException)
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            message.Content = content;
        }
        var timeoutSeconds = path.Contains("download") || path.Contains("pack") || path.Contains("img")
            ? 120
            : 30;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var response = await BridgeClient.SendAsync(message,
            HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        var raw = await response.Content.ReadAsByteArrayAsync(cancel.Token);
        var contentTypeResponse = response.Content.Headers.ContentType?.ToString() ?? "";
        var output = new JsonObject
        {
            ["id"] = request["id"]?.DeepClone(),
            ["status"] = (int)response.StatusCode,
        };
        if (contentTypeResponse.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                output["type"] = "json";
                output["body"] = JsonNode.Parse(Encoding.UTF8.GetString(raw));
                return output;
            }
            catch (JsonException)
            {
                // 伪 JSON 响应退回 base64
            }
        }
        output["type"] = "b64";
        output["body_b64"] = Convert.ToBase64String(raw);
        output["content_type"] = contentTypeResponse;
        output["filename"] = ExtractFileName(response.Content.Headers.ContentDisposition?.ToString() ?? "");
        return output;
    }

    private static byte[] FromBase64UrlOrStandard(string text)
    {
        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return FromBase64Url(text);
        }
    }

    private static string ExtractFileName(string disposition)
    {
        if (disposition.Length == 0) return "";
        var match = FileNameRe.Match(disposition);
        if (!match.Success) return "";
        var value = match.Groups[1].Value.Trim();
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (Exception)
        {
            return value;
        }
    }

    private void CleanLoop()
    {
        while (!_disposed)
        {
            Thread.Sleep(TimeSpan.FromSeconds(15));
            if (_disposed) return;
            Cleanup();
        }
    }

    private void Cleanup()
    {
        var now = NowSeconds();
        List<string> dead;
        lock (_gate)
        {
            dead = _sessions.Where(pair => pair.Value.Stale(now)).Select(pair => pair.Key).ToList();
        }
        foreach (var sid in dead) Drop(sid);
    }

    private void CleanupAsync()
    {
        Task.Run(Cleanup);
    }

    private void DropWaiting()
    {
        List<WrtcSession> victims = new();
        lock (_gate)
        {
            foreach (var pair in _sessions.ToList())
            {
                if (pair.Value.Connected) continue;
                _sessions.Remove(pair.Key);
                victims.Add(pair.Value);
            }
        }
        if (victims.Count == 0) return;
        Note($"清理 {victims.Count} 个未连接会话");
        Task.Run(() =>
        {
            foreach (var session in victims)
            {
                try
                {
                    session.Stop();
                }
                catch (Exception)
                {
                    // ignore
                }
            }
        });
    }

    private WrtcSession? GetSession(string session)
    {
        lock (_gate) return _sessions.TryGetValue(session, out var target) ? target : null;
    }

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public void Dispose()
    {
        _disposed = true;
        DropAll();
    }

    private sealed class WrtcSession
    {
        private readonly WrtcManager _manager;
        private readonly int _targetPort;
        private readonly object _stateGate = new();
        private RTCPeerConnection? _pc;
        private RTCDataChannel? _dc;
        private volatile bool _connected;
        private volatile bool _answerOk;
        private volatile string _error = "";

        public WrtcSession(WrtcManager manager, int targetPort)
        {
            _manager = manager;
            _targetPort = targetPort;
            Sid = Guid.NewGuid().ToString("N")[..10];
            CreatedAt = NowSeconds();
            LastActivity = CreatedAt;
        }

        public string Sid { get; }

        public double CreatedAt { get; }

        public double LastActivity { get; private set; }

        public bool Connected => _connected;

        public bool AnswerOk => _answerOk;

        public string Error
        {
            get
            {
                lock (_stateGate) return _error;
            }
        }

        public string CreateOffer()
        {
            return CreateOfferAsync().GetAwaiter().GetResult();
        }

        private async Task<string> CreateOfferAsync()
        {
            var configuration = new RTCConfiguration
            {
                iceServers = IceServers(),
            };
            var pc = new RTCPeerConnection(configuration);
            lock (_stateGate) _pc = pc;
            var dc = await pc.createDataChannel("novelist", new RTCDataChannelInit { ordered = true });
            lock (_stateGate) _dc = dc;
            dc.onopen += () =>
            {
                _connected = true;
                LastActivity = NowSeconds();
                Note($"会话 {Sid} 已连接(手机在线)");
            };
            dc.onmessage += (_, _, data) =>
            {
                _ = Task.Run(() => HandleMessageAsync(data));
            };
            dc.onclose += () =>
            {
                if (_connected) Note($"会话 {Sid} 连接关闭");
                _connected = false;
            };
            var offer = pc.createOffer(null);
            await pc.setLocalDescription(offer);
            for (var i = 0; i < 100; i++)
            {
                if (pc.iceGatheringState == RTCIceGatheringState.complete) break;
                await Task.Delay(100);
            }
            var sdp = pc.localDescription?.sdp?.ToString();
            if (string.IsNullOrEmpty(sdp)) throw new InvalidOperationException("本地 SDP 为空");
            Note($"会话 {Sid} 已生成 offer");
            return EncodeSdp(sdp);
        }

        private List<RTCIceServer> IceServers()
        {
            var servers = new List<RTCIceServer>();
            foreach (var url in StunServers)
            {
                servers.Add(new RTCIceServer { urls = url });
            }
            try
            {
                var settings = _manager._config.LoadSettings();
                var turnUrl = JsonUtil.Str(settings["webrtc_turn_url"]).Trim();
                if (turnUrl.Length > 0)
                {
                    var user = JsonUtil.Str(settings["webrtc_turn_user"]).Trim();
                    var pass = JsonUtil.Str(settings["webrtc_turn_pass"]).Trim();
                    foreach (var part in turnUrl.Split(','))
                    {
                        var url = part.Trim();
                        if (url.Length == 0) continue;
                        var server = new RTCIceServer { urls = url };
                        if (user.Length > 0) server.username = user;
                        if (pass.Length > 0) server.credential = pass;
                        servers.Add(server);
                    }
                }
            }
            catch (Exception)
            {
                // 设置不可读时只使用 STUN
            }
            return servers;
        }

        public bool SubmitAnswer(string answerB64)
        {
            LastActivity = NowSeconds();
            var sdp = DecodeSdp(answerB64);
            if (sdp is null)
            {
                lock (_stateGate) _error = "answer 解码失败";
                return false;
            }
            try
            {
                RTCPeerConnection? pc;
                lock (_stateGate) pc = _pc;
                if (pc is null) return false;
                var result = pc.setRemoteDescription(new RTCSessionDescriptionInit
                {
                    type = RTCSdpType.answer,
                    sdp = sdp,
                });
                if (result != SetDescriptionResultEnum.OK)
                {
                    lock (_stateGate) _error = $"answer 设置失败: {result}";
                    Note($"会话 {Sid} answer 失败: {result}");
                    return false;
                }
                _answerOk = true;
                Note($"会话 {Sid} 已收到 answer,等待 ICE 连接...");
                return true;
            }
            catch (Exception ex)
            {
                lock (_stateGate) _error = $"answer 设置失败: {ex.Message}";
                Note($"会话 {Sid} answer 失败: {ex.Message}");
                return false;
            }
        }

        private async Task HandleMessageAsync(byte[] data)
        {
            LastActivity = NowSeconds();
            JsonNode? rid = null;
            JsonObject response = new()
            {
                ["id"] = null,
                ["status"] = 500,
                ["type"] = "json",
                ["error"] = "internal error",
            };
            try
            {
                var node = JsonNode.Parse(Encoding.UTF8.GetString(data));
                if (node is JsonObject request)
                {
                    rid = request["id"]?.DeepClone();
                    response = await _manager.ForwardAsync(_targetPort, request);
                }
            }
            catch (Exception ex)
            {
                response = new JsonObject
                {
                    ["id"] = rid?.DeepClone(),
                    ["status"] = 500,
                    ["type"] = "json",
                    ["error"] = $"处理失败: {ex.Message}",
                };
            }
            try
            {
                if (_dc is { readyState: RTCDataChannelState.open })
                {
                    _dc.send(response.ToJsonString(JsonOptions));
                }
            }
            catch (Exception)
            {
                // 通道已关闭
            }
        }

        public void Stop()
        {
            RTCPeerConnection? pc;
            lock (_stateGate)
            {
                pc = _pc;
                _pc = null;
                _dc = null;
            }
            _connected = false;
            try
            {
                pc?.close();
            }
            catch (Exception)
            {
                // ignore
            }
        }

        public bool Stale(double now)
        {
            if (!_connected) return now - CreatedAt > 180;
            return now - LastActivity > 120;
        }
    }
}