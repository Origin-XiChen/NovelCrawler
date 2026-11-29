using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Tls;

/// <summary>
/// 自签 HTTPS 证书（与 novel/tls.py 同语义）：本地 CA + 按网卡 SAN 重签的服务器证书。
/// 复用既有 CA 私钥，禁止重新生成 CA（否则手机端固定的 pin 全部失效）。
/// </summary>
public sealed class TlsStore
{
    public const string CaCn = "Novelist Local CA";
    public const string ServerCn = "Novelist";
    public const string Org = "Novelist";
    public const int CaDays = 3650;
    public const int SrvDays = 730;

    private const long RenewAheadSeconds = 30 * 86400;

    private readonly BackendPaths _paths;
    private readonly object _gate = new();

    public TlsStore(BackendPaths paths) => _paths = paths;

    public string Dir => _paths.TlsDir;

    public string CaCertPath => _paths.CaCertPath;

    public JsonObject Ensure(IReadOnlyList<string>? hosts = null)
    {
        var clean = new List<string>();
        foreach (var raw in hosts ?? Array.Empty<string>())
        {
            var host = (raw ?? "").Trim();
            if (host.Length == 0 || clean.Contains(host)) continue;
            if (host.StartsWith("127.", StringComparison.Ordinal)) continue;
            clean.Add(host);
        }
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_paths.TlsDir);
                EnsureCa();
                EnsureServer(clean);
            }
            catch (Exception ex)
            {
                return new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = Truncate(ex.Message, 200),
                };
            }
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["cert"] = _paths.ServerCertPath,
            ["key"] = _paths.ServerKeyPath,
            ["ca"] = _paths.CaCertPath,
            ["fingerprint"] = Fingerprint(_paths.ServerCertPath),
            ["ca_fingerprint"] = Fingerprint(_paths.CaCertPath),
            ["pin"] = ShortFingerprint(_paths.CaCertPath),
            ["hosts"] = ToJsonArray(clean),
        };
    }

    public JsonObject Status()
    {
        var meta = ReadMeta();
        var certExists = File.Exists(_paths.ServerCertPath);
        var caExists = File.Exists(_paths.CaCertPath);
        return new JsonObject
        {
            ["available"] = true,
            ["provider"] = "builtin",
            ["ca_exists"] = caExists,
            ["cert_exists"] = certExists,
            ["fingerprint"] = certExists ? Fingerprint(_paths.ServerCertPath) : "",
            ["ca_fingerprint"] = caExists ? Fingerprint(_paths.CaCertPath) : "",
            ["pin"] = caExists ? ShortFingerprint(_paths.CaCertPath) : "",
            ["hosts"] = meta["hosts"]?.DeepClone() ?? new JsonArray(),
            ["not_after"] = JsonUtil.Int(meta["not_after"], 0),
            ["dir"] = _paths.TlsDir,
        };
    }

    public string ReadCaPem()
    {
        try
        {
            return File.ReadAllText(_paths.CaCertPath, Encoding.ASCII);
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    public string Pin() => ShortFingerprint(_paths.CaCertPath);

    public static string Fingerprint(string certPath)
    {
        var der = DerOf(certPath);
        if (der.Length == 0) return "";
        var digest = Convert.ToHexString(SHA256.HashData(der));
        var sb = new StringBuilder(digest.Length + digest.Length / 2);
        for (var i = 0; i < digest.Length; i += 2)
        {
            if (i > 0) sb.Append(':');
            sb.Append(digest, i, 2);
        }
        return sb.ToString();
    }

    public static string ShortFingerprint(string certPath, int size = 16)
    {
        var der = DerOf(certPath);
        if (der.Length == 0) return "";
        var raw = SHA256.HashData(der)[..Math.Clamp(size, 8, 32)];
        return Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static byte[] DerOf(string certPath)
    {
        try
        {
            var text = File.ReadAllText(certPath, Encoding.ASCII);
            var body = new StringBuilder();
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("-----", StringComparison.Ordinal)) continue;
                body.Append(trimmed);
            }
            if (body.Length == 0) return Array.Empty<byte>();
            return Convert.FromBase64String(body.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return Array.Empty<byte>();
        }
    }

    private void EnsureCa()
    {
        if (File.Exists(_paths.CaCertPath) && File.Exists(_paths.CaKeyPath)) return;
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(SubjectName(CaCn), rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(CaDays));
        Write(_paths.CaCertPath, cert.ExportCertificatePem());
        Write(_paths.CaKeyPath, rsa.ExportRSAPrivateKeyPem());
    }

    private void EnsureServer(IReadOnlyList<string> hosts)
    {
        var meta = ReadMeta();
        var fresh = File.Exists(_paths.ServerCertPath) && File.Exists(_paths.ServerKeyPath);
        var stored = (meta["hosts"] as JsonArray)?.Select(JsonUtil.Str).ToList() ?? new List<string>();
        var same = stored.SequenceEqual(hosts, StringComparer.Ordinal);
        if (fresh && same)
        {
            var notAfter = JsonUtil.Int(meta["not_after"], 0);
            if (notAfter > 0 && notAfter - JsonUtil.NowSeconds() > RenewAheadSeconds) return;
        }

        using var caKey = LoadPrivateKey(_paths.CaKeyPath)
                          ?? throw new InvalidOperationException("CA 私钥缺失或损坏,请删除 tls 目录后重试");
        // 单参数 CreateFromPemFile 在 .NET 10 会顺带找私钥，证书文件里没有就抛 CryptographicException
        using var caCert = X509Certificate2.CreateFromPem(File.ReadAllText(_paths.CaCertPath, Encoding.ASCII));
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(SubjectName(ServerCn), rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var caKeyId = SubjectKeyIdOf(caCert);
        if (caKeyId is not null)
        {
            request.CertificateExtensions.Add(new X509Extension("2.5.29.35", BuildAki(caKeyId), false));
        }
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        foreach (var host in hosts)
        {
            if (IPAddress.TryParse(host, out var address))
            {
                san.AddIpAddress(address);
            }
            else
            {
                try
                {
                    san.AddDnsName(host);
                }
                catch (ArgumentException)
                {
                }
            }
        }
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        using var cert = request.Create(caCert.SubjectName,
            X509SignatureGenerator.CreateForRSA(caKey, RSASignaturePadding.Pkcs1),
            now.AddDays(-1), now.AddDays(SrvDays), NewSerial());
        Write(_paths.ServerCertPath, cert.ExportCertificatePem());
        Write(_paths.ServerKeyPath, rsa.ExportRSAPrivateKeyPem());
        Write(_paths.TlsMetaPath, new JsonObject
        {
            ["hosts"] = ToJsonArray(hosts),
            ["created"] = (long)JsonUtil.NowSeconds(),
            ["not_after"] = (long)(JsonUtil.NowSeconds() + SrvDays * 86400),
        }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    private JsonObject ReadMeta()
    {
        try
        {
            if (!File.Exists(_paths.TlsMetaPath)) return new JsonObject();
            return JsonNode.Parse(File.ReadAllText(_paths.TlsMetaPath)) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       System.Text.Json.JsonException)
        {
            return new JsonObject();
        }
    }

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static X500DistinguishedName SubjectName(string cn) =>
        new($"CN={cn}, O={Org}");

    private static RSA? LoadPrivateKey(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var rsa = RSA.Create();
            rsa.ImportFromPem(File.ReadAllText(path, Encoding.ASCII));
            return rsa;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       CryptographicException)
        {
            return null;
        }
    }

    private static byte[]? SubjectKeyIdOf(X509Certificate2 cert)
    {
        foreach (var extension in cert.Extensions)
        {
            if (extension is X509SubjectKeyIdentifierExtension ski &&
                !string.IsNullOrEmpty(ski.SubjectKeyIdentifier))
            {
                try
                {
                    return Convert.FromHexString(ski.SubjectKeyIdentifier);
                }
                catch (FormatException)
                {
                    return null;
                }
            }
        }
        return null;
    }

    private static byte[] BuildAki(byte[] keyId)
    {
        // SEQUENCE { [0] IMPLICIT OCTET STRING keyIdentifier }
        var content = new byte[2 + keyId.Length];
        content[0] = 0x80;
        content[1] = (byte)keyId.Length;
        Array.Copy(keyId, 0, content, 2, keyId.Length);
        if (content.Length < 0x80)
        {
            var der = new byte[2 + content.Length];
            der[0] = 0x30;
            der[1] = (byte)content.Length;
            Array.Copy(content, 0, der, 2, content.Length);
            return der;
        }
        var body = new byte[3 + content.Length];
        body[0] = 0x30;
        body[1] = 0x81;
        body[2] = (byte)content.Length;
        Array.Copy(content, 0, body, 3, content.Length);
        return body;
    }

    private static byte[] NewSerial()
    {
        var serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F;
        serial[7] |= 1;
        var start = 0;
        while (start < serial.Length - 1 && serial[start] == 0) start++;
        return serial[start..];
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var result = new JsonArray();
        foreach (var value in values) result.Add(value);
        return result;
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];
}