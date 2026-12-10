using System.IO.Compression;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Org.BouncyCastle.Crypto.Digests;

namespace NovelCrawler.Host;

/// <summary>
/// electron-updater 兼容的 blockmap 差分。
///
/// 安装包改成非 solid LZMA 后，未变化文件的压缩块可在版本间原样复用
/// （实测 5 个 DLL 改 1 个，块复用 82.5%；solid 模式只有 0.2%）。
/// 这里按旧 blockmap 给本地旧安装包建索引，再按新 blockmap 逐块查：
/// 命中的从旧文件拷贝，缺失的交给调用方按 Range 下载。
/// </summary>
internal static class BlockmapDelta
{
    internal sealed record Block(long Offset, int Size, string Hash);

    internal sealed record Missing(long Offset, int Size);

    internal sealed class Map
    {
        public long Total { get; init; }
        public List<Block> Blocks { get; init; } = new();
    }

    public static Map Parse(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var doc = JsonDocument.Parse(gzip);
        var first = doc.RootElement.GetProperty("files")[0];
        var offset = first.TryGetProperty("offset", out var node) ? node.GetInt64() : 0;
        var checksums = first.GetProperty("checksums");
        var sizes = first.GetProperty("sizes");
        if (checksums.GetArrayLength() != sizes.GetArrayLength())
        {
            throw new InvalidDataException("blockmap 的 checksums 与 sizes 数量不一致");
        }
        var blocks = new List<Block>(checksums.GetArrayLength());
        var position = offset;
        for (var i = 0; i < checksums.GetArrayLength(); i++)
        {
            var size = sizes[i].GetInt32();
            if (size <= 0) throw new InvalidDataException("blockmap 含非法块大小");
            blocks.Add(new Block(position, size, checksums[i].GetString() ?? ""));
            position += size;
        }
        return new Map { Total = position - offset, Blocks = blocks };
    }

    /// <summary>按 map 的块边界给文件建 hash 索引；文件长度不符时返回空（视为不可用）。</summary>
    public static Dictionary<string, Block> Index(string path, Map map)
    {
        var index = new Dictionary<string, Block>(map.Blocks.Count, StringComparer.Ordinal);
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (RandomAccess.GetLength(handle) != map.Total) return index;

        var maxSize = 0;
        foreach (var block in map.Blocks)
        {
            if (block.Size > maxSize) maxSize = block.Size;
        }
        var buffer = new byte[maxSize];
        foreach (var block in map.Blocks)
        {
            var slice = buffer.AsSpan(0, block.Size);
            if (RandomAccess.Read(handle, slice, block.Offset) != block.Size) continue;
            var digest = new Blake2bDigest(144);
            digest.BlockUpdate(slice);
            var hash = new byte[digest.GetDigestSize()];
            digest.DoFinal(hash);
            index[Convert.ToBase64String(hash)] = block;
        }
        return index;
    }

    /// <summary>计算新文件哪些块在旧文件里没有，并把相邻缺失块合并成连续区间。</summary>
    public static (List<Missing> Ranges, long ReuseBytes) Plan(
        Map target,
        Dictionary<string, Block> oldIndex)
    {
        var ranges = new List<Missing>();
        long reuse = 0;
        foreach (var block in target.Blocks)
        {
            if (oldIndex.ContainsKey(block.Hash))
            {
                reuse += block.Size;
                continue;
            }
            if (ranges.Count > 0)
            {
                var last = ranges[^1];
                if (last.Offset + last.Size == block.Offset)
                {
                    ranges[^1] = last with { Size = last.Size + block.Size };
                    continue;
                }
            }
            ranges.Add(new Missing(block.Offset, block.Size));
        }
        return (ranges, reuse);
    }

    /// <summary>
    /// 把命中的块从旧包拷到输出文件（预分配到目标大小），返回拷贝的字节数。
    /// 缺失区间留给调用方下载后按偏移写入同一个文件。
    /// </summary>
    public static long CopyReused(string oldPath, string outputPath, Map target,
        Dictionary<string, Block> oldIndex)
    {
        long copied = 0;
        using var source = File.OpenHandle(oldPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(
            outputPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);

        var maxSize = 0;
        foreach (var block in target.Blocks)
        {
            if (block.Size > maxSize) maxSize = block.Size;
        }
        var buffer = new byte[maxSize];

        try
        {
            output.SetLength(target.Total);
            foreach (var block in target.Blocks)
            {
                if (!oldIndex.TryGetValue(block.Hash, out var origin)) continue;
                var slice = buffer.AsSpan(0, block.Size);
                if (RandomAccess.Read(source, slice, origin.Offset) != block.Size) continue;
                output.Position = block.Offset;
                output.Write(slice);
                copied += block.Size;
            }
        }
        finally
        {
            output.Flush();
        }
        return copied;
    }
}
