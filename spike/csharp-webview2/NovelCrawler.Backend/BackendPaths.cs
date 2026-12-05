namespace NovelCrawler.Backend;

public sealed class BackendPaths
{
    public string DataDir { get; }
    public string DefaultOut { get; }
    public string NovelOutDir { get; }
    public string ComicOutDir { get; }
    public string ConfigPath { get; }
    public string ShelfPath { get; }
    public string ProgressPath { get; }
    public string NotesPath { get; }
    public string ComicShelfPath { get; }
    public string ComicSubsPath { get; }
    public string ComicCustomSourcesPath { get; }
    public string ComicBaseOverridesPath { get; }
    public string VerifyPath { get; }
    public string VerifyPendingPath { get; }
    public string OpdsCookiesPath { get; }
    public string SubscriptionsPath { get; }
    public string CandidatesPath { get; }
    public string TlsDir { get; }
    public string CaCertPath { get; }
    public string CaKeyPath { get; }
    public string ServerCertPath { get; }
    public string ServerKeyPath { get; }
    public string TlsMetaPath { get; }
    public string SshdDir { get; }
    public string SshdHostKeyPath { get; }

    public BackendPaths(string dataDir)
    {
        DataDir = Path.GetFullPath(dataDir);
        DefaultOut = Path.Combine(DataDir, "downloads");
        NovelOutDir = Path.Combine(DefaultOut, "novel");
        ComicOutDir = Path.Combine(DefaultOut, "comic");
        ConfigPath = Path.Combine(DataDir, "config.json");
        ShelfPath = Path.Combine(DataDir, "bookshelf.json");
        ProgressPath = Path.Combine(DataDir, "reading_progress.json");
        NotesPath = Path.Combine(DataDir, "notes.json");
        ComicShelfPath = Path.Combine(DataDir, "comic_shelf.json");
        ComicSubsPath = Path.Combine(DataDir, "comic_subs.json");
        ComicCustomSourcesPath = Path.Combine(DataDir, "comic_sources_custom.json");
        ComicBaseOverridesPath = Path.Combine(DataDir, "comic_base_overrides.json");
        VerifyPath = Path.Combine(DataDir, "verify_cookies.json");
        VerifyPendingPath = Path.Combine(DataDir, "verify_pending.json");
        OpdsCookiesPath = Path.Combine(DataDir, "opds_cookies.json");
        SubscriptionsPath = Path.Combine(DataDir, "subscriptions.json");
        CandidatesPath = Path.Combine(DataDir, "source_candidates.json");
        TlsDir = Path.Combine(DataDir, "tls");
        CaCertPath = Path.Combine(TlsDir, "ca.crt");
        CaKeyPath = Path.Combine(TlsDir, "ca.key");
        ServerCertPath = Path.Combine(TlsDir, "server.crt");
        ServerKeyPath = Path.Combine(TlsDir, "server.key");
        TlsMetaPath = Path.Combine(TlsDir, "meta.json");
        SshdDir = Path.Combine(DataDir, "sshd");
        SshdHostKeyPath = Path.Combine(SshdDir, "host_rsa");
        Directory.CreateDirectory(DataDir);
    }
}