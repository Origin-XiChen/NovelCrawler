using System.Net;
using System.Net.Sockets;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Org.BouncyCastle.X509;

namespace NovelCrawler.Backend.Tls;

/// <summary>
/// 自签 HTTPS 终止监听（对应 gui_server 的 _start_tls_listener）：
/// 在 base+1 上终止 TLS，再把明文 HTTP 反向代理到回环主端口。
/// 非回环客户端带 X-Forwarded-For，让请求层仍能按真实来源限流/鉴权。
///
/// 用托管 TLS（BouncyCastle）而不是 SslStream/Schannel：Windows 的 Schannel 不接受
/// 从 PEM 载入的临时私钥（persisted 密钥要写系统密钥库），托管实现没有这个限制。
/// </summary>
public sealed class HttpsTerminator : IAsyncDisposable
{
    private const string TlsMarker = "X-NC-TLS";
    private const int MaxHeaderBytes = 64 * 1024;

    private static readonly string[] DroppedHeaders =
    {
        "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "Forwarded",
        "X-Real-IP", "CF-Connecting-IP", TlsMarker,
    };

    private readonly TcpListener _listener;
    private readonly BcTlsCrypto _crypto;
    private readonly AsymmetricKeyParameter _key;
    private readonly Certificate _chain;
    private readonly int _targetPort;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    public string BindHost { get; }
    public int Port { get; }

    private HttpsTerminator(TcpListener listener, BcTlsCrypto crypto, AsymmetricKeyParameter key,
        Certificate chain, int targetPort, string bindHost, int port)
    {
        _listener = listener;
        _crypto = crypto;
        _key = key;
        _chain = chain;
        _targetPort = targetPort;
        BindHost = bindHost;
        Port = port;
    }

    public static HttpsTerminator? Start(string certPath, string keyPath, string caPath, string bindHost,
        int port, int targetPort, out string error)
    {
        error = "";
        if (port > 65535)
        {
            error = $"HTTPS 启动失败: 端口 {port} 超出范围";
            return null;
        }
        BcTlsCrypto crypto;
        AsymmetricKeyParameter key;
        Certificate chain;
        try
        {
            var parser = new X509CertificateParser();
            var leaf = parser.ReadCertificate(File.ReadAllBytes(certPath));
            var certs = new List<TlsCertificate> { new BcTlsCertificate(crypto = new BcTlsCrypto(), leaf.GetEncoded()) };
            try
            {
                var ca = parser.ReadCertificate(File.ReadAllBytes(caPath));
                certs.Add(new BcTlsCertificate(crypto, ca.GetEncoded()));
            }
            catch (Exception)
            {
                // 缺 CA 时只发叶子证书,手机本地已装了 CA 也能验通
            }
            chain = new Certificate(certs.ToArray());
            using var reader = new PemReader(new StringReader(File.ReadAllText(keyPath, Encoding.ASCII)));
            var obj = reader.ReadObject();
            key = obj switch
            {
                AsymmetricCipherKeyPair pair => pair.Private,
                AsymmetricKeyParameter bare => bare,
                _ => throw new InvalidOperationException("私钥格式无法识别"),
            };
            if (key is not RsaKeyParameters)
            {
                throw new InvalidOperationException("仅支持 RSA 私钥");
            }
        }
        catch (Exception ex)
        {
            error = $"HTTPS 证书加载失败: {ex.Message}";
            return null;
        }
        TcpListener listener;
        try
        {
            var address = bindHost == "0.0.0.0" ? IPAddress.Any : IPAddress.Loopback;
            listener = new TcpListener(address, port);
            listener.Start(128);
        }
        catch (SocketException ex)
        {
            error = $"HTTPS 端口 {port} 不可用: {ex.Message}";
            return null;
        }
        var terminator = new HttpsTerminator(listener, crypto, key, chain, targetPort, bindHost, port);
        terminator._acceptLoop = terminator.AcceptLoopAsync();
        return terminator;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            _ = Task.Run(() => Handle(client), CancellationToken.None);
        }
    }

    private void Handle(TcpClient client)
    {
        using (client)
        {
            TlsServerProtocol? protocol = null;
            try
            {
                client.NoDelay = true;
                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                var remoteIp = remote is null ? "" : Normalize(remote);
                var stream = client.GetStream();
                protocol = new TlsServerProtocol(stream, stream);
                protocol.Accept(new CredentialServer(_crypto, _key, _chain));
                var tlsStream = protocol.Stream;

                var head = ReadHead(tlsStream);
                if (head is null) return;
                var (requestLine, headers, leftover) = SplitHead(head);
                if (requestLine.Length == 0) return;

                using var upstream = new TcpClient();
                upstream.Connect(IPAddress.Loopback, _targetPort);
                upstream.NoDelay = true;
                upstream.ReceiveTimeout = 120_000;
                upstream.SendTimeout = 30_000;
                var outbound = BuildHead(requestLine, headers, remoteIp);
                var upstreamStream = upstream.GetStream();
                upstreamStream.Write(outbound, 0, outbound.Length);
                if (leftover.Length > 0) upstreamStream.Write(leftover, 0, leftover.Length);

                var toUpstream = Task.Run(() => Pipe(tlsStream, upstreamStream));
                try
                {
                    Pipe(upstreamStream, tlsStream);
                }
                catch (Exception ex) when (IsNoise(ex))
                {
                }
                try
                {
                    if (!toUpstream.Wait(TimeSpan.FromSeconds(30)))
                    {
                        upstream.Client.Shutdown(SocketShutdown.Both);
                        toUpstream.Wait(TimeSpan.FromSeconds(5));
                    }
                }
                catch (Exception ex) when (IsNoise(ex) || ex is AggregateException)
                {
                }
            }
            catch (Exception ex) when (IsNoise(ex) || ex is TlsFatalAlert or IOException or SocketException or
                                           ObjectDisposedException)
            {
                // 手机换址/取消连接的正常噪音
            }
            finally
            {
                try
                {
                    protocol?.Close();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private static void Pipe(Stream source, Stream target)
    {
        var buffer = new byte[32 * 1024];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            target.Write(buffer, 0, read);
            target.Flush();
        }
        try
        {
            if (target is NetworkStream net) net.Socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
    }

    private static bool IsNoise(Exception ex) =>
        ex is IOException or OperationCanceledException or ObjectDisposedException;

    private static string Normalize(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.ToString();
    }

    private static byte[]? ReadHead(Stream stream)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var tail = 0;
        while (buffer.Length < MaxHeaderBytes)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read <= 0) return null;
            buffer.Write(chunk, 0, read);
            var data = buffer.GetBuffer();
            var length = (int)buffer.Length;
            for (var i = Math.Max(tail, 0); i + 3 < length; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    var headLength = i + 4;
                    var head = new byte[headLength];
                    Array.Copy(data, head, headLength);
                    var leftover = new byte[length - headLength];
                    Array.Copy(data, headLength, leftover, 0, leftover.Length);
                    return Concat(head, leftover);
                }
            }
            tail = Math.Max(0, length - 3);
        }
        return null;
    }

    private static byte[] Concat(byte[] head, byte[] rest)
    {
        var result = new byte[head.Length + rest.Length];
        Array.Copy(head, result, head.Length);
        Array.Copy(rest, 0, result, head.Length, rest.Length);
        return result;
    }

    private static (string RequestLine, List<string> Headers, byte[] Leftover) SplitHead(byte[] head)
    {
        var end = -1;
        for (var i = 0; i + 3 < head.Length; i++)
        {
            if (head[i] == '\r' && head[i + 1] == '\n' && head[i + 2] == '\r' && head[i + 3] == '\n')
            {
                end = i + 4;
                break;
            }
        }
        if (end < 0) return ("", new List<string>(), Array.Empty<byte>());
        var text = Encoding.Latin1.GetString(head, 0, end);
        var lines = text.Split("\r\n");
        var requestLine = lines.Length > 0 ? lines[0] : "";
        var headers = new List<string>();
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length > 0) headers.Add(lines[i]);
        }
        var leftover = new byte[head.Length - end];
        Array.Copy(head, end, leftover, 0, leftover.Length);
        return (requestLine, headers, leftover);
    }

    private static byte[] BuildHead(string requestLine, List<string> headers, string remoteIp)
    {
        var sb = new StringBuilder();
        sb.Append(requestLine).Append("\r\n");
        foreach (var line in headers)
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            if (DroppedHeaders.Any(dropped =>
                    string.Equals(dropped, name, StringComparison.OrdinalIgnoreCase))) continue;
            sb.Append(line).Append("\r\n");
        }
        sb.Append(TlsMarker).Append(": 1\r\n");
        var loopback = remoteIp is "127.0.0.1" or "::1";
        if (!loopback && remoteIp.Length > 0)
        {
            sb.Append("X-Forwarded-For: ").Append(remoteIp).Append("\r\n");
        }
        sb.Append("\r\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            _listener.Stop();
        }
        catch (Exception)
        {
        }
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop;
            }
            catch (Exception)
            {
            }
        }
        _cts.Dispose();
    }

    private sealed class CredentialServer : DefaultTlsServer
    {
        private readonly BcTlsCrypto _crypto;
        private readonly AsymmetricKeyParameter _key;
        private readonly Certificate _chain;

        public CredentialServer(BcTlsCrypto crypto, AsymmetricKeyParameter key, Certificate chain)
            : base(crypto)
        {
            _crypto = crypto;
            _key = key;
            _chain = chain;
        }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();

        public override TlsCredentials GetCredentials() =>
            new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(m_context), _crypto, _key, _chain,
                new SignatureAndHashAlgorithm(HashAlgorithm.sha256, SignatureAlgorithm.rsa));
    }
}