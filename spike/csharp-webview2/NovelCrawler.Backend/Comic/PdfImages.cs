using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace NovelCrawler.Backend.Comic;

/// <summary>轻量 PDF 页图提取（零第三方依赖），对齐 novel/comic.py 的直抽与白页兜底。</summary>
public static class PdfImages
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    private static readonly Regex ObjRegex = new(@"(\d+)\s+0\s+obj\b(.*?)endobj",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex StreamRegex = new(@"stream\r?\n",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex LengthRegex = new(@"/Length\s+(\d+)\b", RegexOptions.Compiled);
    private static readonly Regex PageTypeRegex = new(@"/Type\s*/Page(?![A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex PagesTypeRegex = new(@"/Type\s*/Pages(?![A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex KidsRegex = new(@"/Kids\s*\[([^\]]*)\]",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RefRegex = new(@"(\d+)\s+0\s+R", RegexOptions.Compiled);
    private static readonly Regex ImageRegex = new(@"/Subtype\s*/Image", RegexOptions.Compiled);
    private static readonly Regex WidthRegex = new(@"/Width\s+(\d+)", RegexOptions.Compiled);
    private static readonly Regex HeightRegex = new(@"/Height\s+(\d+)", RegexOptions.Compiled);
    private static readonly Regex ColorSpaceRegex = new(@"/ColorSpace\s*/(\w+)", RegexOptions.Compiled);
    private static readonly Regex BitsRegex = new(@"/BitsPerComponent\s+(\d+)", RegexOptions.Compiled);
    private static readonly Regex PredictorRegex = new(@"/Predictor\s+(\d+)", RegexOptions.Compiled);

    private static byte[]? _white;

    public static byte[] WhiteJpeg()
    {
        if (_white is not null) return _white;
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("NovelCrawler.Backend.Resources.white_page.jpg")
            ?? throw new InvalidOperationException("缺少内置白页 JPEG");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        _white = buffer.ToArray();
        return _white;
    }

    /// <summary>解析 PDF 页序列（1-based 顺序与页树 /Kids 一致）；非 PDF 或不可读返回 false。</summary>
    public static bool TryReadPages(string path, out List<byte[]> pages)
    {
        pages = new List<byte[]>();
        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(path);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        if (raw.Length < 5 || raw[0] != (byte)'%' || raw[1] != (byte)'P' ||
            raw[2] != (byte)'D' || raw[3] != (byte)'F')
        {
            return false;
        }
        var (objects, order) = ParseObjects(raw);
        foreach (var (_, body) in OrderedPages(objects, order))
        {
            pages.Add(PageImage(objects, body));
        }
        return true;
    }

    public static int PageCount(string path) => TryReadPages(path, out var pages) ? pages.Count : 0;

    public static byte[] PageJpeg(string path, int pageNo)
    {
        if (TryReadPages(path, out var pages) && pageNo >= 1 && pageNo <= pages.Count)
        {
            return pages[pageNo - 1];
        }
        return WhiteJpeg();
    }

    /// <summary>PDF 首页图像（JPEG 直嵌优先，Flate 像素流还原为 PNG），失败返回 null。</summary>
    public static (byte[] Data, string Format)? ExtractFirstImage(byte[] pdf)
    {
        if (pdf.Length == 0) return null;
        var (objects, order) = ParseObjects(pdf);
        foreach (var body in order)
        {
            if (body.Contains("/Subtype", StringComparison.Ordinal) &&
                body.Contains("/Image", StringComparison.Ordinal) &&
                body.Contains("/DCTDecode", StringComparison.Ordinal))
            {
                var stream = StreamBytes(body);
                if (stream is not null && stream.Length > 100) return (stream, "jpeg");
            }
        }
        foreach (var body in order)
        {
            if (!body.Contains("/Subtype", StringComparison.Ordinal) ||
                !body.Contains("/Image", StringComparison.Ordinal) ||
                !body.Contains("/FlateDecode", StringComparison.Ordinal))
            {
                continue;
            }
            var widthMatch = WidthRegex.Match(body);
            var heightMatch = HeightRegex.Match(body);
            var stream = StreamBytes(body);
            if (!widthMatch.Success || !heightMatch.Success || stream is null) continue;
            byte[] raw;
            try
            {
                raw = ZlibDecompress(stream);
            }
            catch
            {
                continue;
            }
            var width = int.Parse(widthMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var height = int.Parse(heightMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            if (width < 3 || height < 3 || raw.Length < width * height) continue;
            var colorSpaceMatch = ColorSpaceRegex.Match(body);
            var colorSpace = colorSpaceMatch.Success ? colorSpaceMatch.Groups[1].Value : "DeviceRGB";
            var bitsMatch = BitsRegex.Match(body);
            var bits = bitsMatch.Success
                ? int.Parse(bitsMatch.Groups[1].Value, CultureInfo.InvariantCulture)
                : 8;
            var components = colorSpace switch
            {
                "DeviceRGB" => 3,
                "DeviceGray" => 1,
                "DeviceCMYK" => 4,
                _ => 3,
            };
            var bpp = components * bits / 8;
            if (bpp <= 0) continue;
            var predictorMatch = PredictorRegex.Match(body);
            var predictor = predictorMatch.Success
                ? int.Parse(predictorMatch.Groups[1].Value, CultureInfo.InvariantCulture)
                : 1;
            try
            {
                if (predictor == 2) raw = ApplyTiffPred(raw, width, bpp);
                else if (predictor >= 10) raw = ApplyPngPred(raw, width, bpp);
                if (colorSpace == "DeviceCMYK" && bpp == 4)
                {
                    var pixels = new List<byte>(raw.Length / 4 * 3);
                    for (var i = 0; i < raw.Length - 3; i += 4)
                    {
                        var c = raw[i];
                        var m = raw[i + 1];
                        var y = raw[i + 2];
                        var k = raw[i + 3];
                        if (k >= 255)
                        {
                            pixels.Add(0);
                            pixels.Add(0);
                            pixels.Add(0);
                        }
                        else
                        {
                            var kk = (255 - k) / 255.0;
                            pixels.Add((byte)(c * kk));
                            pixels.Add((byte)(m * kk));
                            pixels.Add((byte)(y * kk));
                        }
                    }
                    raw = pixels.ToArray();
                    bpp = 3;
                }
                else if (colorSpace == "DeviceGray" && bpp == 1)
                {
                    var expanded = new byte[raw.Length * 3];
                    for (var i = 0; i < raw.Length; i++)
                    {
                        expanded[i * 3] = raw[i];
                        expanded[i * 3 + 1] = raw[i];
                        expanded[i * 3 + 2] = raw[i];
                    }
                    raw = expanded;
                    bpp = 3;
                }
                if (bpp == 3 && bits == 8) return (BuildPng(width, height, raw), "png");
            }
            catch
            {
                continue;
            }
        }
        return null;
    }

    private static (Dictionary<int, string> Objects, List<string> Order) ParseObjects(byte[] pdf)
    {
        var objects = new Dictionary<int, string>();
        var order = new List<string>();
        var text = Latin1.GetString(pdf);
        foreach (Match match in ObjRegex.Matches(text))
        {
            if (!int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var number)) continue;
            var body = match.Groups[2].Value;
            objects[number] = body;
            order.Add(body);
        }
        return (objects, order);
    }

    private static List<(int Number, string Body)> OrderedPages(Dictionary<int, string> objects, List<string> order)
    {
        var pages = new List<(int, string)>();
        foreach (var body in order)
        {
            if (!PagesTypeRegex.IsMatch(body)) continue;
            var kids = KidsRegex.Match(body);
            if (!kids.Success) continue;
            var ordered = new List<(int, string)>();
            foreach (Match reference in RefRegex.Matches(kids.Groups[1].Value))
            {
                var number = int.Parse(reference.Groups[1].Value, CultureInfo.InvariantCulture);
                if (objects.TryGetValue(number, out var kidBody) && PageTypeRegex.IsMatch(kidBody))
                {
                    ordered.Add((number, kidBody));
                }
            }
            if (ordered.Count > 0)
            {
                pages = ordered;
                break;
            }
        }
        if (pages.Count == 0)
        {
            foreach (var (number, body) in objects)
            {
                if (PageTypeRegex.IsMatch(body)) pages.Add((number, body));
            }
        }
        return pages;
    }

    private static byte[] PageImage(Dictionary<int, string> objects, string pageBody)
    {
        var best = Array.Empty<byte>();
        foreach (Match reference in RefRegex.Matches(pageBody))
        {
            var number = int.Parse(reference.Groups[1].Value, CultureInfo.InvariantCulture);
            if (!objects.TryGetValue(number, out var body) || !ImageRegex.IsMatch(body)) continue;
            var data = StreamBytes(body);
            if (data is not null && data.Length > best.Length) best = data;
        }
        if (best.Length >= 2 && best[0] == 0xFF && best[1] == 0xD8) return best;
        // 非 JPEG 内嵌图形依赖 PIL 转码，S6 暂以白页兜底（页数与页序不受影响）
        return WhiteJpeg();
    }

    private static byte[]? StreamBytes(string body)
    {
        var match = StreamRegex.Match(body);
        if (!match.Success) return null;
        var start = match.Index + match.Length;
        var lengthMatch = LengthRegex.Match(body);
        if (lengthMatch.Success &&
            int.TryParse(lengthMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var length) && length >= 0)
        {
            var available = body.Length - start;
            if (length > available) length = available;
            return Latin1.GetBytes(body.Substring(start, length));
        }
        var end = body.IndexOf("endstream", start, StringComparison.Ordinal);
        if (end < 0) return null;
        return Latin1.GetBytes(body.Substring(start, end - start).TrimEnd('\r', '\n'));
    }

    private static byte[] ZlibDecompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] ApplyTiffPred(byte[] raw, int width, int bpp)
    {
        var stride = width * bpp;
        var output = new MemoryStream();
        for (var row = 0; row + stride <= raw.Length; row += stride)
        {
            var line = new byte[stride];
            Array.Copy(raw, row, line, 0, stride);
            for (var i = bpp; i < line.Length; i++) line[i] = (byte)(line[i] + line[i - bpp]);
            output.Write(line);
        }
        return output.ToArray();
    }

    private static byte[] ApplyPngPred(byte[] raw, int width, int bpp)
    {
        var stride = width * bpp + 1;
        var output = new MemoryStream();
        var prev = new byte[width * bpp];
        for (var row = 0; row + stride <= raw.Length; row += stride)
        {
            var filter = raw[row];
            var line = new byte[stride - 1];
            Array.Copy(raw, row + 1, line, 0, stride - 1);
            switch (filter)
            {
                case 1:
                    for (var i = bpp; i < line.Length; i++) line[i] = (byte)(line[i] + line[i - bpp]);
                    break;
                case 2:
                    for (var i = 0; i < line.Length; i++) line[i] = (byte)(line[i] + prev[i]);
                    break;
                case 3:
                    for (var i = 0; i < line.Length; i++)
                    {
                        var a = i >= bpp ? line[i - bpp] : 0;
                        line[i] = (byte)(line[i] + ((a + prev[i]) >> 1));
                    }
                    break;
                case 4:
                    for (var i = 0; i < line.Length; i++)
                    {
                        var a = i >= bpp ? line[i - bpp] : 0;
                        var b = prev[i];
                        var c = i >= bpp ? prev[i - bpp] : 0;
                        var p = a + b - c;
                        var pa = Math.Abs(p - a);
                        var pb = Math.Abs(p - b);
                        var pc = Math.Abs(p - c);
                        var pr = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                        line[i] = (byte)(line[i] + pr);
                    }
                    break;
            }
            output.Write(line);
            prev = line;
        }
        return output.ToArray();
    }

    private static byte[] BuildPng(int width, int height, byte[] rgb)
    {
        var stride = width * 3;
        using var rows = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            rows.WriteByte(0);
            var offset = y * stride;
            var count = Math.Max(0, Math.Min(stride, rgb.Length - offset));
            if (count > 0) rows.Write(rgb, offset, count);
            for (var pad = count; pad < stride; pad++) rows.WriteByte(0);
        }
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            rows.Position = 0;
            rows.CopyTo(zlib);
        }
        var ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, (uint)width);
        WriteBigEndian(ihdr, 4, (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void WriteBigEndian(byte[] target, int offset, uint value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream stream, string tag, byte[] payload)
    {
        var length = new byte[4];
        WriteBigEndian(length, 0, (uint)payload.Length);
        stream.Write(length);
        var tagBytes = Encoding.ASCII.GetBytes(tag);
        stream.Write(tagBytes);
        stream.Write(payload);
        var crcInput = new byte[tagBytes.Length + payload.Length];
        Array.Copy(tagBytes, crcInput, tagBytes.Length);
        Array.Copy(payload, 0, crcInput, tagBytes.Length, payload.Length);
        var crc = new byte[4];
        WriteBigEndian(crc, 0, Crc32(crcInput));
        stream.Write(crc);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}