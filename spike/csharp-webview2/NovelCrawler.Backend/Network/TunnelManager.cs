using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Network;

/// <summary>内网穿透客户端守护（对齐 novel/tunnel.py）：拉起第三方客户端、抓公网地址、退出后退避重启。</summary>
public sealed class TunnelManager : IDisposable
{
    public const string DefaultUrlRegex =
        "(?:https?://[a-zA-Z0-9][a-zA-Z0-9._-]*\\.[a-zA-Z]{2,}(?::\\d{1,5})?(?:/[^\\s\\\"']*)?)";

    private const int LogLimit = 300;
    private const int LogTail = 120;
    private const int RestartDelayMs = 3000;

    private static readonly string[] VendorHosts =
    {
        "cpolar.com", "cpolar.cn", "cpolar.io",
        "natapp.cn", "natapp.cc",
        "ngrok.com", "ngrok.io", "ngrok.app", "ngrok.dev",
        "github.com", "gitee.com", "frp.io", "gofrp.org",
        "localhost.run", "pinggy.io",
    };

    private static readonly string[] UrlKeywords =
    {
        "http", "url=", "established", "tunnel", "proxy", "https://",
        "forwarding", "traffic",
    };

    /// <summary>模块级日志（与 Python 一致：跨启停累积，只保留末 300 行）。</summary>
    private static readonly Queue<string> LogLines = new();

    // 免注册 SSH 临时隧道预设；顺序即尝试顺序
    private static readonly (string Name, string Args)[] SshPresets =
    {
        ("pinggy.io",
            "-o StrictHostKeyChecking=no -o BatchMode=yes -o ServerAliveInterval=15 " +
            "-o ConnectTimeout=10 -R 80:localhost:{port} a.pinggy.io"),
        ("serveo.net",
            "-o StrictHostKeyChecking=no -o BatchMode=yes -o ServerAliveInterval=15 " +
            "-o ConnectTimeout=10 -R 80:localhost:{port} serveo.net"),
        ("localhost.run",
            "-o StrictHostKeyChecking=no -o BatchMode=yes -o ServerAliveInterval=15 " +
            "-o ConnectTimeout=10 -R 80:localhost:{port} no-ssh-key@localhost.run"),
    };

    public static readonly JsonObject Providers = new()
    {
        ["sakura"] = new JsonObject
        {
            ["label"] = "樱花穿透",
            ["exe_hint"] = new JsonArray("SakuraFrpLauncher.exe", "frpc.exe"),
            ["args_hint"] = "-f <访问密钥>:<隧道ID>   （樱花 frpc 客户端）",
            ["url_keys"] = new JsonArray("natfrp.com", "natfrp.cloud", "frp.one"),
        },
        ["cpolar"] = new JsonObject
        {
            ["label"] = "cpolar",
            ["exe_hint"] = new JsonArray("cpolar.exe"),
            ["args_hint"] = "authtoken <令牌>  tcp <端口>",
            ["url_keys"] = new JsonArray("cpolar.top", "cpolar.cn", "cpolar.io"),
        },
        ["natapp"] = new JsonObject
        {
            ["label"] = "natapp",
            ["exe_hint"] = new JsonArray("natapp.exe"),
            ["args_hint"] = "-authtoken=<令牌> -log=stdout",
            ["url_keys"] = new JsonArray("natappfree.cc", "natapp.cc"),
        },
        ["frp"] = new JsonObject
        {
            ["label"] = "frp 自建",
            ["exe_hint"] = new JsonArray("frpc.exe"),
            ["args_hint"] = "-c <配置文件路径>",
            ["url_keys"] = new JsonArray(),
        },
        ["custom"] = new JsonObject
        {
            ["label"] = "自定义",
            ["exe_hint"] = new JsonArray(),
            ["args_hint"] = "任意命令行参数",
            ["url_keys"] = new JsonArray(),
        },
    };

    private readonly object _gate = new();
    private Process? _proc;
    private string _url = "";
    private bool _running;
    private bool _wanted;
    private int _restartCount;
    private double _startedAt;
    private string _cmd = "";
    private List<string> _args = new();
    private string _urlRegex = DefaultUrlRegex;
    private long _gen;

    // ---------------- 对外接口 ----------------
    public JsonObject Start(string cmd, IEnumerable<string>? args = null, string urlRegex = "")
    {
        cmd = (cmd ?? "").Trim();
        if (cmd.Length == 0)
        {
            return Fail("未填写隧道客户端路径(如 natapp.exe / cpolar.exe / frpc.exe)");
        }
        if (!File.Exists(cmd))
        {
            return Fail($"找不到客户端: {cmd}");
        }
        lock (_gate)
        {
            if (_proc is not null && !HasExited(_proc))
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["running"] = true,
                    ["url"] = _url,
                    ["error"] = "隧道已在运行",
                };
            }
            _cmd = cmd;
            _args = args?.ToList() ?? new List<string>();
            if (!string.IsNullOrWhiteSpace(urlRegex))
            {
                try
                {
                    _ = new Regex(urlRegex);
                    _urlRegex = urlRegex.Trim();
                }
                catch (ArgumentException)
                {
                    _urlRegex = DefaultUrlRegex;
                }
            }
            _wanted = true;
            _gen++;
            _url = "";
            _restartCount = 0;
            var (ok, err) = Spawn();
            if (!ok)
            {
                _wanted = false;
                return Fail(err);
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["running"] = true,
                ["url"] = "",
                ["pid"] = _proc!.Id,
            };
        }
    }

    public JsonObject Stop()
    {
        Process? proc;
        lock (_gate)
        {
            _wanted = false;
            _gen++;
            proc = _proc;
            _proc = null;
            _url = "";
            _running = false;
        }
        if (proc is not null)
        {
            try
            {
                proc.Kill();
            }
            catch (Exception)
            {
            }
            try
            {
                if (!proc.WaitForExit(5000))
                {
                    try
                    {
                        proc.Kill();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
            try
            {
                proc.Dispose();
            }
            catch (Exception)
            {
            }
        }
        return new JsonObject { ["ok"] = true, ["running"] = false };
    }

    public JsonObject Status()
    {
        lock (_gate)
        {
            var proc = _proc;
            var alive = proc is not null && !HasExited(proc);
            if (!alive && _running) _running = false;
            var args = new JsonArray();
            foreach (var arg in _args) args.Add(arg);
            var tail = new JsonArray();
            lock (LogLines)
            {
                foreach (var line in LogLines.Skip(Math.Max(0, LogLines.Count - LogTail))) tail.Add(line);
            }
            return new JsonObject
            {
                ["running"] = alive,
                ["url"] = _url,
                ["cmd"] = _cmd,
                ["args"] = args,
                ["pid"] = alive ? proc!.Id : null,
                ["restart_count"] = _restartCount,
                ["uptime"] = _running ? Math.Round(NowSeconds() - _startedAt, 1) : 0,
                ["log_tail"] = tail,
                ["config"] = new JsonObject
                {
                    ["cmd"] = _cmd,
                    ["args"] = args.DeepClone(),
                    ["url_regex"] = _urlRegex,
                },
            };
        }
    }

    public void Dispose() => Stop();

    // ---------------- 内部 ----------------
    private static JsonObject Fail(string error) => new() { ["ok"] = false, ["error"] = error };

    private static bool HasExited(Process proc)
    {
        try
        {
            return proc.HasExited;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static double NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static void AddLine(string line)
    {
        lock (LogLines)
        {
            LogLines.Enqueue(line);
            while (LogLines.Count > LogLimit) LogLines.Dequeue();
        }
    }

    private (bool Ok, string Error) Spawn()
    {
        Process proc;
        try
        {
            var info = new ProcessStartInfo(_cmd)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            foreach (var arg in _args) info.ArgumentList.Add(arg);
            proc = new Process { StartInfo = info };
            if (!proc.Start()) throw new InvalidOperationException("进程未能启动");
            try
            {
                proc.StandardInput.Close();
            }
            catch (Exception)
            {
            }
        }
        catch (Exception ex)
        {
            _proc = null;
            return (false, $"启动失败: {ex.Message}");
        }
        _proc = proc;
        _running = true;
        _startedAt = NowSeconds();
        var joined = string.Join(" ", _args);
        AddLine($"[tunnel] 已启动: {_cmd} {joined} (pid={proc.Id})");
        var gen = _gen;
        _ = Task.Run(() => ReadProcess(proc, gen));
        return (true, "");
    }

    private void ReadProcess(Process proc, long gen)
    {
        var outTask = Task.Run(() => Pump(proc.StandardOutput));
        var errTask = Task.Run(() => Pump(proc.StandardError));
        try
        {
            proc.WaitForExit();
        }
        catch (Exception)
        {
        }
        try
        {
            Task.WaitAll(new[] { outTask, errTask }, 5000);
        }
        catch (Exception)
        {
        }
        OnExit(proc, gen);
        try
        {
            proc.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private void Pump(StreamReader reader)
    {
        try
        {
            while (true)
            {
                var raw = reader.ReadLine();
                if (raw is null) break;
                var line = raw.TrimEnd();
                if (line.Length == 0) continue;
                AddLine(line);
                ExtractUrl(line);
            }
        }
        catch (Exception)
        {
        }
    }

    private void OnExit(Process proc, long gen)
    {
        bool wanted;
        lock (_gate)
        {
            if (ReferenceEquals(_proc, proc))
            {
                _running = false;
                _proc = null;
            }
            wanted = _wanted && _gen == gen;
        }
        if (!wanted) return;
        AddLine("[tunnel] 客户端退出,3 秒后自动重启...");
        Thread.Sleep(RestartDelayMs);
        lock (_gate)
        {
            if (_wanted && _gen == gen)
            {
                _restartCount++;
                _url = "";
                var (ok, err) = Spawn();
                if (!ok) AddLine($"[tunnel] 重启失败: {err}");
            }
        }
    }

    private void ExtractUrl(string line)
    {
        var low = line.ToLowerInvariant();
        if (!UrlKeywords.Any(low.Contains)) return;
        Match match;
        try
        {
            match = Regex.Match(line, _urlRegex);
        }
        catch (ArgumentException)
        {
            return;
        }
        if (!match.Success) return;
        var url = match.Value.TrimEnd('/');
        if (url.StartsWith("http://127.", StringComparison.Ordinal) ||
            url.StartsWith("http://localhost", StringComparison.Ordinal) ||
            url.StartsWith("https://localhost", StringComparison.Ordinal))
        {
            return;
        }
        if (IsVendorUrl(url)) return;
        lock (_gate)
        {
            if (low.Contains("forwarding") || low.Contains("traffic"))
            {
                if (_url != url)
                {
                    _url = url;
                    AddLine($"[tunnel] 获取到公网地址: {url}");
                }
            }
            else if (_url.Length == 0)
            {
                _url = url;
                AddLine($"[tunnel] 获取到公网地址: {url}");
            }
        }
    }

    private static bool IsVendorUrl(string url)
    {
        string host;
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            host = uri.Host.ToLowerInvariant().TrimEnd('.');
        }
        catch (Exception)
        {
            return false;
        }
        if (host.Length == 0) return false;
        return VendorHosts.Any(v => host == v || host.EndsWith("." + v, StringComparison.Ordinal));
    }

    // ---------------- 免注册 SSH 预设 ----------------
    public static List<(string Name, string Cmd, string Args)> GetSshPresets(int port)
    {
        var ssh = ResolveSsh();
        var result = new List<(string, string, string)>();
        foreach (var (name, args) in SshPresets)
        {
            result.Add((name, ssh, args.Replace("{port}", port.ToString())));
        }
        return result;
    }

    private static string ResolveSsh()
    {
        var path = FindOnPath("ssh");
        if (path.Length == 0)
        {
            var root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
            var candidate = Path.Combine(root, "System32", "OpenSSH", "ssh.exe");
            if (File.Exists(candidate)) path = candidate;
        }
        return path.Length > 0 ? path : "ssh";
    }

    private static string FindOnPath(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dirPath = dir.Trim().Trim('"');
            if (dirPath.Length == 0) continue;
            foreach (var ext in exts)
            {
                foreach (var candidateName in new[] { name, name + ext.ToLowerInvariant() })
                {
                    try
                    {
                        var candidate = Path.Combine(dirPath, candidateName);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
        return "";
    }

    // ---------------- 参数拆分 ----------------
    /// <summary>等价 Python shlex.split(posix=False)：引号包裹的整段保留引号，其余按空白切分。</summary>
    public static List<string> ParseArgs(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return new List<string>();
        var result = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) break;
            var start = i;
            if (text[i] is '"' or '\'')
            {
                var quote = text[i];
                i++;
                while (i < text.Length && text[i] != quote) i++;
                if (i >= text.Length)
                {
                    // 与 shlex 一致：引号未闭合时整体退化为空白切分
                    return text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
                }
                i++;
                result.Add(text[start..i]);
            }
            else
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                result.Add(text[start..i]);
            }
        }
        return result;
    }

    // ---------------- 客户端扫描 ----------------
    private static IEnumerable<string> SearchDirs()
    {
        yield return Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Programs");
        yield return Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%");
        yield return Environment.ExpandEnvironmentVariables(@"%PROGRAMFILES%");
        yield return Environment.ExpandEnvironmentVariables(@"%PROGRAMFILES(X86)%");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0)
        {
            yield return Path.Combine(home, "Downloads");
            yield return Path.Combine(home, "Desktop");
        }
    }

    public static JsonArray DetectClients(int limit = 12)
    {
        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, node) in Providers)
        {
            if (node is not JsonObject info || info["exe_hint"] is not JsonArray hints) continue;
            foreach (var hint in hints)
            {
                var exe = JsonUtil.Str(hint);
                if (exe.Length > 0) wanted[exe] = key;
            }
        }
        var found = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var baseDir in SearchDirs())
        {
            if (baseDir.Length == 0 || !Directory.Exists(baseDir)) continue;
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(baseDir);
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var path in entries)
            {
                var name = Path.GetFileName(path);
                if (File.Exists(path))
                {
                    if (wanted.TryGetValue(name, out var key) && seen.Add(path))
                    {
                        found.Add(new JsonObject
                        {
                            ["path"] = path,
                            ["name"] = name,
                            ["provider"] = key,
                        });
                    }
                }
                else if (Directory.Exists(path))
                {
                    foreach (var sub in new[] { "", "bin" })
                    {
                        var dir = sub.Length == 0 ? path : Path.Combine(path, sub);
                        string[] files;
                        try
                        {
                            files = Directory.GetFileSystemEntries(dir);
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        foreach (var full in files)
                        {
                            var fn = Path.GetFileName(full);
                            if (!wanted.TryGetValue(fn, out var key)) continue;
                            if (!seen.Add(full) || !File.Exists(full)) continue;
                            found.Add(new JsonObject
                            {
                                ["path"] = full,
                                ["name"] = fn,
                                ["provider"] = key,
                            });
                        }
                    }
                }
                if (found.Count >= limit) return found;
            }
        }
        return found;
    }
}