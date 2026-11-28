using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace NovelCrawler.Backend.Mobile;

/// <summary>手机暂存区上传被拒绝（400 语义，对应 Python 的 ValueError 分支）。</summary>
public sealed class MobileSyncRejectedException : Exception
{
    public MobileSyncRejectedException(string message) : base(message)
    {
    }
}

/// <summary>手机 → 电脑的书本回传（与 novel/mobile_sync.py 同语义）。</summary>
public sealed class MobileSync
{
    private const long MaxUpload = 1024L * 1024 * 1024;
    private const int Chunk = 256 * 1024;
    private const string TmpSuffix = ".part";
    private const string BadChars = "<>:\"/\\|?*";

    private readonly object _gate = new();
    private readonly BackendPaths _paths;
    private readonly Download.BookFiles _files;

    public MobileSync(BackendPaths paths, Download.BookFiles files)
    {
        _paths = paths;
        _files = files;
    }

    private string InboxDir()
    {
        var dir = Path.Combine(_paths.DataDir, "mobile_imports");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string StatePath => Path.Combine(_paths.DataDir, "mobile_imports", "_state.json");

    public static string SafeName(string? raw)
    {
        var name = Path.GetFileName((raw ?? "").Replace('\\', '/')).Trim();
        var cleaned = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch >= ' ' && !BadChars.Contains(ch)) cleaned.Append(ch);
        }
        name = cleaned.ToString();
        if (name.Length == 0 || name.StartsWith('.') ||
            (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
             !name.EndsWith(".epub", StringComparison.OrdinalIgnoreCase)))
        {
            return "";
        }
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        if (stem.Length > 150) name = stem[..150] + ext;
        return name;
    }

    private JsonObject LoadState()
    {
        lock (_gate) return JsonFiles.ReadObject(StatePath);
    }

    private void SaveState(JsonObject state)
    {
        lock (_gate)
        {
            InboxDir();
            JsonFiles.Write(StatePath, state, indented: false);
        }
    }

    public static JsonObject PublicState(JsonObject state) => new()
    {
        ["requested"] = JsonUtil.Truthy(state["requested"]),
        ["requested_at"] = JsonUtil.Int(state["requested_at"]),
        ["done_at"] = JsonUtil.Int(state["done_at"]),
    };

    public JsonObject CurrentState()
    {
        lock (_gate) return PublicState(JsonFiles.ReadObject(StatePath));
    }

    public JsonObject RequestSync(string sid)
    {
        lock (_gate)
        {
            var state = JsonFiles.ReadObject(StatePath);
            state["requested"] = true;
            state["requested_at"] = (long)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
            state["done_at"] = 0;
            state["sid"] = sid ?? "";
            SaveState(state);
            return PublicState(state);
        }
    }

    public JsonObject Acknowledge()
    {
        lock (_gate)
        {
            var state = JsonFiles.ReadObject(StatePath);
            state["requested"] = false;
            state["done_at"] = (long)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
            SaveState(state);
            return PublicState(state);
        }
    }

    public JsonArray ListFiles()
    {
        var root = InboxDir();
        var items = new List<(string Name, long Size, long Mtime)>();
        string[] names;
        try
        {
            names = Directory.GetFiles(root)
                .Select(Path.GetFileName)
                .Where(name => name is not null)
                .Select(name => name!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }
        catch (IOException)
        {
            return new JsonArray();
        }
        foreach (var name in names)
        {
            if (name.StartsWith('_') || name.EndsWith(TmpSuffix, StringComparison.Ordinal)) continue;
            try
            {
                var info = new FileInfo(Path.Combine(root, name));
                if (!info.Exists) continue;
                items.Add((name, info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds()));
            }
            catch (IOException)
            {
            }
        }
        var sorted = items
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .OrderByDescending(item => item.Mtime)
            .ToList();
        var result = new JsonArray();
        foreach (var item in sorted)
        {
            result.Add(new JsonObject
            {
                ["name"] = item.Name,
                ["size"] = item.Size,
                ["mtime"] = item.Mtime,
            });
        }
        return result;
    }

    public async Task<(string Name, long Size)> ReceiveAsync(Stream body, long length, string rawName,
        CancellationToken token = default)
    {
        var name = SafeName(rawName);
        if (name.Length == 0) throw new MobileSyncRejectedException("只接受 .txt/.epub 文件");
        if (length <= 0) throw new MobileSyncRejectedException("上传内容为空");
        if (length > MaxUpload) throw new MobileSyncRejectedException("文件太大(上限 1GB)");
        var target = Path.Combine(InboxDir(), name);
        var tmp = target + TmpSuffix;
        long received = 0;
        try
        {
            await using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                             81920, useAsync: true))
            {
                var buffer = new byte[Chunk];
                var remaining = length;
                while (remaining > 0)
                {
                    var want = (int)Math.Min(Chunk, remaining);
                    // Kestrel 默认禁止同步读请求体，必须走 ReadAsync
                    var read = await body.ReadAsync(buffer.AsMemory(0, want), token);
                    if (read <= 0) throw new IOException("上传中断");
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    received += read;
                    remaining -= read;
                }
            }
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch (IOException)
            {
            }
            throw;
        }
        return (name, received);
    }

    public bool Discard(string rawName)
    {
        var name = Path.GetFileName((rawName ?? "").Replace('\\', '/'));
        if (name.Length == 0 || name.StartsWith('_') || name.EndsWith(TmpSuffix, StringComparison.Ordinal))
        {
            return false;
        }
        var path = Path.Combine(InboxDir(), name);
        if (!File.Exists(path)) return false;
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string FileDigest(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool SameContent(string left, string right)
    {
        try
        {
            if (new FileInfo(left).Length != new FileInfo(right).Length) return false;
            return FileDigest(left) == FileDigest(right);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>把暂存文件移进小说书库；同名不同内容时另起「（手机）」名字，不覆盖电脑上的书。</summary>
    public (string Name, bool Existed) ImportToLibrary(string rawName)
    {
        var name = Path.GetFileName((rawName ?? "").Replace('\\', '/'));
        var src = Path.Combine(InboxDir(), name);
        if (name.Length == 0 || name.StartsWith('_') || !File.Exists(src))
        {
            throw new FileNotFoundException(name.Length == 0 ? "文件不存在" : name);
        }
        var outDir = _files.GetOutDir();
        Directory.CreateDirectory(outDir);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var target = Path.Combine(outDir, name);
        var existed = false;
        if (File.Exists(target))
        {
            if (SameContent(src, target))
            {
                File.Delete(src);
                return (Path.GetFileName(target), true);
            }
            target = "";
            for (var i = 1; i < 100; i++)
            {
                var suffix = i == 1 ? "（手机）" : $"（手机{i}）";
                var candidate = Path.Combine(outDir, $"{stem}{suffix}{ext}");
                if (!File.Exists(candidate))
                {
                    target = candidate;
                    break;
                }
            }
            if (target.Length == 0) throw new IOException("同名文件太多,请先整理书库");
        }
        File.Move(src, target, overwrite: false);
        return (Path.GetFileName(target), existed);
    }
}