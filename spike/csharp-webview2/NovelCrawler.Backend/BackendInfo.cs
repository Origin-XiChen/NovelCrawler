namespace NovelCrawler.Backend;

/// <summary>宿主注入的运行时信息：版本号与 Web 根目录（手机 ping 的 version/mobile_build 来源）。</summary>
public sealed class BackendInfo
{
    public string AppVersion { get; init; } = "";
    public string WebRoot { get; init; } = "";
}