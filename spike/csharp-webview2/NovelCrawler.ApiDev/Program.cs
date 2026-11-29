using NovelCrawler.Backend;

string? dataDir = null;
string? appVersion = null;
string? webRoot = null;
var port = 18765;
var lan = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--data-dir":
            dataDir = args[++i];
            break;
        case "--port":
            port = int.Parse(args[++i]);
            break;
        case "--app-version":
            appVersion = args[++i];
            break;
        case "--web-root":
            webRoot = args[++i];
            break;
        case "--lan":
            lan = true;
            break;
        default:
            Console.Error.WriteLine($"未知参数：{args[i]}");
            return 2;
    }
}

dataDir ??= Path.Combine(Path.GetTempPath(), "novelcrawler-api-dev");
var info = new BackendInfo
{
    AppVersion = appVersion ?? "",
    WebRoot = webRoot ?? "",
};
await using var server = await ApiServer.StartAsync(dataDir, port, loopbackOnly: !lan, info: info,
    httpBindHost: lan ? "0.0.0.0" : "127.0.0.1");
Console.WriteLine($"listening http://{(lan ? "0.0.0.0" : "127.0.0.1")}:{port} data={Path.GetFullPath(dataDir)}");
await Task.Delay(Timeout.InfiniteTimeSpan);
return 0;