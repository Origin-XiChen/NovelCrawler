using NovelCrawler.Backend;

string? dataDir = null;
var port = 18765;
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
        default:
            Console.Error.WriteLine($"未知参数：{args[i]}");
            return 2;
    }
}

dataDir ??= Path.Combine(Path.GetTempPath(), "novelcrawler-api-dev");
await using var server = await ApiServer.StartAsync(dataDir, port);
Console.WriteLine($"listening http://127.0.0.1:{port} data={Path.GetFullPath(dataDir)}");
await Task.Delay(Timeout.InfiniteTimeSpan);
return 0;