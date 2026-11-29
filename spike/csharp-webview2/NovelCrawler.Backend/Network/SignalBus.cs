using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Network;

/// <summary>MQTT over WebSocket 云端信令：按 offer 派生主题订阅应答码（对应 novel/signal_mqtt.py）。</summary>
public sealed class SignalBus
{
    public static readonly string[] Brokers =
    {
        "wss://broker-cn.emqx.io:8084/mqtt",
        "wss://broker.emqx.io:8084/mqtt",
        "wss://test.mosquitto.org:8081/mqtt",
    };

    private const int KeepaliveSeconds = 60;

    private readonly object _gate = new();
    private List<BrokerLink> _links = new();
    private string _topic = "";
    private Action<string>? _onMessage;
    private Dictionary<string, double> _seen = new(StringComparer.Ordinal);

    public static string DeriveTopic(string offerB64)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(offerB64.Trim()));
        return "novelist-wrtc/v1/" + Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    public static string ParseSignalPayload(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Contains("://")) return value[(value.LastIndexOf('/') + 1)..];
        return value;
    }

    /// <summary>切换到新主题并（重）启动全部订阅；重复调用会先停旧连接。</summary>
    public void Listen(string topic, Action<string> onMessage)
    {
        lock (_gate)
        {
            if (topic == _topic && _links.Count > 0) return;
            StopLocked();
            _topic = topic;
            _onMessage = onMessage;
            _seen.Clear();
            foreach (var url in Brokers)
            {
                var link = new BrokerLink(url, topic, Dispatch);
                link.Start();
                _links.Add(link);
            }
        }
    }

    public JsonObject Status()
    {
        List<BrokerLink> links;
        string topic;
        lock (_gate)
        {
            links = _links.ToList();
            topic = _topic;
        }
        var brokers = new JsonArray();
        var online = 0;
        foreach (var link in links)
        {
            if (link.State == "online") online++;
            brokers.Add(new JsonObject
            {
                ["url"] = link.Url,
                ["state"] = link.State,
                ["last_err"] = link.LastError,
            });
        }
        return new JsonObject
        {
            ["topic"] = topic,
            ["brokers"] = brokers,
            ["online"] = online,
        };
    }

    public void Stop()
    {
        lock (_gate) StopLocked();
    }

    private void StopLocked()
    {
        foreach (var link in _links) link.Stop();
        _links = new List<BrokerLink>();
        _topic = "";
    }

    private void Dispatch(string brokerUrl, string payload)
    {
        Action<string>? callback;
        lock (_gate)
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
            var now = NowSeconds();
            if (_seen.TryGetValue(key, out var seenAt) && now - seenAt < 30) return;
            _seen[key] = now;
            if (_seen.Count > 64)
            {
                var cut = now - 120;
                _seen = _seen.Where(pair => pair.Value > cut)
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            }
            callback = _onMessage;
        }
        if (callback is null) return;
        try
        {
            callback(payload);
        }
        catch (Exception)
        {
            // 回调失败不能影响 broker 收包线程
        }
    }

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private sealed class BrokerLink
    {
        private readonly string _topic;
        private readonly Action<string, string> _onMessage;
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private readonly object _stateGate = new();
        private Thread? _thread;
        private ClientWebSocket? _socket;
        private volatile bool _stop;
        private string _state = "init";
        private string _lastError = "";

        public BrokerLink(string url, string topic, Action<string, string> onMessage)
        {
            Url = url;
            _topic = topic;
            _onMessage = onMessage;
        }

        public string Url { get; }

        public string State
        {
            get
            {
                lock (_stateGate) return _state;
            }
        }

        public string LastError
        {
            get
            {
                lock (_stateGate) return _lastError;
            }
        }

        public void Start()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "signal-mqtt",
            };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            ClientWebSocket? socket;
            lock (_stateGate)
            {
                socket = _socket;
                _socket = null;
            }
            try
            {
                socket?.Dispose();
            }
            catch (Exception)
            {
                // 已释放
            }
        }

        private void SetState(string state, string lastError)
        {
            lock (_stateGate)
            {
                _state = state;
                _lastError = lastError;
            }
        }

        private void Run()
        {
            var backoff = 1.0;
            while (!_stop)
            {
                ClientWebSocket? socket = null;
                try
                {
                    SetState("connecting", "");
                    socket = new ClientWebSocket();
                    socket.Options.AddSubProtocol("mqtt");
                    lock (_stateGate) _socket = socket;
                    using (var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                    {
                        socket.ConnectAsync(new Uri(Url), connectTimeout.Token).GetAwaiter().GetResult();
                    }
                    var stream = new WsMqttStream(socket);
                    var clientId = "nvl-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                    SendRaw(socket, MqttConnect(clientId, KeepaliveSeconds));
                    var (type, body) = stream.ReadPacket(CancellationToken.None);
                    if (type != 2 || body.Length < 2 || body[1] != 0)
                    {
                        throw new InvalidOperationException(
                            $"CONNACK 异常: {type}/{Convert.ToHexString(body).ToLowerInvariant()}");
                    }
                    SendRaw(socket, MqttSubscribe(1, _topic));
                    (type, _) = stream.ReadPacket(CancellationToken.None);
                    if (type != 9) throw new InvalidOperationException($"SUBACK 异常: {type}");

                    SetState("online", "");
                    backoff = 1.0;
                    using var keepaliveCancel = new CancellationTokenSource();
                    var keepalive = Task.Run(() => KeepaliveLoop(socket, keepaliveCancel.Token));
                    try
                    {
                        while (!_stop && socket.State == WebSocketState.Open)
                        {
                            var (ptype, payload) = stream.ReadPacket(CancellationToken.None);
                            if (ptype == 3)
                            {
                                if (payload.Length < 2) continue;
                                var topicLen = (payload[0] << 8) | payload[1];
                                if (payload.Length < 2 + topicLen) continue;
                                var text = Encoding.UTF8.GetString(payload, 2 + topicLen,
                                    payload.Length - 2 - topicLen);
                                try
                                {
                                    _onMessage(Url, text);
                                }
                                catch (Exception)
                                {
                                    // 业务回调异常不影响收包
                                }
                            }
                        }
                    }
                    finally
                    {
                        keepaliveCancel.Cancel();
                        try
                        {
                            keepalive.Wait(TimeSpan.FromSeconds(2));
                        }
                        catch (Exception)
                        {
                            // ignore
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (_stop) return;
                    SetState("offline", ex.Message.Length > 200 ? ex.Message[..200] : ex.Message);
                    Thread.Sleep(TimeSpan.FromSeconds(backoff));
                    backoff = Math.Min(backoff * 2, 30.0);
                }
                finally
                {
                    lock (_stateGate)
                    {
                        if (ReferenceEquals(_socket, socket)) _socket = null;
                    }
                    try
                    {
                        socket?.Dispose();
                    }
                    catch (Exception)
                    {
                        // ignore
                    }
                }
            }
        }

        private async Task KeepaliveLoop(ClientWebSocket socket, CancellationToken token)
        {
            while (!token.IsCancellationRequested && !_stop)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(KeepaliveSeconds / 2.0), token);
                    if (socket.State != WebSocketState.Open) return;
                    await SendAsync(socket, MqttPacket(0xC0, Array.Empty<byte>()), token);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        private void SendRaw(ClientWebSocket socket, byte[] payload)
        {
            SendAsync(socket, payload, CancellationToken.None).GetAwaiter().GetResult();
        }

        private async Task SendAsync(ClientWebSocket socket, byte[] payload, CancellationToken token)
        {
            await _sendGate.WaitAsync(token);
            try
            {
                await socket.SendAsync(payload, WebSocketMessageType.Binary, true, token);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        private sealed class WsMqttStream
        {
            private readonly ClientWebSocket _socket;
            private readonly MemoryStream _buffer = new();

            public WsMqttStream(ClientWebSocket socket)
            {
                _socket = socket;
            }

            public (int Type, byte[] Body) ReadPacket(CancellationToken token)
            {
                var first = ReadExact(1, token)[0];
                var type = first >> 4;
                var multiplier = 1;
                var length = 0;
                while (true)
                {
                    var digit = ReadExact(1, token)[0];
                    length += (digit & 0x7F) * multiplier;
                    if ((digit & 0x80) == 0) break;
                    multiplier *= 128;
                    if (multiplier > 128 * 128 * 128) throw new InvalidOperationException("剩余长度非法");
                }
                var body = length > 0 ? ReadExact(length, token) : Array.Empty<byte>();
                return (type, body);
            }

            private byte[] ReadExact(int count, CancellationToken token)
            {
                var output = new byte[count];
                var offset = 0;
                while (offset < count)
                {
                    if (offset < _buffer.Length)
                    {
                        var take = (int)Math.Min(count - offset, _buffer.Length - offset);
                        _buffer.Position = offset;
                        _buffer.Read(output, offset, take);
                        offset += take;
                        continue;
                    }
                    var rent = new byte[8192];
                    var result = _socket.ReceiveAsync(rent, token).GetAwaiter().GetResult();
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        throw new WebSocketException("对端关闭");
                    }
                    _buffer.Seek(0, SeekOrigin.End);
                    _buffer.Write(rent, 0, result.Count);
                    _buffer.Seek(0, SeekOrigin.Begin);
                }
                if (_buffer.Length > count)
                {
                    var rest = _buffer.ToArray()[count..];
                    _buffer.SetLength(0);
                    _buffer.Write(rest);
                }
                else
                {
                    _buffer.SetLength(0);
                }
                _buffer.Seek(0, SeekOrigin.Begin);
                return output;
            }
        }

        private static byte[] MqttString(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var output = new byte[2 + bytes.Length];
            output[0] = (byte)(bytes.Length >> 8);
            output[1] = (byte)bytes.Length;
            Buffer.BlockCopy(bytes, 0, output, 2, bytes.Length);
            return output;
        }

        private static byte[] MqttPacket(byte flags, byte[] body)
        {
            var remaining = new List<byte>();
            var length = body.Length;
            do
            {
                var digit = length % 128;
                length /= 128;
                if (length > 0) digit |= 0x80;
                remaining.Add((byte)digit);
            } while (length > 0);

            var output = new byte[1 + remaining.Count + body.Length];
            output[0] = flags;
            remaining.CopyTo(output, 1);
            Buffer.BlockCopy(body, 0, output, 1 + remaining.Count, body.Length);
            return output;
        }

        private static byte[] MqttConnect(string clientId, int keepalive)
        {
            var variable = MqttString("MQTT")
                .Concat(new byte[] { 4, 0x02, (byte)(keepalive >> 8), (byte)keepalive })
                .Concat(MqttString(clientId))
                .ToArray();
            return MqttPacket(0x10, variable);
        }

        private static byte[] MqttSubscribe(int packetId, string topic)
        {
            var body = new byte[2];
            body[0] = (byte)(packetId >> 8);
            body[1] = (byte)packetId;
            return MqttPacket(0x82, body.Concat(MqttString(topic)).Concat(new byte[] { 0 }).ToArray());
        }
    }
}