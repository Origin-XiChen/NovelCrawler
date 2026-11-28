namespace NovelCrawler.Backend;

public sealed class BackendPaths
{
    public string DataDir { get; }
    public string DefaultOut { get; }
    public string NovelOutDir { get; }
    public string ConfigPath { get; }
    public string ShelfPath { get; }
    public string ProgressPath { get; }
    public string NotesPath { get; }

    public BackendPaths(string dataDir)
    {
        DataDir = Path.GetFullPath(dataDir);
        DefaultOut = Path.Combine(DataDir, "downloads");
        NovelOutDir = Path.Combine(DefaultOut, "novel");
        ConfigPath = Path.Combine(DataDir, "config.json");
        ShelfPath = Path.Combine(DataDir, "bookshelf.json");
        ProgressPath = Path.Combine(DataDir, "reading_progress.json");
        NotesPath = Path.Combine(DataDir, "notes.json");
        Directory.CreateDirectory(DataDir);
    }
}