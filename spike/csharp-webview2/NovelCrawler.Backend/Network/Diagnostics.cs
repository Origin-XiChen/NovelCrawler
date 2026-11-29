using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using NovelCrawler.Backend.Mobile;
using NovelCrawler.Backend.Tls;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Org.BouncyCastle.X509;

namespace NovelCrawler.Backend.Network;

/// <summary>手机连接体检（与 novel/doctor.py 同语义）：开关/绑定/证书/回环/网卡/防火墙/sshd。</summary>
public static class Diagnostics
{
    private const string FirewallKeyPath =
        @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    public static string SelfConnect(string host, int port, double timeoutSeconds = 0.8)
    {
        if (string.IsNullOrEmpty(host) || port <= 0) return "地址或端口缺失";
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            client.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
            return "";
        }
        catch (OperationCanceledException)
        {
            return "连接超时";
        }
        catch (SocketException ex)
        {
            return Truncate(ex.Message, 80);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return Truncate(ex.Message, 80);
        }
    }

    public static string TlsSelfConnect(string host, int port, string caCertPath, double timeoutSeconds = 1.5)
    {
        if (string.IsNullOrEmpty(host) || port <= 0) return "地址或端口缺失";
        byte[] caDer;
        try
        {
            caDer = new X509CertificateParser().ReadCertificate(
                File.ReadAllBytes(caCertPath)).GetEncoded();
        }
        catch (Exception)
        {
            return "本机 CA 证书缺失,请重新生成";
        }

        var verifyError = "";
        try
        {
            using var client = new TcpClient();
            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            client.ConnectAsync(host, port, connectCts.Token).AsTask().GetAwaiter().GetResult();
            var timeoutMs = Math.Max(500, (int)(timeoutSeconds * 1000));
            client.ReceiveTimeout = timeoutMs;
            client.SendTimeout = timeoutMs;
            var stream = client.GetStream();
            var protocol = new TlsClientProtocol(stream, stream);
            protocol.Connect(new ProbeTlsClient(new BcTlsCrypto(), caDer, host, message => verifyError = message));
            try
            {
                protocol.Close();
            }
            catch (Exception)
            {
            }
            return "";
        }
        catch (OperationCanceledException)
        {
            return "连接超时";
        }
        catch (TlsFatalAlert ex)
        {
            return verifyError.Length > 0
                ? verifyError
                : $"TLS 握手失败({Truncate(ex.Message, 60)})";
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode == SocketError.TimedOut
                ? "连接超时"
                : Truncate(ex.Message, 80);
        }
        catch (IOException ex)
        {
            return ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut }
                ? "连接超时"
                : Truncate(ex.Message, 80);
        }
        catch (Exception ex) when (ex is Org.BouncyCastle.Security.SecurityUtilityException or
                                       Org.BouncyCastle.Crypto.CryptoException)
        {
            return verifyError.Length > 0
                ? verifyError
                : $"TLS 握手失败({Truncate(ex.Message, 60)})";
        }
    }

    private sealed class ProbeTlsClient : DefaultTlsClient
    {
        private static readonly X509CertificateParser Parser = new();
        private readonly byte[] _caDer;
        private readonly string _host;
        private readonly Action<string> _report;

        public ProbeTlsClient(BcTlsCrypto crypto, byte[] caDer, string host, Action<string> report)
            : base(crypto)
        {
            _caDer = caDer;
            _host = host;
            _report = report;
        }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();

        public override TlsAuthentication GetAuthentication() => new ProbeAuthentication(this);

        private sealed class ProbeAuthentication : TlsAuthentication
        {
            private readonly ProbeTlsClient _owner;

            public ProbeAuthentication(ProbeTlsClient owner) => _owner = owner;

            public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                var list = serverCertificate.Certificate.GetCertificateList();
                if (list.Length == 0)
                {
                    _owner._report("证书不匹配(对方未提供证书)");
                    throw new TlsFatalAlert(AlertDescription.bad_certificate);
                }
                var leaf = Parser.ReadCertificate(list[0].GetEncoded());
                var ca = Parser.ReadCertificate(_owner._caDer);
                var now = DateTime.UtcNow;
                if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime())
                {
                    _owner._report("证书不匹配(证书已过期)");
                    throw new TlsFatalAlert(AlertDescription.bad_certificate);
                }
                try
                {
                    leaf.Verify(ca.GetPublicKey());
                }
                catch (Exception ex) when (ex is Org.BouncyCastle.Security.InvalidKeyException or
                                               Org.BouncyCastle.Security.SignatureException or
                                               Org.BouncyCastle.Crypto.CryptoException)
                {
                    _owner._report("证书不匹配(证书链校验失败)");
                    throw new TlsFatalAlert(AlertDescription.bad_certificate);
                }
                var dotnetLeaf = new X509Certificate2(leaf.GetEncoded());
                if (!dotnetLeaf.MatchesHostname(_owner._host))
                {
                    _owner._report("证书不匹配(SAN 未覆盖该地址)");
                    throw new TlsFatalAlert(AlertDescription.bad_certificate);
                }
            }

            public TlsCredentials? GetClientCredentials(Org.BouncyCastle.Tls.CertificateRequest certificateRequest) => null;
        }
    }

    public static JsonObject FirewallRule(string programHint = "novel")
    {
        if (!OperatingSystem.IsWindows())
        {
            return new JsonObject
            {
                ["known"] = false,
                ["allow"] = false,
                ["detail"] = "非 Windows,跳过防火墙检查",
                ["profiles"] = new JsonArray(),
            };
        }
        try
        {
            var exe = Path.GetFileName(Environment.ProcessPath ?? "").ToLowerInvariant();
            var matchedProfiles = new SortedSet<string>(StringComparer.Ordinal);
            var matchedApps = new List<string>();
            var exactHit = false;
            using var key = Registry.LocalMachine.OpenSubKey(FirewallKeyPath);
            if (key is not null)
            {
                foreach (var name in key.GetValueNames())
                {
                    string text;
                    try
                    {
                        text = key.GetValue(name)?.ToString() ?? "";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                                   System.Security.SecurityException)
                    {
                        continue;
                    }
                    if (!text.Contains("Dir=In", StringComparison.Ordinal) ||
                        !text.Contains("Action=Allow", StringComparison.Ordinal) ||
                        !text.Contains("Active=TRUE", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var low = text.ToLowerInvariant();
                    if (!low.Contains(programHint, StringComparison.Ordinal)) continue;
                    if (exe.Length > 0 && low.Contains(exe, StringComparison.Ordinal)) exactHit = true;
                    foreach (var part in text.Split('|'))
                    {
                        if (part.StartsWith("Profile=", StringComparison.Ordinal))
                        {
                            foreach (var profile in part[8..].Split(','))
                            {
                                var trimmed = profile.Trim();
                                if (trimmed.Length > 0) matchedProfiles.Add(trimmed);
                            }
                        }
                        else if (part.StartsWith("App=", StringComparison.Ordinal))
                        {
                            matchedApps.Add(Path.GetFileName(part[4..].Trim()));
                        }
                    }
                }
            }

            var allow = matchedApps.Count > 0;
            var profiles = new JsonArray();
            foreach (var profile in matchedProfiles) profiles.Add(profile);
            string detail;
            if (allow)
            {
                var names = string.Join(", ", matchedApps.Distinct().OrderBy(x => x, StringComparer.Ordinal).Take(3));
                detail = $"已放行 {names}";
                if (profiles.Count > 0)
                {
                    detail += $"(配置档 {string.Join("/", matchedProfiles)})";
                }
                if (!exactHit) detail += ";未匹配到当前可执行文件,若仍连不上请重新放行";
            }
            else
            {
                detail = "没有找到本程序的入站放行规则";
            }
            return new JsonObject
            {
                ["known"] = true,
                ["allow"] = allow,
                ["detail"] = detail,
                ["profiles"] = profiles,
                ["exact"] = exactHit,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       System.Security.SecurityException)
        {
            return new JsonObject
            {
                ["known"] = false,
                ["allow"] = false,
                ["detail"] = $"读取防火墙规则失败: {ex.Message}",
                ["profiles"] = new JsonArray(),
            };
        }
    }

    public static JsonObject SshdStatus()
    {
        var info = new JsonObject
        {
            ["platform"] = OperatingSystem.IsWindows() ? "windows" : "linux",
            ["running"] = false,
            ["port"] = 22,
            ["listening"] = false,
            ["password_auth"] = null,
            ["authorized_keys"] = false,
            ["detail"] = "",
        };
        if (OperatingSystem.IsWindows())
        {
            var (_, output) = Run(new[] { "sc", "query", "sshd" }, 3.0);
            var running = output.ToUpperInvariant().Contains("RUNNING", StringComparison.Ordinal);
            info["running"] = running;
            if (!running) info["detail"] = "未检测到运行中的 sshd 服务";
            var programData = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";
            var config = Path.Combine(programData, "ssh", "sshd_config");
            try
            {
                var text = File.ReadAllText(config, Encoding.UTF8);
                foreach (var line in text.Split('\n'))
                {
                    var low = line.Trim().ToLowerInvariant();
                    if (low.StartsWith("port ", StringComparison.Ordinal))
                    {
                        var parts = low.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length > 1 && int.TryParse(parts[1], out var parsedPort)) info["port"] = parsedPort;
                    }
                    else if (low.StartsWith("passwordauthentication", StringComparison.Ordinal))
                    {
                        var parts = low.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        info["password_auth"] = parts.Length == 0 ||
                                                parts[^1] != "no";
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        else
        {
            var (code, output) = Run(new[] { "sh", "-c", "pgrep -x sshd | head -1" }, 3.0);
            info["running"] = code == 0 && output.Trim().Length > 0;
        }

        var port = JsonUtil.Int(info["port"], 22);
        info["listening"] = SelfConnect("127.0.0.1", port, 0.6).Length == 0;

        var home = Environment.GetEnvironmentVariable("USERPROFILE") ??
                   Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var programDataDir = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";
        foreach (var path in new[]
                 {
                     Path.Combine(home, ".ssh", "authorized_keys"),
                     Path.Combine(programDataDir, "ssh", "administrators_authorized_keys"),
                 })
        {
            try
            {
                if (new FileInfo(path).Length > 0)
                {
                    info["authorized_keys"] = true;
                    break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return info;
    }

    public static string SshCommand(int port, string host, string user = "")
    {
        var target = user.Length > 0 ? $"{user}@{host}" : host;
        return $"ssh -N -L {port}:127.0.0.1:{port} {target}";
    }

    public static JsonObject Diagnose(TlsStore tls, int port, bool lanAccess, string bindHost = "",
        string scheme = "http", bool httpsOnly = false)
    {
        var secure = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase);
        var adapters = NetInfo.Adapters(force: true);
        var candidates = NetInfo.Candidates(port, secure ? "https" : "http", force: true);
        var checks = new JsonArray();

        checks.Add(new JsonObject
        {
            ["key"] = "lan_access",
            ["label"] = "局域网访问开关",
            ["status"] = lanAccess ? "ok" : "fail",
            ["detail"] = lanAccess ? "已开启,服务器允许局域网设备接入" : "已关闭,服务器只监听 127.0.0.1,手机无法连入",
            ["hint"] = lanAccess ? "" : "打开「局域网访问」开关后重启应用",
        });

        var wildcard = bindHost is "0.0.0.0" or "::" or "";
        checks.Add(new JsonObject
        {
            ["key"] = "bind",
            ["label"] = "服务器绑定地址",
            ["status"] = wildcard ? "ok" : "fail",
            ["detail"] = $"当前监听 {(bindHost.Length > 0 ? bindHost : "未知")}:{port}" + (wildcard ? "(全部网卡)" : "(仅本机)"),
            ["hint"] = wildcard ? "" : "关闭再开启一次局域网访问,让进程以 0.0.0.0 重新绑定",
        });

        if (secure)
        {
            var tlsStatus = tls.Status();
            var covered = (tlsStatus["hosts"] as JsonArray)?.Select(JsonUtil.Str).ToHashSet(StringComparer.Ordinal)
                          ?? new HashSet<string>(StringComparer.Ordinal);
            var missing = adapters
                .Select(item => item.Ip)
                .Where(ip => !covered.Contains(ip))
                .Distinct()
                .ToList();
            var certExists = JsonUtil.Truthy(tlsStatus["cert_exists"]);
            string status;
            string detail;
            string hint;
            if (!certExists)
            {
                status = "fail";
                detail = "证书还没生成";
                hint = "在设置页重新开启一次 HTTPS,程序会按当前网卡签发证书";
            }
            else if (missing.Count > 0)
            {
                status = "fail";
                detail = $"证书未覆盖当前网卡: {string.Join(", ", missing.Take(3))}";
                hint = "手机连这些地址会报「证书不匹配」;关闭再开启 HTTPS 即可按新地址重签(CA 不变,手机不用重装)";
            }
            else
            {
                status = "ok";
                hint = "";
                var fingerprint = JsonUtil.Str(tlsStatus["fingerprint"]);
                detail = $"已覆盖 {covered.Count} 个地址,指纹 {(fingerprint.Length > 17 ? fingerprint[..17] : fingerprint)}…";
            }
            checks.Add(new JsonObject
            {
                ["key"] = "tls_cert",
                ["label"] = "自签证书覆盖范围",
                ["status"] = status,
                ["detail"] = detail,
                ["hint"] = hint,
            });
        }

        string Probe(string host, int probePort) =>
            secure ? TlsSelfConnect(host, probePort, tls.CaCertPath, 1.5) : SelfConnect(host, probePort);

        var loopError = Probe("127.0.0.1", port);
        checks.Add(new JsonObject
        {
            ["key"] = "loopback",
            ["label"] = "本机回环连通",
            ["status"] = loopError.Length == 0 ? "ok" : "fail",
            ["detail"] = loopError.Length == 0 ? $"127.0.0.1:{port} 可连接" : $"127.0.0.1:{port} {loopError}",
            ["hint"] = loopError.Length == 0 ? "" : "服务未真正启动,或端口被占用",
        });

        var nicFailed = false;
        foreach (var node in candidates)
        {
            if (node is not JsonObject item) continue;
            var ip = JsonUtil.Str(item["ip"]);
            var url = JsonUtil.Str(item["url"]);
            var label = JsonUtil.Str(item["label"]);
            var error = Probe(ip, port);
            if (error.Length > 0) nicFailed = true;
            checks.Add(new JsonObject
            {
                ["key"] = $"nic:{ip}",
                ["label"] = $"{label} {ip}",
                ["status"] = error.Length == 0 ? "ok" : "fail",
                ["detail"] = error.Length == 0 ? $"{url} 可连接" : $"{url} {error}",
                ["hint"] = error.Length == 0 ? "" : "该网卡未绑定(检查局域网开关)或被防火墙拦截",
                ["recommended"] = JsonUtil.Truthy(item["recommended"]),
            });
        }

        var firewall = FirewallRule();
        string fwStatus;
        string fwHint;
        if (JsonUtil.Truthy(firewall["known"]) && JsonUtil.Truthy(firewall["allow"]))
        {
            fwStatus = "ok";
            fwHint = "";
        }
        else if (JsonUtil.Truthy(firewall["known"]))
        {
            fwStatus = nicFailed ? "warn" : "ok";
            fwHint = "若手机仍连不上,可能是防火墙拦截。以管理员身份执行:\n" +
                     "netsh advfirewall firewall add rule name=\"NovelCrawler\" " +
                     "dir=in action=allow program=\"<程序路径>\" enable=yes profile=any";
        }
        else
        {
            fwStatus = "warn";
            fwHint = "无法确认防火墙状态;若手机连不上,先用上面的命令放行";
        }
        checks.Add(new JsonObject
        {
            ["key"] = "firewall",
            ["label"] = "防火墙入站规则",
            ["status"] = fwStatus,
            ["detail"] = JsonUtil.Str(firewall["detail"]),
            ["hint"] = fwHint,
        });

        var ssh = SshdStatus();
        var sshReady = JsonUtil.Truthy(ssh["running"]) && JsonUtil.Truthy(ssh["listening"]);
        checks.Add(new JsonObject
        {
            ["key"] = "sshd",
            ["label"] = "SSH 服务端(加密通道用)",
            ["status"] = sshReady ? "ok" : "warn",
            ["detail"] = sshReady
                ? $"运行中,监听 {JsonUtil.Int(ssh["port"], 22)}"
                : (JsonUtil.Truthy(ssh["running"]) ? "服务在跑但端口未监听" : "未运行"),
            ["hint"] = sshReady ? "" : "仅在需要加密转发时才要求",
        });

        var ok = checks.OfType<JsonObject>().All(check => JsonUtil.Str(check["status"]) != "fail");
        var primary = candidates.OfType<JsonObject>().Select(item => JsonUtil.Str(item["ip"])).FirstOrDefault()
                      ?? NetInfo.BestIp();
        if (primary.Length == 0) primary = "127.0.0.1";
        var user = Environment.GetEnvironmentVariable("USERNAME") ??
                   Environment.GetEnvironmentVariable("USER") ?? "";
        return new JsonObject
        {
            ["ok"] = ok,
            ["port"] = port,
            ["lan_access"] = lanAccess,
            ["bind_host"] = bindHost,
            ["scheme"] = secure ? "https" : "http",
            ["secure"] = secure,
            ["https_only"] = httpsOnly,
            ["checks"] = checks,
            ["candidates"] = candidates,
            ["ssh"] = ssh,
            ["ssh_command"] = SshCommand(port, primary, user),
            ["ssh_host"] = primary,
        };
    }

    public static JsonObject AllowFirewall(int port = 0)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["needs_admin"] = false,
                ["error"] = "仅支持 Windows",
            };
        }
        var exe = Environment.ProcessPath ?? "";
        if (exe.Length == 0)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["needs_admin"] = false,
                ["error"] = "取不到程序路径",
            };
        }
        var (code, output) = Run(new[]
        {
            "netsh", "advfirewall", "firewall", "add", "rule",
            "name=NovelCrawler", "dir=in", "action=allow",
            $"program={exe}", "enable=yes", "profile=any",
        }, 15.0);
        if (code == 0)
        {
            if (port > 0)
            {
                Run(new[]
                {
                    "netsh", "advfirewall", "firewall", "add", "rule",
                    $"name=NovelCrawler-{port}", "dir=in", "action=allow",
                    "protocol=TCP", $"localport={port}", "profile=any",
                }, 15.0);
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["needs_admin"] = false,
                ["detail"] = port > 0 ? $"已放行(程序 + 端口 {port})" : "已放行(专用+公用网络)",
            };
        }
        if (code == 5 || output.Contains("需要提升", StringComparison.Ordinal) ||
            output.Contains("requires elevation", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["needs_admin"] = true,
                ["error"] = "需要管理员权限:请以管理员身份重启本程序后再点一次",
            };
        }
        var trimmed = output.Trim();
        return new JsonObject
        {
            ["ok"] = false,
            ["needs_admin"] = false,
            ["error"] = trimmed.Length > 0 ? Truncate(trimmed, 200) : "未知错误",
        };
    }

    private static (int Code, string Output) Run(IReadOnlyList<string> args, double timeoutSeconds)
    {
        try
        {
            var startInfo = new ProcessStartInfo(args[0])
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            for (var i = 1; i < args.Count; i++) startInfo.ArgumentList.Add(args[i]);
            using var process = Process.Start(startInfo);
            if (process is null) return (-1, "无法启动进程");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)(timeoutSeconds * 1000)))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception)
                {
                }
                return (-1, "执行超时");
            }
            return (process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or
                                       IOException)
        {
            return (-1, Truncate(ex.Message, 120));
        }
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];
}