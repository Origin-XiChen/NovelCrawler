using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace NovelCrawler.Host;

internal sealed class BackendProcess : IDisposable
{
    private readonly Process _process;

    public Uri BaseUri { get; }

    private BackendProcess(Process process, Uri baseUri)
    {
        _process = process;
        BaseUri = baseUri;
    }

    public static BackendProcess? TryStart(string repoRoot, string dataDir, string logDir, string? pythonPath)
    {
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, "backend.log");
        var script = Path.Combine(repoRoot, "gui_server.py");
        var port = GetFreePort();

        var candidates = new List<(string FileName, string? Script, string WorkingDirectory)>();
        var packaged = Path.Combine(AppContext.BaseDirectory, "backend", "NovelCrawlerBackend.exe");
        if (File.Exists(packaged))
        {
            candidates.Add((packaged, null, Path.GetDirectoryName(packaged)!));
        }

        foreach (var python in Candidates(repoRoot, pythonPath))
        {
            candidates.Add((python, script, repoRoot));
        }

        foreach (var (fileName, scriptPath, workingDirectory) in candidates)
        {
            Process? process = null;
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                if (scriptPath is not null)
                {
                    startInfo.ArgumentList.Add(scriptPath);
                }

                startInfo.ArgumentList.Add("--port");
                startInfo.ArgumentList.Add(port.ToString());
                if (scriptPath is not null)
                {
                    startInfo.ArgumentList.Add("--host");
                    startInfo.ArgumentList.Add("127.0.0.1");
                }

                startInfo.Environment["NOVEL_DATA_DIR"] = dataDir;
                startInfo.Environment["NOVEL_LOG_FILE"] = logPath;
                startInfo.Environment["PYTHONUTF8"] = "1";

                process = Process.Start(startInfo);
                if (process is null) continue;

                var baseUri = new Uri($"http://127.0.0.1:{port}/");
                if (WaitForPing(baseUri, process, TimeSpan.FromSeconds(60)))
                {
                    AppendLog(logPath, $"[host] backend started: {fileName} pid={process.Id} port={port}");
                    return new BackendProcess(process, baseUri);
                }

                Kill(process);
            }
            catch (Exception ex)
            {
                AppendLog(logPath, $"[host] backend start failed ({fileName}): {ex.Message}");
                if (process is not null) Kill(process);
            }
        }

        AppendLog(logPath, "[host] backend not started; static host will run without API proxy");
        return null;
    }

    public void Dispose()
    {
        Kill(_process);
    }

    private static IEnumerable<string> Candidates(string repoRoot, string? pythonPath)
    {
        if (!string.IsNullOrWhiteSpace(pythonPath)) yield return pythonPath;
        var configured = Environment.GetEnvironmentVariable("NOVEL_PYTHON");
        if (!string.IsNullOrWhiteSpace(configured)) yield return configured;

        var bundled = Path.Combine(repoRoot, "bundle314", "Scripts", "python.exe");
        if (File.Exists(bundled)) yield return bundled;

        var venv = Path.Combine(repoRoot, ".venv", "Scripts", "python.exe");
        if (File.Exists(venv)) yield return venv;

        yield return "python";
    }

    private static bool WaitForPing(Uri baseUri, Process process, TimeSpan timeout)
    {
        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited) return false;
            try
            {
                using var response = client.GetAsync(new Uri(baseUri, "api/ping")).GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode) return true;
            }
            catch
            {
            }

            Thread.Sleep(250);
        }

        return false;
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch
        {
        }

        process.Dispose();
    }

    private static void AppendLog(string path, string line)
    {
        try
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
        catch
        {
        }
    }
}
