using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FxSsh;
using FxSsh.Services;

namespace NovelCrawler.Backend.Ssh;

/// <summary>内建 SSH 服务端（对齐 novel/sshd.py）：仅密码认证、仅 direct-tcpip 且目标固定为本机服务端口。</summary>
public sealed class SshdService : IDisposable
{
    public const int DefaultPort = 2222;
    public const string DefaultUser = "novelist";
    private const string PasswordAlphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const string Banner = "SSH-2.0-NovelCrawler";

    private readonly BackendPaths _paths;
    private readonly ConfigStore _config;
    private readonly object _gate = new();
    private SshServer? _server;
    private bool _running;
    private int _port;
    private string _user = "";
    private string _password = "";
    private int _targetPort;
    private long _started;

    public SshdService(BackendPaths paths, ConfigStore config)
    {
        _paths = paths;
        _config = config;
    }

    /// <summary>取内建 sshd 的密码；没有就生成一个并存回配置。</summary>
    public static string EnsurePassword(ConfigStore config)
    {
        try
        {
            var current = JsonUtil.Str(config.LoadSettings()["sshd_password"]);
            if (current.Length > 0) return current;
        }
        catch (Exception)
        {
        }
        var password = GeneratePassword();
        try
        {
            config.SaveSettings(new JsonObject { ["sshd_password"] = password });
        }
        catch (Exception)
        {
        }
        return password;
    }

    public static string GeneratePassword(int length = 14)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = PasswordAlphabet[RandomNumberGenerator.GetInt32(PasswordAlphabet.Length)];
        }
        return new string(chars);
    }

    public JsonObject Status()
    {
        lock (_gate)
        {
            return new JsonObject
            {
                ["running"] = _running,
                ["port"] = _port,
                ["user"] = _user,
                ["target_port"] = _targetPort,
                ["error"] = "",
                ["started"] = _started,
            };
        }
    }

    /// <summary>按配置启停内建 SSH 服务端；返回状态字典（含 enabled）。</summary>
    public JsonObject Apply(int targetPort)
    {
        JsonObject cfg;
        try
        {
            cfg = _config.LoadSettings();
        }
        catch (Exception)
        {
            cfg = new JsonObject();
        }
        if (!JsonUtil.Truthy(cfg["sshd_enabled"]))
        {
            Stop();
            return new JsonObject { ["running"] = false, ["enabled"] = false };
        }
        var port = JsonUtil.Int(cfg["sshd_port"], 0);
        if (port <= 0) port = DefaultPort;
        var user = JsonUtil.Str(cfg["sshd_user"]).Trim();
        if (user.Length == 0) user = DefaultUser;
        var password = EnsurePassword(_config);
        lock (_gate)
        {
            // 密码重置后必须重起服务端：会话闭包里存的是启动时的密码
            if (_running && _port == port && _targetPort == targetPort &&
                string.Equals(_password, password, StringComparison.Ordinal))
            {
                return new JsonObject
                {
                    ["running"] = true,
                    ["port"] = _port,
                    ["user"] = _user,
                    ["target_port"] = _targetPort,
                    ["error"] = "",
                    ["started"] = _started,
                    ["enabled"] = true,
                };
            }
        }
        Stop();
        var result = Start(port, user, password, targetPort);
        result["enabled"] = true;
        return result;
    }

    public JsonObject Start(int port, string user, string password, int targetPort, string bind = "0.0.0.0")
    {
        if (string.IsNullOrEmpty(password)) return Fail("未设置密码");
        lock (_gate)
        {
            if (_running)
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["running"] = true,
                    ["port"] = _port,
                    ["user"] = _user,
                    ["target_port"] = _targetPort,
                    ["error"] = "",
                    ["started"] = _started,
                };
            }
        }
        string pem;
        try
        {
            pem = EnsureHostKey();
        }
        catch (Exception ex)
        {
            return Fail($"主机密钥不可用: {ex.Message}");
        }
        SshServer server;
        try
        {
            server = new SshServer(new StartingInfo(ParseBind(bind), port, Banner));
            server.AddHostKey("rsa-sha2-256", pem);
            server.AddHostKey("rsa-sha2-512", pem);
            server.ConnectionAccepted += (_, session) => ConfigureSession(session, user, password, targetPort);
            server.Start();
        }
        catch (Exception ex)
        {
            return Fail($"端口 {port} 不可用: {ex.Message}");
        }
        long started = JsonUtil.NowSeconds();
        lock (_gate)
        {
            _server = server;
            _running = true;
            _port = port;
            _user = user;
            _password = password;
            _targetPort = targetPort;
            _started = started;
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["running"] = true,
            ["port"] = port,
            ["user"] = user,
            ["target_port"] = targetPort,
            ["error"] = "",
            ["started"] = started,
        };
    }

    public void Stop()
    {
        SshServer? server;
        lock (_gate)
        {
            server = _server;
            _server = null;
            _running = false;
            _port = 0;
            _started = 0;
        }
        if (server is null) return;
        try
        {
            server.Stop();
        }
        catch (Exception)
        {
        }
        try
        {
            server.Dispose();
        }
        catch (Exception)
        {
        }
    }

    public void Dispose() => Stop();

    private static JsonObject Fail(string error) => new()
    {
        ["ok"] = false,
        ["running"] = false,
        ["error"] = error,
    };

    private static IPAddress ParseBind(string bind)
    {
        if (string.IsNullOrWhiteSpace(bind) || bind == "0.0.0.0") return IPAddress.Any;
        if (bind == "::") return IPAddress.IPv6Any;
        return IPAddress.Parse(bind);
    }

    private static void ConfigureSession(Session session, string user, string password, int targetPort)
    {
        session.ServiceRegistered += (_, service) =>
        {
            switch (service)
            {
                case UserAuthService auth:
                    // 与 Python 一致：只认密码认证，公钥一律拒绝
                    auth.EnableNoneAuth = false;
                    auth.UserAuth += (_, args) =>
                    {
                        args.Result = args.AuthMethod == "password" &&
                                      string.Equals(args.Username, user, StringComparison.Ordinal) &&
                                      PasswordEquals(args.Password, password);
                    };
                    break;
                case ConnectionService connection:
                    connection.TcpForwardRequest += (_, args) => HandleTcpRequest(session, args, targetPort);
                    break;
            }
        };
    }

    private static bool PasswordEquals(string? actual, string expected)
    {
        if (actual is null) return false;
        var left = Encoding.UTF8.GetBytes(actual);
        var right = Encoding.UTF8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static void HandleTcpRequest(Session session, TcpRequestArgs args, int targetPort)
    {
        var host = (args.Host ?? "").Trim().ToLowerInvariant();
        if (host is not ("127.0.0.1" or "localhost" or "::1"))
        {
            // Python 在通道打开阶段直接拒绝；FxSsh 已先确认通道，这里立即关闭，效果同样是不放行
            CloseChannel(args.Channel);
            return;
        }
        // 目标端口一律落到本程序服务端口，不给内网横向留口子
        var bridge = new ForwardBridge(session, args.Channel, targetPort);
        bridge.Start();
    }

    private static void CloseChannel(SessionChannel channel)
    {
        try
        {
            channel.SendClose();
        }
        catch (Exception)
        {
        }
    }

    private string EnsureHostKey()
    {
        Directory.CreateDirectory(_paths.SshdDir);
        var path = _paths.SshdHostKeyPath;
        if (File.Exists(path))
        {
            try
            {
                var existing = File.ReadAllText(path);
                using var probe = RSA.Create();
                probe.ImportFromPem(existing);
                return existing;
            }
            catch (Exception)
            {
            }
        }
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        File.WriteAllText(path, pem, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception)
            {
            }
        }
        return pem;
    }

    /// <summary>SSH 通道与本地 TCP 的双向泵；客户端数据排队等连接建立，目标固定 127.0.0.1:targetPort。</summary>
    private sealed class ForwardBridge
    {
        private readonly SessionChannel _channel;
        private readonly Socket _socket;
        private readonly BlockingCollection<byte[]> _inbox = new(new ConcurrentQueue<byte[]>(), 64);
        private int _closed;

        public ForwardBridge(Session session, SessionChannel channel, int targetPort)
        {
            _channel = channel;
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            _channel.DataReceived += OnData;
            _channel.EofReceived += OnEof;
            _channel.CloseReceived += OnClose;
            session.Disconnected += OnClose;
            try
            {
                _socket.Connect(IPAddress.Loopback, targetPort);
            }
            catch (Exception)
            {
                Close();
            }
        }

        public void Start()
        {
            if (Volatile.Read(ref _closed) != 0) return;
            _ = Task.Run(InboundLoop);
            _ = Task.Run(OutboundLoop);
        }

        private void OnData(object? sender, ReadOnlyMemory<byte> data)
        {
            if (Volatile.Read(ref _closed) != 0) return;
            try
            {
                if (!_inbox.IsAddingCompleted && !_inbox.TryAdd(data.ToArray())) Close();
            }
            catch (Exception)
            {
                Close();
            }
        }

        private void OnEof(object? sender, EventArgs args)
        {
            try
            {
                _inbox.CompleteAdding();
            }
            catch (Exception)
            {
            }
        }

        private void OnClose(object? sender, EventArgs args) => Close();

        private void InboundLoop()
        {
            try
            {
                foreach (var chunk in _inbox.GetConsumingEnumerable())
                {
                    var offset = 0;
                    while (offset < chunk.Length)
                    {
                        offset += _socket.Send(chunk, offset, chunk.Length - offset, SocketFlags.None);
                    }
                }
                try
                {
                    _socket.Shutdown(SocketShutdown.Send);
                }
                catch (Exception)
                {
                }
            }
            catch (Exception)
            {
                Close();
            }
        }

        private void OutboundLoop()
        {
            var buffer = new byte[32768];
            try
            {
                while (true)
                {
                    var read = _socket.Receive(buffer);
                    if (read <= 0) break;
                    _channel.SendData(new ReadOnlyMemory<byte>(buffer, 0, read));
                }
                _channel.SendEof();
                _channel.SendClose();
            }
            catch (Exception)
            {
                Close();
            }
        }

        private void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try
            {
                _inbox.CompleteAdding();
            }
            catch (Exception)
            {
            }
            try
            {
                _socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception)
            {
            }
            _socket.Dispose();
            try
            {
                if (!_channel.ServerClosed) _channel.SendClose();
            }
            catch (Exception)
            {
            }
        }
    }
}