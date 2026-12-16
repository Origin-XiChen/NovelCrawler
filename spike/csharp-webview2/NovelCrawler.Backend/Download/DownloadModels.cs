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
    /// <summary>章节间隔为「自动」时启用自适应限速（成功提速、限流/失败降速）。</summary>
    public bool Adaptive { get; set; }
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

/// <summary>一次章节下载的结果：成功/失败章节与总章数，供书架断点状态使用。</summary>
public sealed class DownloadOutcome
{
    public string OutPath { get; init; } = "";
    public int Total { get; init; }
    public int Written { get; init; }
    public int Start { get; init; }
    public int End { get; init; }
    public List<int> Failed { get; init; } = new();
    public List<string> FailedTitles { get; init; } = new();
}