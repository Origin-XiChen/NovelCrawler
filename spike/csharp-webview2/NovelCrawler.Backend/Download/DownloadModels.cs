namespace NovelCrawler.Backend.Download;

public sealed class DownloadBook
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Source { get; set; } = "";
    public string Cover { get; set; } = "";
    public string Desc { get; set; } = "";
}

public sealed class Chapter
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
}

public sealed class DownloadOptions
{
    public string OutDir { get; set; } = "downloads";
    public int Start { get; set; } = 1;
    public int? End { get; set; }
    public double Delay { get; set; } = 1.2;
    public string Format { get; set; } = "txt";
    public int Workers { get; set; } = 1;
}

public sealed class DownloadCancelledException : Exception
{
    public DownloadCancelledException(string message) : base(message)
    {
    }
}

public sealed class DownloadFailureException : Exception
{
    public DownloadFailureException(string message) : base(message)
    {
    }
}