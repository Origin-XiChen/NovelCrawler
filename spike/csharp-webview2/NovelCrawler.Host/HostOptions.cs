namespace NovelCrawler.Host;

internal sealed class HostOptions
{
    public string? WebRoot { get; private init; }
    public string? BackendUrl { get; private init; }
    public string? UserDataDir { get; private init; }
    public string? PythonPath { get; private init; }
    public int? DevToolsPort { get; private init; }
    public bool NoBackend { get; private init; }

    public static HostOptions Parse(string[] args)
    {
        string? webRoot = null, backendUrl = null, userDataDir = null, pythonPath = null;
        int? devToolsPort = null;
        var noBackend = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--web-root":
                    webRoot = Next(args, ref i);
                    break;
                case "--backend":
                    backendUrl = Next(args, ref i);
                    break;
                case "--data-dir":
                case "--user-data-dir":
                    userDataDir = Next(args, ref i);
                    break;
                case "--python":
                    pythonPath = Next(args, ref i);
                    break;
                case "--devtools-port":
                    devToolsPort = int.Parse(Next(args, ref i));
                    break;
                case "--no-backend":
                    noBackend = true;
                    break;
                default:
                    throw new ArgumentException($"未知参数：{args[i]}");
            }
        }

        return new HostOptions
        {
            WebRoot = webRoot,
            BackendUrl = backendUrl,
            UserDataDir = userDataDir,
            PythonPath = pythonPath,
            DevToolsPort = devToolsPort,
            NoBackend = noBackend,
        };
    }

    private static string Next(string[] args, ref int i)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"参数 {args[i]} 缺少值");
        return args[++i];
    }
}
